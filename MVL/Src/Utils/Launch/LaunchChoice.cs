using System.Collections.Generic;

namespace MVL.Utils.Launch;

public enum LaunchChoice {
	Continue,
	Retry,
	IgnoreOnce,
	CompleteDependencies,
	Download,
	Cancel
}

public sealed record LaunchChoiceOption(LaunchChoice Choice, string Text, bool Prominent = false);

public sealed record LaunchChoiceRequest {
	public required string Message { get; init; }

	public string Detail { get; init; } = string.Empty;

	public bool Inline { get; init; }

	public IReadOnlyList<LaunchChoiceOption> Options { get; init; } = [];
}
