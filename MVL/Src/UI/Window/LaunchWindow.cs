using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using MVL.UI;
using MVL.UI.Item;
using MVL.Utils;
using MVL.Utils.Config;
using MVL.Utils.Help;
using MVL.Utils.Launch;

namespace MVL.UI.Window;

public partial class LaunchWindow : BaseWindow, ILaunchPrompt {
	[Export]
	private PackedScene? _stepItemScene;

	[Export]
	private PackedScene? _apiModReleasesWindowScene;

	[Export]
	private Label? _subtitleLabel;

	[Export]
	private ProgressBar? _progressBar;

	[Export]
	private VBoxContainer? _stepList;

	[Export]
	private VBoxContainer? _problemPanel;

	[Export]
	private ScrollContainer? _stepScroll;

	[Export]
	private RichTextLabel? _problemMessage;

	[Export]
	private HBoxContainer? _problemButtons;

	[Export]
	private Button? _retryButton;

	[Export]
	private Button? _openLogButton;

	[Export]
	private Button? _copyDetailButton;

	public ModpackConfig? ModpackConfig { get; set; }

	public event Action<LaunchProcess>? LaunchSucceeded;

	public event Action? LaunchAborted;

	public event Action? RetryRequested;

	private readonly Dictionary<string, LaunchStepItem> _items = [];
	private CancellationTokenSource? _cancellation;
	private TaskCompletionSource<LaunchChoice>? _prompt;
	private LaunchPipeline? _pipeline;
	private LaunchContext? _context;
	private LaunchStepItem? _currentStepItem;
	private string _lastProblemMessage = string.Empty;
	private string _lastProblemDetail = string.Empty;
	private bool _finished;
	private bool _aborted;

	public override void _Ready() {
		base._Ready();
		_stepItemScene.NotNull();
		_apiModReleasesWindowScene.NotNull();
		_subtitleLabel.NotNull();
		_progressBar.NotNull();
		_stepList.NotNull();
		_problemPanel.NotNull();
		_stepScroll.NotNull();
		_problemMessage.NotNull();
		_problemButtons.NotNull();
		_retryButton.NotNull();
		_openLogButton.NotNull();
		_copyDetailButton.NotNull();
		ModpackConfig.NotNull();

		TitleLabel!.Text = "正在启动游戏";
		_subtitleLabel!.Text = $"{ModpackConfig.ModpackName.GetText()} / {ModpackConfig.GameVersion?.ShortGameVersion ?? "未知版本"}";
		_progressBar!.Value = 0;
		_problemPanel!.Hide();
		_retryButton!.Hide();
		_copyDetailButton!.Hide();
		CancelButton!.Text = "取消";
		OkButton!.Text = "关闭";
		OkButton.Hide();

		CancelButton.Pressed += CancelButtonOnPressed;
		OkButton.Pressed += OkButtonOnPressed;
		_retryButton.Pressed += RetryButtonOnPressed;
		_openLogButton.Pressed += OpenLogButtonOnPressed;
		_copyDetailButton.Pressed += CopyDetailButtonOnPressed;
		_cancellation = new();
	}

	public override async Task Show() {
		await base.Show();
		if (_pipeline is null) {
			StartPipeline();
		}
	}

	private void StartPipeline() {
		var steps = LaunchSteps.Create();
		foreach (var step in steps) {
			var item = _stepItemScene!.Instantiate<LaunchStepItem>();
			_stepList!.AddChild(item);
			item.Setup(step);
			item.Resized += () => {
				if (_currentStepItem == item) {
					ScrollToCurrentStep();
				}
			};
			_items[step.Id] = item;
		}

		_context = new LaunchContext {
			ModpackConfig = ModpackConfig!,
			ApiModReleasesWindowScene = _apiModReleasesWindowScene
		};

		if (!string.IsNullOrEmpty(Main.BaseConfig.CurrentAccount) &&
			Main.Accounts.TryGetValue(Main.BaseConfig.CurrentAccount, out var account)) {
			_context.Account = account;
		}

		_pipeline = new LaunchPipeline(steps);
		_pipeline.StepChanged += OnStepChanged;
		_pipeline.ProgressChanged += OnProgressChanged;
		_progressBar!.MaxValue = steps.Count;
		_ = RunPipelineAsync();
	}

	private async Task RunPipelineAsync() {
		try {
			var outcome = await _pipeline!.RunAsync(_context!, this, _cancellation!.Token);
			_finished = true;

			if (outcome.Success) {
				await OnLaunchSuccessAsync();
				return;
			}

			if (outcome.Cancelled) {
				NotifyAborted();
				await CloseWindowAsync();
				return;
			}

			ShowFailure(outcome);
		} catch (OperationCanceledException) {
			_finished = true;
			NotifyAborted();
			await CloseWindowAsync();
		} catch (Exception exception) {
			_finished = true;
			Log.Error("启动流程异常", exception);
			NotifyAborted();
			ShowFailure(new LaunchOutcome(false, false, null,
				LaunchStepResult.Failed("启动流程异常", exception.Message)));
		}
	}

	private async Task OnLaunchSuccessAsync() {
		TitleLabel!.Text = "启动成功";
		_progressBar!.Value = _progressBar.MaxValue;
		_problemPanel!.Hide();
		CancelButton!.Hide();
		OkButton!.Hide();
		_retryButton!.Hide();
		_copyDetailButton!.Hide();

		if (_context?.LaunchProcess is null) {
			NotifyAborted();
			ShowFailure(new LaunchOutcome(false, false, null,
				LaunchStepResult.Failed("未获取到游戏进程")));
			return;
		}

		await ToSignal(GetTree().CreateTimer(0.8), SceneTreeTimer.SignalName.Timeout);
		var launchProcess = _context.LaunchProcess;
		await Hide();
		LaunchSucceeded?.Invoke(launchProcess);
		QueueFree();
	}

	private void ShowFailure(LaunchOutcome outcome) {
		TitleLabel!.Text = "启动失败";
		CancelButton!.Hide();
		OkButton!.Text = "关闭";
		OkButton.Show();
		_retryButton!.Show();
		_problemPanel!.Hide();
		NotifyAborted();

		if (outcome.Result is { } result) {
			ShowProblemMessage(result.Message, result.Detail);
		}
	}

	private void NotifyAborted() {
		if (_aborted) {
			return;
		}

		_aborted = true;
		LaunchAborted?.Invoke();
	}

	private void OnStepChanged(LaunchStep step, LaunchStage stage, string message, string detail) {
		if (!_items.TryGetValue(step.Id, out var item)) {
			return;
		}

		item.SetState(stage, PathMasking.Mask(message), PathMasking.Mask(detail));
		_currentStepItem = item;
		if (stage is LaunchStage.Running or LaunchStage.Warning) {
			ScrollToCurrentStep();
		}
	}

	private void ScrollToCurrentStep() {
		if (_currentStepItem is null || _stepScroll is null) {
			return;
		}

		Callable.From(SmoothScrollToCurrentStep).CallDeferred();
	}

	private void SmoothScrollToCurrentStep() {
		if (!IsInstanceValid(_stepScroll) ||
			!IsInstanceValid(_stepList) ||
			_currentStepItem is null ||
			!IsInstanceValid(_currentStepItem)) {
			return;
		}

		var viewHeight = _stepScroll!.Size.Y;
		if (viewHeight <= 0) {
			return;
		}

		var maxScroll = Math.Max(0, (int)Math.Ceiling(_stepList!.Size.Y - viewHeight));
		var target = Math.Clamp((int)Math.Round(_currentStepItem.Position.Y - 6), 0, maxScroll);
		if (target == _stepScroll.ScrollVertical) {
			return;
		}

		_stepScroll.Call("scroll_y_to", (float)-target, 0.25f);
	}

	private void OnProgressChanged(int value, int maximum) {
		if (!IsInstanceValid(this)) {
			return;
		}

		_progressBar!.MaxValue = Math.Max(1, maximum);
		_progressBar.Value = value;
	}

	public async Task<LaunchChoice> AskAsync(LaunchChoiceRequest request, CancellationToken cancellationToken) {
		if (_prompt is not null) {
			throw new InvalidOperationException("已有等待处理的启动提示");
		}

		_prompt = new(TaskCreationOptions.RunContinuationsAsynchronously);
		var inline = request.Inline && _currentStepItem is not null && IsInstanceValid(_currentStepItem);
		if (inline) {
			_currentStepItem!.ShowPrompt(request, choice => _prompt?.TrySetResult(choice));
			ScrollToCurrentStep();
		} else {
			ShowProblem(request);
		}

		using var registration = cancellationToken.Register(() => _prompt?.TrySetCanceled(cancellationToken));
		try {
			return await _prompt.Task;
		} finally {
			_prompt = null;
			if (inline && IsInstanceValid(_currentStepItem)) {
				_currentStepItem!.HidePrompt();
			} else {
				HideProblem();
			}
		}
	}

	private void ShowProblem(LaunchChoiceRequest request) {
		ShowProblemMessage(request.Message, request.Detail);

		foreach (var child in _problemButtons!.GetChildren()) {
			child.Free();
		}

		foreach (var option in request.Options) {
			var button = new Button {
				Text = option.Text
			};
			if (option.Prominent) {
				button.ThemeTypeVariation = "ProminentButton";
			}

			var choice = option.Choice;
			button.Pressed += () => _prompt?.TrySetResult(choice);
			_problemButtons.AddChild(button);
		}
	}

	private void ShowProblemMessage(string message, string detail) {
		message = PathMasking.Mask(message);
		detail = PathMasking.Mask(detail);
		_problemPanel!.Show();
		_lastProblemMessage = message;
		_lastProblemDetail = detail;
		var hasDetail = !string.IsNullOrWhiteSpace(detail);
		_problemMessage!.FitContent = !hasDetail;
		_problemMessage.ScrollActive = hasDetail;
		var detailHeight = Math.Clamp((detail.Count(c => c == '\n') + 1) * 18, 64, 140);
		_problemMessage.CustomMinimumSize = hasDetail ? new Vector2(0, detailHeight) : Vector2.Zero;
		_problemMessage.Text = hasDetail ? $"{message}\n[font_size=12]{detail}[/font_size]" : message;
		_copyDetailButton!.Visible = hasDetail;
		ScrollToCurrentStep();
	}

	private void HideProblem() {
		if (IsInstanceValid(_problemPanel)) {
			_problemPanel!.Hide();
		}

		if (IsInstanceValid(_problemMessage)) {
			_problemMessage!.FitContent = true;
			_problemMessage.ScrollActive = false;
			_problemMessage.CustomMinimumSize = Vector2.Zero;
		}

		if (IsInstanceValid(_copyDetailButton)) {
			_copyDetailButton!.Hide();
		}

		if (!IsInstanceValid(_problemButtons)) {
			return;
		}

		foreach (var child in _problemButtons!.GetChildren()) {
			child.Free();
		}
	}

	protected override void CancelButtonOnPressed() {
		if (_finished) {
			_ = CloseWindowAsync();
			return;
		}

		CancelButton!.Disabled = true;
		_cancellation?.Cancel();
	}

	private async void OkButtonOnPressed() {
		OkButton!.Disabled = true;
		await CloseWindowAsync();
	}

	private void RetryButtonOnPressed() {
		_retryButton!.Disabled = true;
		RetryRequested?.Invoke();
	}

	private void CopyDetailButtonOnPressed() {
		var text = _problemMessage is not null && IsInstanceValid(_problemMessage)
			? _problemMessage.GetParsedText()
			: string.IsNullOrWhiteSpace(_lastProblemDetail)
				? _lastProblemMessage
				: $"{_lastProblemMessage}\n\n{_lastProblemDetail}";
		if (string.IsNullOrWhiteSpace(text)) {
			return;
		}

		DisplayServer.ClipboardSet(text);
		Log.Info("已复制启动诊断信息到剪贴板");
	}

	private static void OpenLogButtonOnPressed() {
		OS.ShellOpen(Paths.LogFolder);
	}

	private async Task CloseWindowAsync() {
		if (_prompt is not null) {
			_prompt.TrySetCanceled();
		}

		await Hide();
		QueueFree();
	}

	public override void _ExitTree() {
		_cancellation?.Cancel();
		_cancellation?.Dispose();
		_cancellation = null;
		_prompt?.TrySetCanceled();
		_prompt = null;
		base._ExitTree();
	}
}
