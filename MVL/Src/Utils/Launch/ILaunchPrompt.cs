using System.Threading;
using System.Threading.Tasks;

namespace MVL.Utils.Launch;

public interface ILaunchPrompt {
	Task<LaunchChoice> AskAsync(LaunchChoiceRequest request, CancellationToken cancellationToken);
}
