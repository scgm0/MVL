using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MVL.Utils.Launch;

public sealed record LaunchOutcome(bool Success, bool Cancelled, LaunchStep? Step, LaunchStepResult? Result);

public sealed class LaunchPipeline(IReadOnlyList<LaunchStep> steps) {
	public event Action<LaunchStep, LaunchStage, string, string>? StepChanged;

	public event Action<int, int>? ProgressChanged;

	public IReadOnlyList<LaunchStep> Steps => steps;

	public async Task<LaunchOutcome> RunAsync(
		LaunchContext context,
		ILaunchPrompt prompt,
		CancellationToken cancellationToken) {
		var total = steps.Count;
		ProgressChanged?.Invoke(0, total);

		for (var index = 0; index < total; index++) {
			cancellationToken.ThrowIfCancellationRequested();
			var step = steps[index];
			context.Report = (stage, message, detail) => StepChanged?.Invoke(step, stage, message, detail);
			StepChanged?.Invoke(step, LaunchStage.Running, step.Description, string.Empty);

			LaunchStepResult result;
			try {
				result = await step.Handler(context, prompt, cancellationToken);
			} catch (OperationCanceledException) {
				result = LaunchStepResult.Cancelled();
			} catch (Exception exception) {
				Log.Error($"启动步骤“{step.Title}”执行失败: {exception}");
				result = LaunchStepResult.Failed("启动步骤执行失败", $"{exception.GetType().Name}: {exception.Message}");
			}

			context.Report = null;
			StepChanged?.Invoke(step, result.Stage, result.Message, result.Detail);
			ProgressChanged?.Invoke(index + 1, total);

			if (result.Stage is LaunchStage.Cancelled) {
				return new(false, true, step, result);
			}

			if (result.Stage is LaunchStage.Failed || (result.Stage is LaunchStage.Warning && !result.CanContinue)) {
				return new(false, false, step, result);
			}
		}

		return new(true, false, null, null);
	}
}
