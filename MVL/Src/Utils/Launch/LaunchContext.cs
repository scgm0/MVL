using System;
using System.Collections.Generic;
using System.Diagnostics;
using Godot;
using MVL.Utils.Config;
using MVL.Utils.Game;
using SharedLibrary;

namespace MVL.Utils.Launch;

public sealed class LaunchContext {
	public required ModpackConfig ModpackConfig { get; init; }

	public ReleaseInfo? ReleaseInfo { get; set; }

	public string GamePath { get; set; } = string.Empty;

	public string DataPath { get; set; } = string.Empty;

	public string Command { get; set; } = string.Empty;

	public string MainAssembly { get; set; } = string.Empty;

	public Version RequiredDotNetVersion { get; set; } = new();

	public DotNetCheckResult? DotNetCheck { get; set; }

	public Account? Account { get; set; }

	public RunConfig RunConfig { get; set; } = new();

	public string? TempDir { get; set; }

	public DirAccess? TempDirHandle { get; set; }

	public Dictionary<string, string?> Environment { get; set; } = new(LaunchEnvironment.NameComparer);

	public List<string> StartupHooks { get; } = [];

	public LaunchProcess? LaunchProcess { get; set; }

	public PackedScene? ApiModReleasesWindowScene { get; set; }

	public HashSet<string> IgnoredDependencies { get; } = new(StringComparer.OrdinalIgnoreCase);

	public Action<LaunchStage, string, string>? Report { get; set; }
}
