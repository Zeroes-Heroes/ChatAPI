namespace Services.Push.Models;

public enum PushSendStatus
{
	Sent,

	/// <summary>The provider says the token is no longer valid; the binding is ended.</summary>
	Unregistered,

	/// <summary>Anything else; the recipient is retried.</summary>
	Failed,
}

public sealed record PushSendResult(PushSendStatus Status, string? Error = null)
{
	public static readonly PushSendResult Sent = new(PushSendStatus.Sent);

	public static readonly PushSendResult Unregistered = new(PushSendStatus.Unregistered);

	public static PushSendResult Failed(string error) => new(PushSendStatus.Failed, error);
}
