namespace Services.Hubs.Models;

public class SessionControlEvent
{
	public SessionControlEvent(string sessionId, string reason)
	{
		SessionId = sessionId;
		Reason = reason;
	}

	public SessionControlEvent() { }

	public string SessionId { get; set; } = null!;

	/// <summary>One of docs/sync-contract-v1.md's SessionControlReason names ("Revoked", "Expired", "Draining", "DependencyUnavailable"), as plain text. The client acts on it: only Expired and Revoked end the session.</summary>
	public string Reason { get; set; } = null!;
}
