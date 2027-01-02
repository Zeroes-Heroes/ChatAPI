namespace Database.Sequencing;

/// <summary>
/// The sequence/position numbering convention shared by every chat-scoped and account-scoped
/// stream in this model (SyncMessages.MessageSequence/ChangeSequence, SyncChatChanges.ChangeSequence,
/// SyncCatalogEntries.CatalogSequence) and by the wire contract's position-reached values
/// (StreamPosition/AppliedThrough, AcceptedMessage.OwnSendThroughSequence):
///
/// 0 is permanently reserved for "nothing in this stream has been applied/sent yet" (the
/// documented resume default for a newly authorized stream per docs/sync-contract-v1.md). The first real item ever
/// committed to a stream is always numbered 1, seeded by SyncChatSequenceCounterEntity/
/// SyncAccountCatalogCounterEntity and enforced by a "&gt; 0" CHECK constraint on every persisted
/// sequence column. This keeps "0 items applied" and "item #1 applied" distinguishable on the
/// wire, which an inclusive "position reached" cursor compared with "&gt; reportedPosition" depends
/// on to avoid skipping the first committed item.
/// </summary>
public static class SyncSequenceConventions
{
	/// <summary>The wire value meaning "nothing in this stream has been applied/sent yet".</summary>
	public const long EmptyStreamPosition = 0;

	/// <summary>The first real sequence value any counter in this model ever hands out.</summary>
	public const long FirstSequence = 1;

	/// <summary>The inclusive OwnSend boundary is the accepted message's own sequence, including on retry.</summary>
	public static long OwnSendThroughSequence(long messageSequence)
	{
		if (messageSequence < FirstSequence)
			throw new ArgumentOutOfRangeException(nameof(messageSequence), messageSequence, $"A message's own MessageSequence must be >= {FirstSequence}.");

		return messageSequence;
	}
}
