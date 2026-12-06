using System;
using System.Threading;
using System.Threading.Tasks;

namespace MVL.Utils.Launch;

public sealed record LaunchStep(
	string Id,
	string Title,
	string Description,
	bool Optional,
	Func<LaunchContext, ILaunchPrompt, CancellationToken, Task<LaunchStepResult>> Handler);
