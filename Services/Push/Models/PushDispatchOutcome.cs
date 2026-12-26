namespace Services.Push.Models;

public enum PushDispatchOutcome
{
	/// <summary>Every recipient is decided.</summary>
	Completed,

	/// <summary>Some recipient's presence could not be read; the task waits and re-checks them.</summary>
	Deferred,

	/// <summary>A provider failed for some recipient; the task is retried with backoff, or Failed at the limit.</summary>
	Retry,

	/// <summary>The lease was lost to another dispatcher; nothing was written.</summary>
	LeaseLost,
}
