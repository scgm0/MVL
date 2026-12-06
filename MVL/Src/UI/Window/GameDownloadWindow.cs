using System;
using System.Buffers;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Flurl.Http;
using Godot;
using InnoUnpack.NET;
using InnoUnpack.NET.Metadata;
using MVL.UI.Item;
using MVL.Utils;
using MVL.Utils.Downloader;
using MVL.Utils.Extensions;
using MVL.Utils.Game;
using MVL.Utils.Help;
using Environment = System.Environment;
using FileAccess = System.IO.FileAccess;
using HttpClient = System.Net.Http.HttpClient;

namespace MVL.UI.Window;

public partial class GameDownloadWindow : BaseWindow {
	[Export]
	private ButtonGroup? _buttonGroup;

	[Export]
	private Label? _releaseLabel;

	[Export]
	private LineEdit? _releaseName;

	[Export]
	private LineEdit? _releasePath;

	[Export]
	private Button? _folderButton;

	[Export]
	private Label? _tooltip;

	[Export]
	private FileDialog? _fileDialog;

	[Export]
	private PackedScene? _downloadItemScene;

	[Export]
	private Control? _contentContainer;

	[Export]
	private Control? _downloadListContainer;

	[Export]
	private Control? _loadingControl;

	[Export]
	private ProgressBar? _progressBar;

	[Export]
	private Label? _progressLabel;

	[Export]
	private Button? _importButton;

	public event Action<string>? InstallGame;

	private Dictionary<GameVersion, GameRelease>? _releases;

	private bool _importMode;
	private string? _importArchivePath;
	private string? _importResult;
	private TaskCompletionSource<string?>? _importCompletion;
	private DirAccess? _downloadTmp;
	private CancellationTokenSource? _cancellation;
	private string? _lastException;

	public override void _Ready() {
		base._Ready();
		NullExceptionHelper.NotNull(_buttonGroup,
			_releaseLabel,
			_releaseName,
			_releasePath,
			_folderButton,
			_tooltip,
			_fileDialog,
			_downloadItemScene,
			_contentContainer,
			_downloadListContainer,
			_loadingControl,
			_progressBar,
			_importButton);

		_loadingControl.Show();
		_contentContainer.Hide();
		_progressBar.Hide();

		_releasePath.Text = Path.Combine(Main.BaseConfig.ReleaseFolder, _releaseName.Text).NormalizePath();
		_fileDialog.CurrentPath = Main.BaseConfig.ReleaseFolder;
		_fileDialog.CurrentDir = Main.BaseConfig.ReleaseFolder;

		_releaseName.TextChanged += ReleaseNameOnTextChanged;
		_folderButton.Pressed += _fileDialog.Show;
		_fileDialog.DirSelected += FileDialogOnDirSelected;
		_releasePath.TextChanged += ReleasePathOnTextChanged;
		_buttonGroup.Pressed += ButtonGroupOnPressed;
		CancelButton!.Pressed += CancelButtonOnPressed;
		OkButton!.Pressed += OkButtonOnPressed;
		_importButton.Pressed += ImportButtonOnPressed;

		ValidateInputs();
	}

	private void ImportButtonOnPressed() {
		var fileWindow = new FileDialog {
			Access = FileDialog.AccessEnum.Filesystem,
			CurrentPath = Main.BaseConfig.ReleaseFolder,
			CurrentDir = Main.BaseConfig.ReleaseFolder,
			FileMode = FileDialog.FileModeEnum.OpenDir,
			ShowHiddenFiles = true,
			UseNativeDialog = true
		};
		fileWindow.Canceled += fileWindow.QueueFree;
		fileWindow.DirSelected += dir => {
			fileWindow.QueueFree();
			InstallGame?.Invoke(dir);
			CancelButtonOnPressed();
		};
		AddChild(fileWindow);
		fileWindow.Show();
	}

	private void ReleaseNameOnTextChanged(string text) { ValidateInputs(); }

	private void FileDialogOnDirSelected(string path) {
		_releasePath!.Text = path;
		ValidateInputs();
	}

	private void ReleasePathOnTextChanged(string text) { ValidateInputs(); }

	private void ValidateInputs() {
		if (!IsInstanceValid(this)) {
			return;
		}

		var name = _releaseName!.Text;
		var path = _releasePath!.Text.NormalizePath();
		_importButton!.Disabled = false;
		CancelButton!.Disabled = false;

		if (_lastException != null) {
			OkButton!.Disabled = true;
			_tooltip!.Text = _lastException;
			_tooltip.Modulate = Colors.Red;
			_loadingControl!.Hide();
			_contentContainer!.Show();
			_progressBar!.Hide();
			return;
		}

		if (string.IsNullOrEmpty(name)) {
			OkButton!.Disabled = true;
			_tooltip!.Text = "请输入名称";
			_tooltip.Modulate = Colors.Red;
			return;
		}

		if (name.IndexOfAny(Path.GetInvalidFileNameChars()) != -1) {
			OkButton!.Disabled = true;
			_tooltip!.Text = "名称包含非法字符";
			_tooltip.Modulate = Colors.Red;
			return;
		}

		if (string.IsNullOrEmpty(path)) {
			OkButton!.Disabled = true;
			_tooltip!.Text = "请输入路径";
			_tooltip.Modulate = Colors.Red;
			return;
		}

		if (path.IndexOfAny(Path.GetInvalidPathChars()) != -1) {
			OkButton!.Disabled = true;
			_tooltip!.Text = "路径包含非法字符";
			_tooltip.Modulate = Colors.Red;
			return;
		}

		if (!Directory.Exists(path)) {
			OkButton!.Disabled = true;
			_tooltip!.Text = "路径不存在";
			_tooltip.Modulate = Colors.Red;
			return;
		}

		if (!_importMode && _buttonGroup!.GetPressedButton() is null) {
			OkButton!.Disabled = true;
			_tooltip!.Text = "请选择版本";
			_tooltip.Modulate = Colors.Red;
			return;
		}

		_tooltip!.Text = Directory.Exists(Path.Combine(path, name)) ? string.Format(Tr("'{0}'已存在，确定覆盖它吗？"), name) : "将自动创建文件夹";
		_tooltip.Modulate = Directory.Exists(Path.Combine(path, name)) ? Colors.Yellow : Colors.White;
		OkButton!.Disabled = false;
	}

	override protected void CancelButtonOnPressed() {
		_cancellation?.Cancel();
		base.CancelButtonOnPressed();
	}

	public override void _ExitTree() {
		_importCompletion?.TrySetResult(null);
		_downloadTmp?.Dispose();
		_downloadTmp = null;
		_cancellation?.Dispose();
		_cancellation = null;
	}

	private async void OkButtonOnPressed() {
		if (_importMode) {
			await ImportLocalArchiveAsync();
			return;
		}

		_loadingControl!.Show();
		_contentContainer!.Hide();
		_progressBar!.Show();

		TitleLabel!.Text = "下载中...";
		OkButton!.Disabled = true;
		_importButton!.Disabled = true;
		_progressBar.Value = 0;

		var item = _buttonGroup!.GetPressedButton().GetOwner<InstalledGameItem>();
#if GODOT_WINDOWS
		var downloadInfo = _releases![item.GameVersion].Windows;
#elif GODOT_LINUXBSD
		var downloadInfo = _releases![item.GameVersion].Linux;
#endif
		var url = downloadInfo.Urls.Cdn ?? downloadInfo.Urls.Local;
		_downloadTmp?.Dispose();
		_downloadTmp = DirAccess.CreateTemp("MVL_Download");
		var downloadDir = _downloadTmp.GetCurrentDir();

		UpdateProgress(0, "");
		_cancellation = new();

		try {
			Log.Info($"开始下载: {downloadInfo.FileName}");
			using var download = new LightDownloader(new() {
				ChunkCount = Main.BaseConfig.DownloadThreads,
				ParallelCount = Main.BaseConfig.DownloadThreads,
				Proxy = string.IsNullOrWhiteSpace(Main.BaseConfig.ProxyAddress)
					? HttpClient.DefaultProxy
					: new WebProxy(Main.BaseConfig.ProxyAddress),
				UserAgent = Tools.UserAgent
			});
			download.ProgressChanged += progress => {
				var (fmtSpeed, unit) = Tools.GetSizeAndUnit((ulong)progress.SpeedBytesPerSecond);
				var text = $"{fmtSpeed:F2} {unit}/s";
				UpdateProgress(progress.Percentage, text);
			};

			await download.DownloadAsync(url,
				downloadDir.PathJoin(downloadInfo.FileName),
				_cancellation.Token);
		} catch (OperationCanceledException) {
			Log.Info($"下载取消 {downloadInfo.FileName}");
			return;
		} catch (Exception e) {
			Log.Error("下载失败", e);
			_lastException = "下载失败，请重试";
			ValidateInputs();
			return;
		}

		var path = _releasePath!.Text.NormalizePath();
		var name = _releaseName!.Text;
		var filePath = downloadDir.PathJoin(downloadInfo.FileName);

		try {
			if (downloadInfo.Md5 is not { Length: > 0 }) {
				Log.Warn($"未提供MD5，跳过校验: {downloadInfo.FileName}");
			} else {
				TitleLabel!.Text = "校验中...";
				UpdateProgress(0, "校验MD5中...");
				Log.Info($"开始校验MD5: {downloadInfo.FileName}");
				if (!await VerifyInstallerAsync(filePath,
					downloadInfo.Md5,
					UpdateProgress,
					_cancellation.Token)) {
					throw new InvalidDataException("MD5校验失败");
				}
			}
		} catch (OperationCanceledException) {
			Log.Info($"校验取消 {downloadInfo.FileName}");
			return;
		} catch (Exception e) {
			Log.Error("校验安装包失败", e);
			_lastException = "安装包校验失败，请重新下载";
			ValidateInputs();
			return;
		}

		ExtractGame(filePath, path, name);
	}

	static private async Task<bool> VerifyInstallerAsync(
		string filePath,
		byte[] expectedMd5,
		Action<double, string?>? progress = null,
		CancellationToken cancellationToken = default) {
		const int bufferSize = 131072;
		const FileOptions fileOpts = FileOptions.Asynchronous | FileOptions.SequentialScan;

		using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
		await using var stream =
			await Task.Run(() => new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, fileOpts),
				cancellationToken);

		var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
		var totalBytes = stream.Length;
		var totalRead = 0L;
		var (totalSize, totalUnit) = Tools.GetSizeAndUnit((ulong)totalBytes);

		try {
			int read;
			while ((read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0) {
				hash.AppendData(buffer.AsSpan(0, read));
				totalRead += read;

				if (progress != null) {
					var percent = totalRead * 100.0 / totalBytes;
					var (size, unit) = Tools.GetSizeAndUnit((ulong)totalRead);
					progress.Invoke(percent, $"{size:F2} {unit} / {totalSize:F2} {totalUnit}");
				}
			}
		} finally {
			ArrayPool<byte>.Shared.Return(buffer);
		}

		Span<byte> actual = stackalloc byte[16];
		hash.TryGetHashAndReset(actual, out _);
		return CryptographicOperations.FixedTimeEquals(actual, expectedMd5);
	}

	private void UpdateProgress(double p, string? n) {
		if (!IsInstanceValid(this)) {
			return;
		}

		if ((ulong)Environment.CurrentManagedThreadId == Tools.MainThreadId) {
			_progressBar!.Value = p;
			_progressLabel!.Text = n;
		} else {
			Dispatcher.SynchronizationContext.Post(_ => {
					_progressBar!.Value = p;
					_progressLabel!.Text = n;
				},
				null);
		}
	}

	private async void ExtractGame(string filePath, string outputDir, string name) {
		TitleLabel!.Text = "提取中...";

		var assetDir = Path.Combine(outputDir, name, "assets");
		if (Directory.Exists(assetDir)) {
			foreach (var fileSystemEntry in Directory.GetFileSystemEntries(assetDir,
				"version-*.txt",
				SearchOption.TopDirectoryOnly)) {
				File.Delete(Path.Combine(assetDir, fileSystemEntry));
			}
		}

		_cancellation?.Dispose();
		_cancellation = new();
		var tmpPath = Path.Combine(filePath.GetBaseDir(), "vintagestory");
		Log.Info("开始提取游戏");
		try {
#if GODOT_WINDOWS
			await ExtractInnoSetupAsync(filePath,
				tmpPath,
				UpdateProgress,
				_cancellation.Token);
#elif GODOT_LINUXBSD
			await ExtractTarGzAsync(filePath,
				tmpPath,
				UpdateProgress,
				_cancellation.Token);
#endif
			_cancellation.Token.ThrowIfCancellationRequested();

			TitleLabel!.Text = "移动中...";
			CancelButton!.Disabled = true;
			var finalDestDir = Path.Combine(outputDir, name).NormalizePath();
			Log.Info($"开始移动游戏到 {finalDestDir}");
			await DirMoveAsync(tmpPath,
				finalDestDir,
				true,
				UpdateProgress);
		} catch (OperationCanceledException) {
			Log.Info("取消提取游戏");
			return;
		} catch (Exception e) {
			Log.Error("提取游戏失败", e);
			_lastException = string.Format(Tr("提取游戏失败: {0}"), e.Message);
			ValidateInputs();
			return;
		}

		Log.Info("提取游戏完成");
		await Hide();
		InstallGame?.Invoke(Path.Combine(outputDir, name));
	}

	public async Task<string?> ImportArchiveAsync(string archivePath) {
		_importMode = true;
		_importArchivePath = archivePath;
		_importResult = null;
		_importCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
		Hidden += ImportWindowOnHidden;
		_lastException = null;
		SetImportMode(true);
		_loadingControl!.Show();
		_progressBar!.Show();
		_progressBar.Value = 0;
		_progressLabel!.Text = "正在校验...";
		_contentContainer!.Hide();
		TitleLabel!.Text = "校验中...";
		OkButton!.Disabled = true;
		CancelButton!.Show();
		CancelButton!.Disabled = false;

		_cancellation?.Dispose();
		_cancellation = new();

		try {
			await Show();
			await GameArchiveValidator.ValidateAsync(archivePath, UpdateProgress, _cancellation.Token);
			_cancellation.Token.ThrowIfCancellationRequested();

			_loadingControl.Hide();
			_progressBar.Hide();
			_contentContainer.Show();
			TitleLabel.Text = "导入游戏";
			_releaseName!.Text = GetDefaultImportName(archivePath);
			_releasePath!.Text = Main.BaseConfig.ReleaseFolder;
			ValidateInputs();
			return await _importCompletion.Task;
		} catch (OperationCanceledException) {
			Log.Info("取消校验游戏文件");
			return null;
		} catch (Exception exception) {
			Log.Error("校验游戏文件失败", exception);
			if (_cancellation is null || _cancellation.IsCancellationRequested) {
				return null;
			}

			ShowImportError("校验失败", exception.Message);
			return await _importCompletion.Task;
		} finally {
			_importMode = false;
			_importArchivePath = null;
			_importResult = null;
			_importCompletion = null;
			_cancellation?.Dispose();
			_cancellation = null;
		}
	}

	private async Task ImportLocalArchiveAsync() {
		if (_importArchivePath is null) {
			return;
		}

		var path = _releasePath!.Text.NormalizePath();
		var name = _releaseName!.Text;
		var targetPath = Path.Combine(path, name).NormalizePath();
		var targetExisted = Directory.Exists(targetPath);
		var tempPath = Path.Combine(path, $".import-{Guid.NewGuid():N}");

		_loadingControl!.Show();
		_contentContainer!.Hide();
		_progressBar!.Show();
		_progressBar.Value = 0;
		_progressLabel!.Text = string.Empty;
		TitleLabel!.Text = "提取中...";
		OkButton!.Disabled = true;
		_importButton!.Disabled = true;
		CancelButton!.Show();
		CancelButton!.Disabled = false;

		_cancellation?.Dispose();
		_cancellation = new();

		try {
			Directory.CreateDirectory(tempPath);
			if (_importArchivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
				_importArchivePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)) {
				await ExtractTarGzAsync(_importArchivePath, tempPath, UpdateProgress, _cancellation.Token);
			}
#if GODOT_WINDOWS
			else if (_importArchivePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) {
				await ExtractInnoSetupAsync(_importArchivePath, tempPath, UpdateProgress, _cancellation.Token);
			}
#endif
			else {
				throw new NotSupportedException("不支持的压缩包格式");
			}

			_cancellation.Token.ThrowIfCancellationRequested();
			if (!GameVersion.TryFromGamePath(tempPath, out _)) {
				throw new InvalidDataException("未找到可用的游戏程序集");
			}

			TitleLabel!.Text = "移动中...";
			CancelButton!.Disabled = true;
			await DirMoveAsync(tempPath, targetPath, true, UpdateProgress);
			_importResult = targetPath;
			await Hide();
		} catch (OperationCanceledException) {
			Log.Info("取消导入游戏");
		} catch (Exception exception) {
			Log.Error("导入游戏失败", exception);
			if (!targetExisted && Directory.Exists(targetPath)) {
				Directory.Delete(targetPath, true);
			}

			if (_cancellation is null || _cancellation.IsCancellationRequested) {
				return;
			}

			_importResult = null;
			ShowImportError("导入失败", exception.Message);
		} finally {
			_cancellation?.Dispose();
			_cancellation = null;
			if (Directory.Exists(tempPath)) {
				Directory.Delete(tempPath, true);
			}
		}
	}

	private void ImportWindowOnHidden() {
		if (!_importMode) {
			return;
		}

		var result = _importResult;
		_importResult = null;
		_importCompletion?.TrySetResult(result);
	}

	private void ShowImportError(string title, string message) {
		_loadingControl!.Hide();
		_progressBar!.Hide();
		_contentContainer!.Show();
		_releaseLabel!.Text = title;
		TitleLabel!.Text = title;

		var nameContainer = _releaseName!.GetParent<Control>();
		nameContainer?.Hide();
		var pathContainer = _releasePath!.GetParent<Control>()?.GetParent<Control>();
		pathContainer?.Hide();
		_downloadListContainer!.GetParent<Control>()?.Hide();

		_tooltip!.Text = message;
		_tooltip.Modulate = Colors.Red;
		_tooltip.AutowrapMode = TextServer.AutowrapMode.WordSmart;
		_tooltip.HorizontalAlignment = HorizontalAlignment.Center;
		_tooltip.VerticalAlignment = VerticalAlignment.Center;
		_tooltip.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
		_tooltip.SizeFlagsVertical = Control.SizeFlags.ExpandFill;

		OkButton!.Disabled = true;
		OkButton.Hide();
		CancelButton!.Show();
		CancelButton.Disabled = false;
	}

	private void SetImportMode(bool enabled) {
		_releaseLabel!.Text = enabled ? "导入游戏" : "选择游戏版本";
		var list = _downloadListContainer!.GetParent<Control>();
		if (list is not null) {
			if (enabled) {
				list.Hide();
			} else {
				list.Show();
			}
		}

		_importButton!.Visible = !enabled;
	}

	private static string GetDefaultImportName(string archivePath) {
		var name = Path.GetFileName(archivePath);
		if (name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)) {
			name = name[..^7];
		} else if (name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)) {
			name = name[..^4];
		} else {
			name = Path.GetFileNameWithoutExtension(name);
		}

		var index = name.LastIndexOf('_');
		if (index >= 0 && index < name.Length - 1) {
			name = name[(index + 1)..];
		}

		return name;
	}

	private void ButtonGroupOnPressed(BaseButton button) {
		if (string.IsNullOrEmpty(_releaseName?.Text)) {
			var item = button.GetOwner<InstalledGameItem>();
			_releaseName?.Text = item.GameVersion.ShortGameVersion;
		}

		ValidateInputs();
	}

	public async void UpdateDownloadList(string releaseUrl) {
		OkButton!.Disabled = true;
		_importButton!.Disabled = true;
		foreach (var child in _downloadListContainer!.GetChildren()) {
			child.QueueFree();
		}

		_loadingControl!.Show();
		_contentContainer!.Hide();
		_cancellation = new();

		await Task.Run(async () => { await GetReleases(releaseUrl); }, _cancellation.Token);

		if (_cancellation is null || _cancellation.IsCancellationRequested) {
			return;
		}

		ValidateInputs();
		_loadingControl.Hide();
		_contentContainer.Show();
	}

	private async Task GetReleases(string releaseUrl) {
		try {
			_lastException = null;
			await using var stream = await releaseUrl.GetStreamAsync(cancellationToken: _cancellation!.Token);
			_releases = await JsonSerializer.DeserializeAsync(stream,
				SourceGenerationContext.Default.DictionaryGameVersionGameRelease);

			if (_cancellation is not null && !_cancellation.IsCancellationRequested && _releases is not null) {
				var i = 1;
				var minVersion = new GameVersion("1.18.8");
				foreach (var group in _releases.Where(kv => GameVersion.ComparerVersion(kv.Key, minVersion) > -1)
					.GroupBy(r => r.Key.OverallVersion)) {
					var container = new FoldableContainer();
					container.Folded = true;
					container.Title = group.Key;
					container.Modulate = Colors.Transparent;

					var vbox = new VBoxContainer();
					vbox.AddThemeConstantOverride(StringNames.Separation, 10);

					foreach (var (gameVersion, gameRelease) in group) {
						Log.Trace($"{gameVersion} {gameRelease}");

						var item = _downloadItemScene!.Instantiate<InstalledGameItem>();
						item.GameVersion = gameVersion;
#if GODOT_WINDOWS
						item.GamePath = gameRelease.Windows.FileName;
#elif GODOT_LINUXBSD
						item.GamePath = gameRelease.Linux.FileName;
#endif
						item.SingleSelect = true;
						vbox.AddChild(item);
					}

					container.AddChild(vbox);
					using var tween = container.CreateTween();
					tween.TweenProperty(container, "modulate:a", 1f, 0.2f).SetDelay(i * 0.1);
					tween.Parallel().TweenProperty(container, "scale:x", 1f, 0.2f).From(0f).SetDelay(i * 0.1);
					i++;
					_downloadListContainer!.CallDeferred(Node.MethodName.AddChild, container);
				}
			}
		} catch (FlurlHttpException e) {
			Log.Error(e);
			_lastException = "网络请求失败，请重试";
		}
	}

	public static async Task ExtractTarGzAsync(
		string filePath,
		string tempDir,
		Action<double, string?>? extractProgress = null,
		CancellationToken cancellationToken = default) {
		var str = TranslationServer.Translate("正在扫描文件总数: {0}");
		var invalidArchivePathMessage = TranslationServer.Translate("压缩包中的文件路径超出解压目录");
		extractProgress?.Invoke(0, string.Format(str, 0));

		const int bufferSize = 131072;
		const FileOptions fileOpts = FileOptions.Asynchronous | FileOptions.SequentialScan;

		var totalFiles = 0;

		await using (FileStream fsScan = new(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, fileOpts))
		await using (GZipStream gzScan = new(fsScan, CompressionMode.Decompress, leaveOpen: false))
		await using (TarReader scanReader = new(gzScan, leaveOpen: false)) {
			while (await scanReader.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false) is
				{ } scanEntry) {
				cancellationToken.ThrowIfCancellationRequested();
				if (scanEntry.EntryType == TarEntryType.RegularFile) {
					totalFiles++;
					extractProgress?.Invoke(0, string.Format(str, totalFiles));
				}
			}
		}

		cancellationToken.ThrowIfCancellationRequested();
		if (totalFiles == 0) {
			throw new InvalidOperationException(TranslationServer.Translate("未找到可提取文件"));
		}

		var extractedFiles = 0;
		var extractionRoot = Path.GetFullPath(tempDir);
		var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
		HashSet<string> createdDirs = [with(pathComparer), extractionRoot];
		var dirLookup = createdDirs.GetAlternateLookup<ReadOnlySpan<char>>();

		await using FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, fileOpts);
		await using GZipStream gz = new(fs, CompressionMode.Decompress, leaveOpen: false);
		await using TarReader reader = new(gz, leaveOpen: false);

		while (await reader.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false) is { } entry) {
			cancellationToken.ThrowIfCancellationRequested();

			var nameSpan = entry.Name.AsSpan();
			var firstSlashIndex = nameSpan.IndexOf('/');

			var relativeNameSpan = firstSlashIndex >= 0
				? nameSpan[(firstSlashIndex + 1)..]
				: nameSpan;

			if (relativeNameSpan.IsWhiteSpace()) {
				continue;
			}

			var destPath = Path.GetFullPath(Path.Join(extractionRoot.AsSpan(), relativeNameSpan));
			var relativePath = Path.GetRelativePath(extractionRoot, destPath);
			if (Path.IsPathRooted(relativePath) || relativePath == ".." ||
				relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
				relativePath.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal)) {
				throw new InvalidDataException(invalidArchivePathMessage);
			}

			switch (entry.EntryType) {
				case TarEntryType.RegularFile: {
					var lastSeparator = destPath.LastIndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
					if (lastSeparator > 0) {
						var dirSpan = destPath.AsSpan(0, lastSeparator);

						if (!dirLookup.Contains(dirSpan)) {
							var destDir = new string(dirSpan);
							createdDirs.Add(destDir);
							Directory.CreateDirectory(destDir);
						}
					}

					await entry.ExtractToFileAsync(destPath, overwrite: true, cancellationToken).ConfigureAwait(false);

					extractedFiles++;

					if (extractProgress != null) {
						var currentPercent = extractedFiles * 100.0 / totalFiles;
						extractProgress.Invoke(currentPercent, $"{extractedFiles} / {totalFiles}");
					}

					break;
				}
				case TarEntryType.Directory: {
					if (createdDirs.Add(destPath)) {
						Directory.CreateDirectory(destPath);
					}

					break;
				}
			}
		}

		extractProgress?.Invoke(100, $"{totalFiles} / {totalFiles}");
	}

	public static async Task ExtractInnoSetupAsync(
		string filePath,
		string tmpDir,
		Action<double, string?>? extractProgress = null,
		CancellationToken cancellationToken = default) {
		var str = TranslationServer.Translate("正在扫描文件总数: {0}");
		extractProgress?.Invoke(0, string.Format(str, 0));

		await using var innoExtract = await InnoSetupArchive.OpenAsync(filePath,
			new() {
				PathMappings = new Dictionary<string, string> {
					{ "app", "./" }
				}
			},
			cancellationToken);

		var totalFiles = await Task.Run(() => innoExtract.EnumerateFiles(f =>
					f.Destination.StartsWith("{app}", StringComparison.OrdinalIgnoreCase) && f.Type is InnoFileType.UserFile)
				.Count(),
			cancellationToken);

		cancellationToken.ThrowIfCancellationRequested();
		if (totalFiles == 0) {
			throw new InvalidOperationException(TranslationServer.Translate("未找到可提取文件"));
		}

		var opts = new ExtractionOptions {
			VerifyChecksums = false,
			ExtractTemporaryFiles = false,
			FileFilter = f =>
				f.Destination.StartsWith("{app}", StringComparison.OrdinalIgnoreCase) && f.Type is InnoFileType.UserFile
		};

		opts.ProgressChanged += p => {
			if (extractProgress == null) {
				return;
			}

			var currentPercent = p.FilesExtracted * 100.0 / totalFiles;
			extractProgress.Invoke(currentPercent, $"{p.FilesExtracted} / {totalFiles}");
		};

		await innoExtract.ExtractToDirectoryAsync(tmpDir, opts, cancellationToken);

		extractProgress?.Invoke(100, $"{totalFiles} / {totalFiles}");
	}


	public static async Task DirMoveAsync(
		string sourceDirName,
		string destDirName,
		bool overwrite = true,
		Action<double, string?>? progress = null) {
		if (!Directory.Exists(destDirName)) {
			Directory.CreateDirectory(destDirName);
		}

		var files = Directory.GetFiles(sourceDirName, "*", SearchOption.AllDirectories);
		var totalFiles = files.Length;

		if (totalFiles == 0) {
			if (Directory.Exists(sourceDirName)) {
				Directory.Delete(sourceDirName, true);
			}

			progress?.Invoke(100, "0 / 0");
			return;
		}

		progress?.Invoke(0, $"0 / {totalFiles}");

		var normalizedSource = Path.TrimEndingDirectorySeparator(sourceDirName);
		var sourcePrefixLength = normalizedSource.Length + 1;

		var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
		HashSet<string> createdDirs = [with(pathComparer), destDirName];
		var dirLookup = createdDirs.GetAlternateLookup<ReadOnlySpan<char>>();

		await Task.Run(() => {
			for (var i = 0; i < totalFiles; i++) {
				var file = files[i];

				var relativeSpan = file.AsSpan(sourcePrefixLength);

				var destFile = Path.Join(destDirName.AsSpan(), relativeSpan);

				var lastSeparatorIndex = destFile.LastIndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
				if (lastSeparatorIndex > 0) {
					var destDirSpan = destFile.AsSpan(0, lastSeparatorIndex);

					if (!dirLookup.Contains(destDirSpan)) {
						var destDir = new string(destDirSpan);
						createdDirs.Add(destDir);
						Directory.CreateDirectory(destDir);
					}
				}

				File.Move(file, destFile, overwrite);

				if (progress != null) {
					var currentPercent = (i + 1) * 100.0 / totalFiles;
					progress.Invoke(currentPercent, $"{i + 1} / {totalFiles}");
				}
			}

			if (Directory.Exists(sourceDirName)) {
				Directory.Delete(sourceDirName, true);
			}
		});
	}
}
