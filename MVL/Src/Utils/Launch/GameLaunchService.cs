using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Godot;
using MVL.Utils.Extensions;
using SharedLibrary;

namespace MVL.Utils.Launch;

public static partial class GameLaunchService {
	public static DirAccess CopyVsRun() {
		var tmp = DirAccess.CreateTemp("VSRun");
		var tmpRunPath = tmp.GetCurrentDir();
		var vsRunPath = Tools.VSRunDirPath;
		foreach (var file in DirAccess.GetFilesAt(vsRunPath)) {
			var fromPath = vsRunPath.PathJoin(file);
			tmp.Copy(fromPath, tmpRunPath.PathJoin(file).NormalizePath());
		}

		return tmp;
	}

	public static void Prepare(LaunchContext context) {
		var gamePath = context.GamePath;
		var dataPath = context.DataPath;
		var command = context.ModpackConfig.Command;

		if (string.IsNullOrEmpty(command)) {
			command = "%command%";
		} else if (!command.Contains("%command%", StringComparison.Ordinal)) {
			command = "%command% " + command;
		}

		var assemblyName = context.ModpackConfig.MainAssembly;
		if (string.IsNullOrEmpty(assemblyName)) {
			assemblyName = "Vintagestory.dll";
		}

		var mainAssembly = assemblyName
			.Replace("%game_path%", gamePath)
			.Replace("%data_path%", dataPath);

		var tmp = CopyVsRun();
		try {
			var vsRunHook = Path.Combine(tmp.GetCurrentDir(), "VSRun.dll").NormalizePath();
			command = command
				.Replace("%game_path%", gamePath)
				.Replace("%tmp_path%", tmp.GetCurrentDir())
				.Replace("%data_path%", dataPath);

			var environment = LaunchEnvironment.Extract(ref command);
			var packHooks = ExtractStartupHooks(ref command);
			List<string> startupHooks = [vsRunHook];
			AddHooks(startupHooks, packHooks);
			if (environment.Remove("DOTNET_STARTUP_HOOKS", out var environmentHooks)) {
				AddHooks(startupHooks, environmentHooks);
			}

			environment["DOTNET_STARTUP_HOOKS"] =
				string.Join(Path.PathSeparator, startupHooks.Distinct(LaunchEnvironment.NameComparer));
			command = command.Replace("%command%", $"\"{Tools.DotNetPath}\" \"{vsRunHook}\"");

			context.TempDirHandle = tmp;
			context.TempDir = tmp.GetCurrentDir();
			context.Command = command;
			context.MainAssembly = mainAssembly;
			context.Environment = environment;
			context.StartupHooks.Clear();
			context.StartupHooks.AddRange(startupHooks);
			context.RunConfig = new() {
				VintageStoryPath = gamePath,
				VintageStoryDataPath = dataPath,
				AssemblyPath = mainAssembly,
				ExecutableType = ExecutableTypeEnum.StartGame,
				Account = context.Account
			};
		} catch {
			tmp.Dispose();
			throw;
		}
	}

	public static LaunchProcess Start(LaunchContext context) {
		var tempDir = context.TempDirHandle
			?? throw new InvalidOperationException("启动环境尚未准备");
		var startInfo = new ProcessStartInfo {
#if GODOT_WINDOWS
			FileName = "cmd",
			Arguments = $"/c \"chcp 65001 >nul & {context.Command}\"",
#else
			FileName = "bash",
			Arguments = $"-c \"{context.Command}\"",
#endif
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			StandardOutputEncoding = Encoding.UTF8,
			StandardErrorEncoding = Encoding.UTF8,
			UseShellExecute = false,
			CreateNoWindow = true,
			WorkingDirectory = context.GamePath
		};

		foreach (var (key, value) in context.Environment) {
			startInfo.Environment[key] = value;
		}

		startInfo.Environment["VINTAGE_STORY"] = context.GamePath;
		startInfo.Environment["VINTAGE_STORY_PATH"] = context.GamePath;
		startInfo.Environment["RUN_CONFIG"] =
			JsonSerializer.Serialize(context.RunConfig, SourceGenerationContext.Default.RunConfig);

		var process = new Process {
			StartInfo = startInfo,
			EnableRaisingEvents = true
		};

		try {
			process.Start();
		} catch {
			process.Dispose();
			context.TempDirHandle = null;
			tempDir.Dispose();
			throw;
		}

		var launchProcess = new LaunchProcess(process, tempDir);
		context.LaunchProcess = launchProcess;
		_ = PumpStdoutAsync(launchProcess);
		_ = PumpStderrAsync(process);
		return launchProcess;
	}

	static private async Task PumpStdoutAsync(LaunchProcess launchProcess) {
		try {
			while (await launchProcess.Process.StandardOutput.ReadLineAsync() is { } line) {
				if (!launchProcess.InitializedTask.IsCompleted && line.Contains("VS Run Initialize", StringComparison.Ordinal)) {
					launchProcess.MarkInitialized();
				}

				Console.WriteLine(line);
			}

			if (!launchProcess.InitializedTask.IsCompleted) {
				launchProcess.MarkInitializationFailed(new InvalidOperationException("游戏进程未报告初始化完成"));
			}
		} catch (Exception exception) {
			launchProcess.MarkInitializationFailed(exception);
			Log.Error("读取游戏输出失败", exception);
		}
	}

	static private async Task PumpStderrAsync(Process process) {
		try {
			await process.StandardError.BaseStream.CopyToAsync(Console.OpenStandardError());
		} catch (Exception exception) {
			Log.Debug($"读取游戏错误输出失败: {exception.Message}");
		}
	}

	static private readonly Regex StartupHooksPattern = StartupHooksRegex();

	static private string ExtractStartupHooks(ref string command) {
		var match = StartupHooksPattern.Match(command);
		if (!match.Success) {
			return string.Empty;
		}

		var value = match.Groups["value"].Value.Trim('"', '\'');
		command = command.Remove(match.Index, match.Length);
		return value;
	}

	static private void AddHooks(List<string> hooks, string? value) {
		if (string.IsNullOrWhiteSpace(value)) {
			return;
		}

		var span = value.AsSpan();
		while (true) {
			var index = span.IndexOf(Path.PathSeparator);
			if (index < 0) {
				if (!span.IsEmpty) {
					hooks.Add(span.ToString());
				}

				return;
			}

			if (index > 0) {
				hooks.Add(span[..index].ToString());
			}

			span = span[(index + 1)..];
		}
	}

	[GeneratedRegex("""DOTNET_STARTUP_HOOKS=(?<value>"[^"]*"|'[^']*'|\S+)""", RegexOptions.Compiled)]
	static private partial Regex StartupHooksRegex();
}
