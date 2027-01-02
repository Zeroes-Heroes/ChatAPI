namespace Services.Authorship.Models;

public readonly record struct AuthoredMessage(int MessageId, int SenderLegacyUserId, DateTime CreatedAtUtc);
