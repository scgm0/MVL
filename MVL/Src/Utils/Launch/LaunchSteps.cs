using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CSemVer;
using Flurl.Http;
using Godot;
using MVL.UI;
using MVL.UI.Window;
using MVL.Utils.Config;
using MVL.Utils.Game;

namespace MVL.Utils.Launch;

public static class LaunchSteps {
	static private readonly TimeSpan AccountValidationTimeout = TimeSpan.FromSeconds(15);
	static private readonly TimeSpan InitializationTimeout = TimeSpan.FromSeconds(60);

	public static IReadOnlyList<LaunchStep> Create() => [
		new("modpack", "校验整合包与游戏版本", "正在检查整合包和游戏版本...", false, ValidateModpackAsync),
		new("game-files", "校验游戏目录", "正在检查游戏程序集...", false, ValidateGameFilesAsync),
		new("mod-dependencies", "检查模组依赖", "正在检查模组依赖...", false, CheckModDependenciesAsync),
		new("dotnet", "检测 .NET 运行时", "正在检测 .NET 运行时...", false, CheckDotNetAsync),
		new("account", "验证账号会话", "正在验证账号登录状态...", false, ValidateAccountAsync),
		new("prepare", "准备启动环境", "正在准备 VSRun 与启动参数...", false, PrepareAsync),
		new("start", "启动游戏进程", "正在启动游戏进程...", false, StartAsync),
		new("complete", "启动完成", "游戏已启动。", false, CompleteAsync)
	];

	static private Task<LaunchStepResult> ValidateModpackAsync(
		LaunchContext context,
		ILaunchPrompt prompt,
		CancellationToken cancellationToken) {
		var config = context.ModpackConfig;
		if (string.IsNullOrEmpty(config.Path) || !Directory.Exists(config.Path)) {
			return Task.FromResult(LaunchStepResult.Failed("整合包路径无效",
				string.Format(TranslationServer.Translate("路径不存在或不可访问：{0}"), config.Path)));
		}

		var releaseInfo = config.ReleaseInfo;
		if (releaseInfo is null) {
			return Task.FromResult(LaunchStepResult.Failed("未找到游戏版本",
				"整合包没有绑定可用的游戏版本，请先在整合界面选择版本。"));
		}

		if (string.IsNullOrEmpty(releaseInfo.Path) || !Directory.Exists(releaseInfo.Path)) {
			return Task.FromResult(LaunchStepResult.Failed("游戏目录无效",
				string.Format(TranslationServer.Translate("游戏目录不存在：{0}"), releaseInfo.Path)));
		}

		context.ReleaseInfo = releaseInfo;
		context.GamePath = releaseInfo.Path;
		context.DataPath = config.Path;
		return Task.FromResult(LaunchStepResult.Success(
			$"{config.ModpackName.GetText()} / {releaseInfo.Version.ShortGameVersion}",
			string.Format(TranslationServer.Translate("游戏目录：{0}"), releaseInfo.Path)));
	}

	static private Task<LaunchStepResult> ValidateGameFilesAsync(
		LaunchContext context,
		ILaunchPrompt prompt,
		CancellationToken cancellationToken) {
		string[] requiredFiles = ["Vintagestory.dll", "VintagestoryAPI.dll"];
		var missing = requiredFiles
			.Where(file => !File.Exists(Path.Combine(context.GamePath, file)))
			.ToArray();

		if (missing.Length > 0) {
			return Task.FromResult(LaunchStepResult.Failed("游戏文件不完整",
				string.Format(TranslationServer.Translate("缺少文件：{0}"), string.Join(", ", missing))));
		}

		var detail = string.Format(TranslationServer.Translate("游戏目录：{0}"), context.GamePath);
		return Task.FromResult(LaunchStepResult.Success("游戏程序集完整", detail));
	}

	static private async Task<LaunchStepResult> CheckModDependenciesAsync(
		LaunchContext context,
		ILaunchPrompt prompt,
		CancellationToken cancellationToken) {
		var config = context.ModpackConfig;
		try {
			await config.UpdateModsAsync();
			Log.Info($"启动前检查模组依赖，共 {config.Mods.Count} 个模组");
		} catch (Exception exception) {
			Log.Error("读取模组信息失败", exception);
			return LaunchStepResult.Failed("无法读取模组信息", exception.Message);
		}

		var attemptedDownload = false;
		while (true) {
			cancellationToken.ThrowIfCancellationRequested();
			context.Report?.Invoke(LaunchStage.Running, "正在检查模组依赖...", string.Empty);
			var missing = FindMissingDependencies(config, context.IgnoredDependencies);
			if (missing.Count == 0) {
				Log.Info("启动前模组依赖检查通过");
				var successDetail = attemptedDownload
					? "下载依赖后已重新检查模组依赖。".ToString()
					: string.Format(TranslationServer.Translate("已检查 {0} 个模组。"), config.Mods.Count);
				return LaunchStepResult.Success("模组依赖完整", successDetail);
			}

			Log.Warn($"启动前发现 {missing.Count} 个缺失依赖: {string.Join(", ", missing.Select(item => item.Dependency.ModId))}");
			var detail = BuildMissingDependencyDetail(missing);
			if (attemptedDownload) {
				detail += "\n\n" + TranslationServer.Translate("下载依赖后仍缺少依赖，请确认下载已完成并重新检测。");
			}

			context.Report?.Invoke(LaunchStage.Warning,
				string.Format(TranslationServer.Translate("缺少 {0} 个依赖模组"), missing.Count), detail);
			var choice = await prompt.AskAsync(new LaunchChoiceRequest {
				Message = string.Format(TranslationServer.Translate("检测到 {0} 个缺失的依赖模组。"), missing.Count),
				Detail = detail,
				Options = [
					new(LaunchChoice.CompleteDependencies, "下载依赖", true),
					new(LaunchChoice.IgnoreOnce, "忽略")
				]
			}, cancellationToken);

			switch (choice) {
				case LaunchChoice.CompleteDependencies:
					attemptedDownload = true;
					context.Report?.Invoke(LaunchStage.Running,
						"正在获取依赖模组信息...", string.Empty);
					var opened = await OpenDependencyDownloadAsync(context, missing
						.Select(item => item.Dependency)
						.ToArray(), cancellationToken);
					if (!opened) {
						var names = string.Join("、", missing.Select(item => item.Dependency.ModId));
						return LaunchStepResult.Failed("未找到可下载的依赖版本",
							string.Format(TranslationServer.Translate("ModDB 中没有找到以下依赖与当前游戏版本兼容的版本：{0}"), names) +
							"\n" + TranslationServer.Translate("请检查网络连接，或手动下载后重试。"));
					}

					break;
				case LaunchChoice.IgnoreOnce:
					Log.Warn($"已忽略缺失依赖: {string.Join(", ", missing.Select(item => item.Dependency.ModId))}");
					foreach (var item in missing) {
						context.IgnoredDependencies.Add(item.Dependency.ModId);
					}

					return LaunchStepResult.Warning("已忽略缺失依赖", detail);
				case LaunchChoice.Cancel:
					return LaunchStepResult.Cancelled();
			}
		}
	}

	private sealed class MissingDependency {
		public required ModDependency Dependency { get; set; }

		public HashSet<string> RequiredBy { get; } = new(StringComparer.OrdinalIgnoreCase);
	}

	static private List<MissingDependency> FindMissingDependencies(
		ModpackConfig config,
		ISet<string> ignoredDependencies) {
		var installed = config.Mods.Values.ToArray();
		var missing = new Dictionary<string, MissingDependency>(StringComparer.OrdinalIgnoreCase);

		foreach (var mod in installed) {
			foreach (var dependency in mod.Dependencies) {
				var modId = dependency.ModId;
				if (string.IsNullOrWhiteSpace(modId) ||
					ModInfo.IsSystemModId(modId) ||
					ignoredDependencies.Contains(modId)) {
					continue;
				}

				var requiredVersion = ParseDependencyVersion(dependency.Version);
				var satisfied = installed.Any(candidate =>
					candidate.ModId.Equals(modId, StringComparison.OrdinalIgnoreCase) &&
					ParseDependencyVersion(candidate.Version) >= requiredVersion);
				if (satisfied) {
					continue;
				}

				if (missing.TryGetValue(modId, out var existing)) {
					if (requiredVersion > ParseDependencyVersion(existing.Dependency.Version)) {
						existing.Dependency = dependency;
					}

					existing.RequiredBy.Add(mod.Name);
				} else {
					var item = new MissingDependency {
						Dependency = dependency
					};
					item.RequiredBy.Add(mod.Name);
					missing[modId] = item;
				}
			}
		}

		return missing.Values
			.OrderBy(item => item.Dependency.ModId, StringComparer.OrdinalIgnoreCase)
			.ToList();
	}

	static private string BuildMissingDependencyDetail(IEnumerable<MissingDependency> missing) {
		var builder = new StringBuilder();
		builder.AppendLine(TranslationServer.Translate("以下依赖在当前整合包中缺失或版本不足："));
		foreach (var item in missing) {
			builder.AppendLine(string.Format(TranslationServer.Translate("• [b]{0}[/b] {1}"),
				item.Dependency.ModId, item.Dependency.Version));
			if (item.RequiredBy.Count > 0) {
				builder.AppendLine(string.Format(TranslationServer.Translate("  需要者：{0}"),
					string.Join("、", item.RequiredBy)));
			}
		}

		return builder.ToString().TrimEnd();
	}

	static private SVersion ParseDependencyVersion(string? version) =>
		!string.IsNullOrWhiteSpace(version) &&
		SVersion.TryParse(version.Replace('*', '0'), out var parsed)
			? parsed
			: SVersion.ZeroVersion;

	static private async Task<bool> OpenDependencyDownloadAsync(
		LaunchContext context,
		IReadOnlyList<ModDependency> dependencies,
		CancellationToken cancellationToken) {
		var scene = context.ApiModReleasesWindowScene;
		var main = Main.Instance;
		if (scene is null || main is null) {
			return false;
		}

		var releases = await FetchDependencyReleasesAsync(
			context.ModpackConfig, dependencies, cancellationToken);
		cancellationToken.ThrowIfCancellationRequested();
		if (releases.Count == 0) {
			return false;
		}

		var window = scene.Instantiate<ApiModReleasesWindow>();
		window.ModDependencies = releases;
		var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		void OnHidden() {
			if (GodotObject.IsInstanceValid(window)) {
				window.QueueFree();
			}

			closed.TrySetResult(true);
		}

		window.Hidden += OnHidden;
		main.AddChild(window);
		try {
			await window.Show();
			await closed.Task.WaitAsync(cancellationToken);
		} catch (OperationCanceledException) {
			if (GodotObject.IsInstanceValid(window)) {
				window.QueueFree();
			}

			throw;
		} catch {
			if (GodotObject.IsInstanceValid(window)) {
				window.QueueFree();
			}

			throw;
		} finally {
			if (GodotObject.IsInstanceValid(window)) {
				window.Hidden -= OnHidden;
			}
		}

		await context.ModpackConfig.UpdateModsAsync();
		return true;
	}

	static private async Task<List<(ApiModInfo, ApiModRelease, ModpackConfig)>> FetchDependencyReleasesAsync(
		ModpackConfig config,
		IReadOnlyList<ModDependency> dependencies,
		CancellationToken cancellationToken) {
		var list = new List<(ApiModInfo, ApiModRelease, ModpackConfig)>();
		foreach (var dependency in dependencies) {
			cancellationToken.ThrowIfCancellationRequested();
			try {
				var url = $"https://mods.vintagestory.at/api/mod/{dependency.ModId}";
				await using var result = await url.GetStreamAsync();
				var status = await JsonSerializer.DeserializeAsync(
					result,
					SourceGenerationContext.Default.ApiStatusModInfo,
					cancellationToken);
				if (status.StatusCode is not "200" || status.Mod is null) {
					continue;
				}

				var apiModInfo = status.Mod.Value;
				var requiredVersion = ParseDependencyVersion(dependency.Version);
				var orderedReleases = apiModInfo.Releases
					.OrderByDescending(release => ParseDependencyVersion(release.ModVersion))
					.ToArray();
				var gameVersion = config.GameVersion;
				var release = orderedReleases.Cast<ApiModRelease?>().FirstOrDefault(candidate => {
					var releaseVersion = ParseDependencyVersion(candidate?.ModVersion);
					if (releaseVersion < requiredVersion) {
						return false;
					}

					return gameVersion is not { } version ||
						candidate!.Value.Tags.Any(tag =>
							GameVersion.ComparerVersion(version, new GameVersion(tag)) >= 0);
				});

				if (release is null) {
					continue;
				}

				list.Add((apiModInfo with { Releases = orderedReleases }, release.Value, config));
			} catch (OperationCanceledException) {
				throw;
			} catch (Exception exception) {
				Log.Error($"获取依赖模组 {dependency.ModId} 信息失败", exception);
			}
		}

		return list;
	}

	static private async Task<LaunchStepResult> CheckDotNetAsync(
		LaunchContext context,
		ILaunchPrompt prompt,
		CancellationToken cancellationToken) {
		var apiPath = Path.Combine(context.GamePath, "VintagestoryAPI.dll");
		var (_, gameFramework) = await Tools.GetTargetFrameworkAsync(apiPath);
		var vsRunFramework = Tools.VSRunTargetFramework;
		var requiredVersion = gameFramework >= vsRunFramework ? gameFramework : vsRunFramework;
		context.RequiredDotNetVersion = requiredVersion;

		var retried = false;
		while (true) {
			cancellationToken.ThrowIfCancellationRequested();
			context.Report?.Invoke(LaunchStage.Running, "正在检测 .NET 运行时...", string.Empty);
			Tools.RefreshDotNetPath();
			var check = await Tools.CheckDotNetAsync(requiredVersion);
			context.DotNetCheck = check;

			if (check.Success) {
				return LaunchStepResult.Success(
					string.Format(TranslationServer.Translate("已检测到 .NET {0} (x64)"), requiredVersion.Major),
					BuildDotNetDetail(check, gameFramework, vsRunFramework));
			}

			var detail = BuildDotNetDetail(check, gameFramework, vsRunFramework);
			if (retried) {
				detail += "\n\n" + TranslationServer.Translate("安装完成后如仍未检测到，请重启启动器。");
			}

			context.Report?.Invoke(LaunchStage.Warning, "缺少可用的 .NET 运行时", detail);
			var choice = await prompt.AskAsync(new LaunchChoiceRequest {
				Message = BuildDotNetMessage(check, requiredVersion),
				Detail = detail,
				Options = [
					new(LaunchChoice.Download,
						string.Format(TranslationServer.Translate("下载 .NET {0} (x64)"), requiredVersion.Major), true),
					new(LaunchChoice.Retry, "重新检测"),
					new(LaunchChoice.Continue, "强制启动"),
					new(LaunchChoice.Cancel, "取消")
				]
			}, cancellationToken);

			switch (choice) {
				case LaunchChoice.Download:
					Tools.RichTextOpenUrl($"https://dotnet.microsoft.com/download/dotnet/{requiredVersion.Major}.0");
					retried = true;
					break;
				case LaunchChoice.Retry:
					retried = true;
					break;
				case LaunchChoice.Continue:
					return LaunchStepResult.Warning(
						"缺少 .NET 运行时，强制启动中", detail);
				case LaunchChoice.Cancel:
					return LaunchStepResult.Cancelled();
			}
		}
	}

	static private async Task<LaunchStepResult> ValidateAccountAsync(
		LaunchContext context,
		ILaunchPrompt prompt,
		CancellationToken cancellationToken) {
		var account = context.Account;
		if (account is null) {
			return LaunchStepResult.Skipped("未登录账号，跳过验证");
		}

		if (account.Offline) {
			return LaunchStepResult.Success("离线账号，跳过验证",
				string.Format(TranslationServer.Translate("账号：{0}"), account.PlayerName));
		}

		while (true) {
			cancellationToken.ThrowIfCancellationRequested();
			context.Report?.Invoke(LaunchStage.Running, "正在验证账号登录状态...", string.Empty);

			try {
				using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
				timeout.CancelAfter(AccountValidationTimeout);
				var valid = await Main.ValidateSessionKeyWithServer(account).WaitAsync(timeout.Token);
				if (valid) {
					return LaunchStepResult.Success("账号验证成功",
						string.Format(TranslationServer.Translate("账号：{0}"), account.PlayerName));
				}

				var choice = await AskAccountAsync(prompt, cancellationToken,
					string.Format(TranslationServer.Translate("账号 [b]{0}[/b] 的登录状态已失效。"), account.PlayerName),
					"请重新登录账号，或选择强制启动。");
				switch (choice) {
					case LaunchChoice.Retry:
						continue;
					case LaunchChoice.Continue:
						return LaunchStepResult.Warning("账号验证失败，强制启动中",
							string.Format(TranslationServer.Translate("账号：{0}\n登录状态无效。"), account.PlayerName));
					case LaunchChoice.Cancel:
						return LaunchStepResult.Cancelled();
				}
			} catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
				var choice = await AskAccountAsync(prompt, cancellationToken,
					"账号验证超时。",
					"无法在限定时间内连接验证服务器，请检查网络后重试。");
				switch (choice) {
					case LaunchChoice.Retry:
						continue;
					case LaunchChoice.Continue:
						return LaunchStepResult.Warning("账号验证超时，强制启动中");
					case LaunchChoice.Cancel:
						return LaunchStepResult.Cancelled();
				}
			} catch (Exception exception) {
				Log.Error("验证账号失败", exception);
				var choice = await AskAccountAsync(prompt, cancellationToken,
					"无法验证账号登录状态。",
					string.Format(TranslationServer.Translate("网络请求失败：{0}"), exception.Message));
				switch (choice) {
					case LaunchChoice.Retry:
						continue;
					case LaunchChoice.Continue:
						return LaunchStepResult.Warning("无法验证账号，强制启动中",
							string.Format(TranslationServer.Translate("账号：{0}\n{1}"), account.PlayerName,
								exception.Message));
					case LaunchChoice.Cancel:
						return LaunchStepResult.Cancelled();
				}
			}
		}
	}

	static private Task<LaunchChoice> AskAccountAsync(
		ILaunchPrompt prompt,
		CancellationToken cancellationToken,
		string message,
		string detail) =>
		prompt.AskAsync(new LaunchChoiceRequest {
			Message = message,
			Detail = detail,
			Options = [
				new(LaunchChoice.Retry, "重试", true),
				new(LaunchChoice.Continue, "强制启动"),
				new(LaunchChoice.Cancel, "取消")
			]
		}, cancellationToken);

	static private Task<LaunchStepResult> PrepareAsync(
		LaunchContext context,
		ILaunchPrompt prompt,
		CancellationToken cancellationToken) {
		try {
			GameLaunchService.Prepare(context);
			return Task.FromResult(LaunchStepResult.Success("启动环境已准备",
				string.Format(TranslationServer.Translate("临时目录：{0}\n主程序集：{1}\n启动命令：{2}"),
					context.TempDir, context.MainAssembly, context.Command)));
		} catch (Exception exception) {
			Log.Error("准备启动环境失败", exception);
			return Task.FromResult(LaunchStepResult.Failed(
				"准备启动环境失败", exception.Message));
		}
	}

	static private async Task<LaunchStepResult> StartAsync(
		LaunchContext context,
		ILaunchPrompt prompt,
		CancellationToken cancellationToken) {
		LaunchProcess launchProcess;
		try {
			launchProcess = GameLaunchService.Start(context);
		} catch (Exception exception) {
			Log.Error("启动游戏进程失败", exception);
			return LaunchStepResult.Failed("启动游戏进程失败", exception.Message);
		}

		try {
			await launchProcess.InitializedTask.WaitAsync(InitializationTimeout, cancellationToken);
			return LaunchStepResult.Success("游戏进程已启动",
				string.Format(TranslationServer.Translate("进程 ID：{0}"), launchProcess.Process.Id));
		} catch (TimeoutException) {
			launchProcess.Dispose();
			context.LaunchProcess = null;
			return LaunchStepResult.Failed("等待游戏初始化超时",
				string.Format(TranslationServer.Translate("超过 {0} 秒仍未收到 VSRun 初始化完成信号。"),
					InitializationTimeout.TotalSeconds.ToString("F0")));
		} catch (OperationCanceledException) {
			launchProcess.Dispose();
			context.LaunchProcess = null;
			throw;
		} catch (Exception exception) {
			launchProcess.Dispose();
			context.LaunchProcess = null;
			return LaunchStepResult.Failed("游戏进程启动失败", exception.Message);
		}
	}

	static private Task<LaunchStepResult> CompleteAsync(
		LaunchContext context,
		ILaunchPrompt prompt,
		CancellationToken cancellationToken) {
		if (context.LaunchProcess is null) {
			return Task.FromResult(LaunchStepResult.Failed("未获取到游戏进程"));
		}

		return Task.FromResult(LaunchStepResult.Success("启动成功"));
	}

	static private string BuildDotNetMessage(DotNetCheckResult check, Version requiredVersion) {
		if (check.IsX64 == false) {
			return string.Format(
				TranslationServer.Translate("检测到 dotnet，但不是 x64 架构。游戏需要 .NET {0} (x64)。"),
				requiredVersion.Major);
		}

		if (string.IsNullOrEmpty(check.RawInfo)) {
			return string.Format(
				TranslationServer.Translate("未找到可用的 dotnet 命令。游戏需要 .NET {0} (x64)。"),
				requiredVersion.Major);
		}

		if (check.InstalledRuntimes.Count > 0) {
			return string.Format(
				TranslationServer.Translate("已安装 .NET 运行时，但缺少 {0}.x (x64)。"),
				requiredVersion.Major);
		}

		return string.Format(TranslationServer.Translate("未检测到 .NET {0} (x64) 运行时。"),
			requiredVersion.Major);
	}

	static private string BuildDotNetDetail(DotNetCheckResult check, Version gameFramework, Version vsRunFramework) {
		var builder = new StringBuilder();
		builder.AppendLine(string.Format(TranslationServer.Translate("[b]游戏目标框架:[/b] .NET {0}"),
			FormatVersion(gameFramework)));
		builder.AppendLine(string.Format(TranslationServer.Translate("[b]VSRun 目标框架:[/b] .NET {0}"),
			FormatVersion(vsRunFramework)));
		builder.AppendLine(string.Format(TranslationServer.Translate("[b]最终需要:[/b] .NET {0} (x64)"),
			check.RequiredVersion.Major));
		builder.AppendLine(string.Format(TranslationServer.Translate("[b]dotnet 路径:[/b] {0}"),
			string.IsNullOrEmpty(check.DotNetPath) ? TranslationServer.Translate("未找到").ToString() : check.DotNetPath));
		builder.AppendLine(string.Format(TranslationServer.Translate("[b]架构检测:[/b] {0}"),
			check.IsX64 switch {
				true => "x64",
				false => TranslationServer.Translate("非 x64"),
				null => TranslationServer.Translate("无法检测")
			}));

		if (check.InstalledRuntimes.Count == 0) {
			builder.AppendLine(TranslationServer.Translate("[b]已安装 Microsoft.NETCore.App:[/b] 未检测到"));
		} else {
			builder.AppendLine(TranslationServer.Translate("[b]已安装 Microsoft.NETCore.App:[/b]"));
			foreach (var runtime in check.InstalledRuntimes) {
				builder.AppendLine("  • " + runtime);
			}
		}

		if (check.MatchingRuntimes.Count > 0) {
			builder.AppendLine(string.Format(TranslationServer.Translate("[b]匹配的运行时:[/b] {0}"),
				string.Join(", ", check.MatchingRuntimes)));
		}

		if (!string.IsNullOrEmpty(check.FailureReason)) {
			builder.AppendLine(string.Format(TranslationServer.Translate("[b]检测结果:[/b] {0}"),
				check.FailureReason));
		}

		return builder.ToString().TrimEnd();
	}

	static private string FormatVersion(Version version) =>
		version.Major > 0 ? $"{version.Major}.{version.Minor}" : TranslationServer.Translate("未知").ToString();
}
