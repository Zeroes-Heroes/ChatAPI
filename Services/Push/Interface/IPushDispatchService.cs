using Services.Push.Models;

namespace Services.Push.Interface;

/// <summary>
/// Runs one claimed task: decides every undecided recipient with the checks made right before sending
/// (rights and read state for message pushes; trust, device setting and presence for every push), sends,
/// records each decision, and hands the task back to <see cref="IPushTaskStore"/>.
/// </summary>
public interface IPushDispatchService
{
	Task<PushDispatchOutcome> DispatchAsync(PushTaskClaim claim, CancellationToken ct = default);
}
