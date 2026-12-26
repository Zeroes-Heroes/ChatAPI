namespace Services.Push.Models;

/// <summary>What one device receives. Never carries message content: <see cref="Body"/> is the generic text.</summary>
/// <param name="ChatId">The legacy chat id (also the v1 chat id) for chat pushes, null otherwise.</param>
/// <param name="AccountContextId">The recipient's account context; the client ignores a push for any other.</param>
/// <param name="CollapseId">Stable per task, so a retried send replaces the shown notification instead of adding one.</param>
public sealed record PushMessage(string Title, string Body, string Route, string? ChatId, string AccountContextId, string CollapseId);
