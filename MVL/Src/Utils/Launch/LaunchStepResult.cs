namespace MVL.Utils.Launch;

public sealed record LaunchStepResult {
	public required LaunchStage Stage { get; init; }

	public string Message { get; init; } = string.Empty;

	public string Detail { get; init; } = string.Empty;

	public bool CanContinue { get; init; } = true;

	public static LaunchStepResult Success(string message, string detail = "") =>
		new() { Stage = LaunchStage.Success, Message = message, Detail = detail };

	public static LaunchStepResult Warning(string message, string detail = "", bool canContinue = true) =>
		new() { Stage = LaunchStage.Warning, Message = message, Detail = detail, CanContinue = canContinue };

	public static LaunchStepResult Failed(string message, string detail = "") =>
		new() { Stage = LaunchStage.Failed, Message = message, Detail = detail, CanContinue = false };

	public static LaunchStepResult Skipped(string message, string detail = "") =>
		new() { Stage = LaunchStage.Skipped, Message = message, Detail = detail };

	public static LaunchStepResult Cancelled(string? message = null, string detail = "") =>
		new() {
			Stage = LaunchStage.Cancelled, Message = message ?? "已取消".ToString(),
			Detail = detail, CanContinue = false
		};
}
