namespace Services.Membership.Models;

public static class MessageRecipients
{
	/// <summary>An account context that holds a recipient-state row for the message.</summary>
	public sealed record Reporter(string AccountContextId, int LegacyUserId, bool Superseded);

	public static IReadOnlyList<string> Of(
		long messageSequence,
		string senderAccountContextId,
		int? senderLegacyUserId,
		IReadOnlyList<ChatParticipantAccess> current,
		IReadOnlyList<ChatParticipantAccess> superseded,
		IEnumerable<Reporter> reporters)
	{
		Reporter[] reported = [.. reporters.Where(r => r.LegacyUserId != senderLegacyUserId)];

		Dictionary<string, int> counted = new(StringComparer.Ordinal);
		foreach (ChatParticipantAccess participant in current.Where(p => p.AccountContextId is not null
			&& p.LegacyUserId != senderLegacyUserId
			&& p.Access.PermitsSequence(messageSequence)))
		{
			counted[participant.AccountContextId!] = participant.LegacyUserId;
		}

		foreach (Reporter reporter in reported.Where(r => !r.Superseded))
		{
			counted[reporter.AccountContextId] = reporter.LegacyUserId;
		}

		HashSet<int> people = [.. counted.Values];
		HashSet<string> recipients = new(counted.Keys, StringComparer.Ordinal);
		recipients.UnionWith(superseded
			.Where(p => p.AccountContextId is not null
				&& p.LegacyUserId != senderLegacyUserId
				&& !people.Contains(p.LegacyUserId)
				&& p.Access.PermitsSequence(messageSequence))
			.Select(p => p.AccountContextId!));
		recipients.UnionWith(reported
			.Where(r => r.Superseded && !people.Contains(r.LegacyUserId))
			.Select(r => r.AccountContextId));
		recipients.Remove(senderAccountContextId);

		return [.. recipients.Order(StringComparer.Ordinal)];
	}
}
