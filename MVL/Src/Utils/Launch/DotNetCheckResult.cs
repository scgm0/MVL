using System;
using System.Collections.Generic;

namespace MVL.Utils.Launch;

public sealed record DotNetCheckResult {
	public required bool Success { get; init; }

	public required Version RequiredVersion { get; init; }

	public string? DotNetPath { get; init; }

	public bool? IsX64 { get; init; }

	public IReadOnlyList<string> InstalledRuntimes { get; init; } = [];

	public IReadOnlyList<string> MatchingRuntimes { get; init; } = [];

	public string? FailureReason { get; init; }

	public string? RawInfo { get; init; }

	public string? RawRuntimes { get; init; }
}
