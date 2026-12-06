using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using InnoUnpack.NET;
using InnoUnpack.NET.Metadata;

namespace MVL.Utils.Game;

public static class GameArchiveValidator {
	private static readonly string[] RequiredFileNames = [
		"Vintagestory.dll",
		"VintagestoryAPI.dll"
	];

	public static async Task ValidateAsync(
		string archivePath,
		Action<double, string?>? progress = null,
		CancellationToken cancellationToken = default) {
		var fileInfo = new FileInfo(archivePath);
		if (!fileInfo.Exists || fileInfo.Length == 0) {
			throw new InvalidDataException("文件不存在或为空");
		}

		if (archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
			archivePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)) {
			await ValidateTarGzAsync(archivePath, progress, cancellationToken);
			return;
		}

		if (archivePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) {
			await ValidateInnoSetupAsync(archivePath, progress, cancellationToken);
			return;
		}

		throw new InvalidDataException("不支持的文件格式");
	}

	private static async Task ValidateTarGzAsync(
		string archivePath,
		Action<double, string?>? progress,
		CancellationToken cancellationToken) {
		var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var hasFile = false;
		var lastPercent = -1;

		progress?.Invoke(0, "正在校验压缩包");
		await using var fileStream = new FileStream(archivePath,
			FileMode.Open,
			FileAccess.Read,
			FileShare.Read,
			131072,
			FileOptions.Asynchronous | FileOptions.SequentialScan);
		await using var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress);
		await using var reader = new TarReader(gzipStream);

		while (await reader.GetNextEntryAsync(copyData: false, cancellationToken) is { } entry) {
			cancellationToken.ThrowIfCancellationRequested();
			if (entry.EntryType is not TarEntryType.RegularFile) {
				continue;
			}

			hasFile = true;
			var name = GetFileName(entry.Name);
			if (RequiredFileNames.Contains(name, StringComparer.OrdinalIgnoreCase)) {
				found.Add(name);
			}

			var percent = fileStream.Length == 0
				? 0
				: (int)(fileStream.Position * 100.0 / fileStream.Length);
			if (percent != lastPercent) {
				lastPercent = percent;
				progress?.Invoke(percent, "正在校验压缩包");
			}
		}

		if (!hasFile) {
			throw new InvalidDataException("压缩包中没有文件");
		}

		EnsureRequiredFiles(found);
		progress?.Invoke(100, "校验完成");
	}

	private static async Task ValidateInnoSetupAsync(
		string archivePath,
		Action<double, string?>? progress,
		CancellationToken cancellationToken) {
		progress?.Invoke(0, "正在读取安装包");
		try {
			await using var archive = await InnoSetupArchive.OpenAsync(archivePath,
				new() {
					PathMappings = new Dictionary<string, string> {
						{ "app", "./" }
					}
				},
				cancellationToken);

			var files = await Task.Run(() => archive.EnumerateFiles(file =>
					file.Type is InnoFileType.UserFile &&
					file.Destination.StartsWith("{app}", StringComparison.OrdinalIgnoreCase))
				.ToList(), cancellationToken);

			if (files.Count == 0) {
				throw new InvalidDataException("安装包中没有可导入的游戏文件");
			}

			var found = files
				.Select(file => GetFileName(file.Destination))
				.Where(name => RequiredFileNames.Contains(name, StringComparer.OrdinalIgnoreCase))
				.ToHashSet(StringComparer.OrdinalIgnoreCase);
			EnsureRequiredFiles(found);
			progress?.Invoke(100, "校验完成");
		} catch (OperationCanceledException) {
			throw;
		} catch (InvalidDataException) {
			throw;
		} catch (Exception exception) {
			throw new InvalidDataException("不是有效的游戏安装包", exception);
		}
	}

	private static void EnsureRequiredFiles(IReadOnlySet<string> found) {
		var missing = RequiredFileNames
			.Where(name => !found.Contains(name))
			.ToList();
		if (missing.Count > 0) {
			var message = Godot.TranslationServer.Translate("不是有效的游戏文件，缺少: {0}");
			throw new InvalidDataException(string.Format(message, string.Join(", ", missing)));
		}
	}

	private static string GetFileName(string path) {
		var normalized = path.Replace('\\', '/');
		var index = normalized.LastIndexOf('/');
		return index >= 0 ? normalized[(index + 1)..] : normalized;
	}
}
