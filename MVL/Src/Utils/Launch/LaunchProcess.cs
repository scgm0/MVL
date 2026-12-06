using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Godot;

namespace MVL.Utils.Launch;

public sealed class LaunchProcess : IDisposable {
	private readonly TaskCompletionSource<bool> _initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
	private readonly TaskCompletionSource<bool> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
	private readonly DirAccess? _tempDir;
	private int _disposed;

	public Process Process { get; }

	public Task InitializedTask => _initialized.Task;

	public Task ExitedTask => _exited.Task;

	internal LaunchProcess(Process process, DirAccess? tempDir) {
		Process = process;
		_tempDir = tempDir;
		process.EnableRaisingEvents = true;
		process.Exited += OnExited;

		if (process.HasExited) {
			OnExited(process, EventArgs.Empty);
		}
	}

	internal void MarkInitialized() { _initialized.TrySetResult(true); }

	internal void MarkInitializationFailed(Exception exception) { _initialized.TrySetException(exception); }

	private void OnExited(object? sender, EventArgs eventArgs) {
		_initialized.TrySetException(new InvalidOperationException("游戏进程在初始化完成前退出"));
		_exited.TrySetResult(true);
	}

	public void Dispose() {
		if (Interlocked.Exchange(ref _disposed, 1) != 0) {
			return;
		}

		Process.Exited -= OnExited;

		try {
			if (!Process.HasExited) {
				Process.Kill(true);
			}
		} catch (Exception exception) {
			Log.Debug($"结束游戏进程时出错: {exception.Message}");
		}

		Process.Dispose();
		_tempDir?.Dispose();
	}
}
