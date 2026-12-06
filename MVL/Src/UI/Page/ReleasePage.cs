using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using MVL.UI.Item;
using MVL.UI.Window;
using MVL.Utils;
using MVL.Utils.Game;
using MVL.Utils.Help;

namespace MVL.UI.Page;

public partial class ReleasePage : MenuPage {
	private const string OfficialReleaseListUrl = "https://api.vintagestory.at/stable-unstable.json";

	[Export]
	private PackedScene? _gameDownloadScene;

	[Export]
	private Button? _addReleaseButton;

	[Export]
	private PackedScene? _releaseItemScene;

	[Export]
	private Container? _grid;

	private InstalledGamesImport? _installedGamesImport;

	public override void _Ready() {
		_gameDownloadScene.NotNull();
		_addReleaseButton.NotNull();
		_releaseItemScene.NotNull();
		_grid.NotNull();
		VisibilityChanged += OnVisibilityChanged;
		_addReleaseButton.Pressed += AddReleaseButtonOnPressed;
		Tools.SceneTree.Root.FilesDropped += ImportGame;
	}

	private void ImportGame(string gamePath) { ImportGame([gamePath]); }

	private async void ImportGame(string[] files) {
		var list = new List<string>();
		foreach (var path in files) {
			if (DirAccess.DirExistsAbsolute(path)) {
				list.Add(path);
				continue;
			}

			if (!File.Exists(path) || !IsSupportedArchive(path)) {
				continue;
			}

			try {
				var importedPath = await ImportArchiveAsync(path);
				if (!string.IsNullOrEmpty(importedPath)) {
					list.Add(importedPath);
				}
			} catch (Exception exception) {
				Log.Error("导入游戏失败", exception);
			}
		}

		if (list.Count <= 0) {
			return;
		}

		_installedGamesImport ??= UI.Main.Instance!.InstantiateInstalledGamesImport();
		await _installedGamesImport.ShowInstalledGames(list);

		_installedGamesImport.Import -= UpdateList;
		_installedGamesImport.Import += UpdateList;
	}

	private static bool IsSupportedArchive(string path) {
#if GODOT_WINDOWS
		return path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
#else
		return path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
			path.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase);
#endif
	}

	private async Task<string?> ImportArchiveAsync(string archivePath) {
		var main = UI.Main.Instance;
		if (main is null || _gameDownloadScene is null) {
			return null;
		}

		var window = _gameDownloadScene.Instantiate<GameDownloadWindow>();
		main.AddChild(window);
		window.Hidden += window.QueueFree;
		return await window.ImportArchiveAsync(archivePath);
	}

	private void UpdateList(List<string> gamePaths) {
		_installedGamesImport!.Import -= UpdateList;
		if (gamePaths.Count <= 0) {
			return;
		}

		UpdateList();
	}

	private async void AddReleaseButtonOnPressed() {
		var downloadWindow = _gameDownloadScene!.Instantiate<GameDownloadWindow>();
		UI.Main.Instance?.AddChild(downloadWindow);
		await downloadWindow.Show();
		var releaseListUrl = OfficialReleaseListUrl;
		if (UI.Main.BaseConfig.UseThirdPartyGameDownload) {
			var customReleaseListUrl = UI.Main.BaseConfig.ThirdPartyGameLink.Trim();
			if (!string.IsNullOrWhiteSpace(customReleaseListUrl)) {
				releaseListUrl = customReleaseListUrl;
			}
		}

		downloadWindow.UpdateDownloadList(releaseListUrl);
		downloadWindow.InstallGame += ImportGame;
		downloadWindow.Hidden += downloadWindow.QueueFree;
	}

	private void OnVisibilityChanged() { UpdateList(); }

	public void UpdateList() {
		foreach (var child in _grid!.GetChildren()) {
			if (child == _addReleaseButton) {
				continue;
			}

			child.QueueFree();
		}

		if (!Visible) {
			return;
		}

		UI.Main.CheckReleaseInfo();
		var list = UI.Main.ReleaseInfos.Values.OrderByDescending(info => info.Version, GameVersion.Comparer);

		var i = 1;
		foreach (var info in list) {
			var item = _releaseItemScene!.Instantiate<ReleaseItem>();
			item.ReleaseInfo = info;
			item.Modulate = item.Modulate with { A = 0 };
			_grid!.AddChild(item);
			using var tween = item.CreateTween();
			tween.TweenProperty(item, "modulate:a", 1, 0.4f).SetDelay(i * 0.1);
			i++;
		}
	}
}