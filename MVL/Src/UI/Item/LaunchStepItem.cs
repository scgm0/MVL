using System;
using Godot;
using MVL.Utils;
using MVL.Utils.Help;
using MVL.Utils.Launch;

namespace MVL.UI.Item;

public partial class LaunchStepItem : PanelContainer {
	[Export]
	private TextureRect? _icon;

	[Export]
	private Label? _title;

	[Export]
	private Label? _status;

	[Export]
	private RichTextLabel? _detail;

	[Export]
	private HBoxContainer? _actions;

	private IconTexture2D? _iconTexture;
	private Action<LaunchChoice>? _promptCallback;

	public override void _Ready() {
		_icon.NotNull();
		_title.NotNull();
		_status.NotNull();
		_detail.NotNull();
		_actions.NotNull();

		_iconTexture = new IconTexture2D {
			IconSize = 24,
			IconName = "circle"
		};
		_icon.Texture = _iconTexture;
		_detail.Hide();
		_actions.Hide();
	}

	public void Setup(LaunchStep step) {
		if (!IsInstanceValid(this)) {
			return;
		}

		_title!.Text = step.Title;
		_status!.Text = "等待中";
		_detail!.Text = string.Empty;
		_detail.Hide();
		HidePrompt();
		SetIcon("circle", new Color(0.62f, 0.62f, 0.62f));
	}

	public void SetState(LaunchStage stage, string message, string detail) {
		if (!IsInstanceValid(this)) {
			return;
		}

		var (iconName, color) = stage switch {
			LaunchStage.Running => ("reload", new Color(0.55f, 0.75f, 1f)),
			LaunchStage.Success => ("check-circle-outline", new Color(0.45f, 0.85f, 0.55f)),
			LaunchStage.Warning => ("alert-circle-outline", new Color(1f, 0.78f, 0.3f)),
			LaunchStage.Failed => ("close", new Color(1f, 0.4f, 0.4f)),
			LaunchStage.Skipped => ("circle", new Color(0.65f, 0.65f, 0.65f)),
			LaunchStage.Cancelled => ("close", new Color(0.65f, 0.65f, 0.65f)),
			_ => ("circle", new Color(0.62f, 0.62f, 0.62f))
		};

		SetIcon(iconName, color);
		_status!.Text = message;
		_status.Modulate = color;
		_detail!.Text = detail;
		_detail.Visible = !string.IsNullOrWhiteSpace(detail);
	}

	public void ShowPrompt(LaunchChoiceRequest request, Action<LaunchChoice> onChoice) {
		if (!IsInstanceValid(this)) {
			return;
		}

		ClearActions();
		_promptCallback = onChoice;
		foreach (var option in request.Options) {
			var button = new Button {
				Text = option.Text
			};
			if (option.Prominent) {
				button.ThemeTypeVariation = "ProminentButton";
			}

			var choice = option.Choice;
			button.Pressed += () => {
				if (_promptCallback is null) {
					return;
				}

				DisableActions();
				var callback = _promptCallback;
				_promptCallback = null;
				callback(choice);
			};
			_actions!.AddChild(button);
		}

		_actions!.Show();
	}

	public void HidePrompt() {
		if (!IsInstanceValid(this)) {
			return;
		}

		ClearActions();
		_actions!.Hide();
	}

	private void ClearActions() {
		_promptCallback = null;
		if (!IsInstanceValid(_actions)) {
			return;
		}

		foreach (var child in _actions!.GetChildren()) {
			child.Free();
		}
	}

	private void DisableActions() {
		if (!IsInstanceValid(_actions)) {
			return;
		}

		foreach (var child in _actions!.GetChildren()) {
			if (child is Button button) {
				button.Disabled = true;
			}
		}
	}

	private void SetIcon(string iconName, Color color) {
		if (_iconTexture is not null) {
			_iconTexture.IconName = iconName;
		}

		if (_icon is not null) {
			_icon.Modulate = color;
		}
	}
}
