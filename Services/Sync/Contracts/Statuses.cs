namespace Services.Sync.Contracts;

public sealed record ClockSample(
    string SampleId,
    string ServerReceivedAtUtc,
    string ServerSentAtUtc,
    string ClientSentAtUtc,
    string ClientReceivedAtUtc);

public sealed record SeenObservation(
    string ClientObservedAtUtc,
    bool WasOffline,
    ClockSample? BeforeDisconnect,
    ClockSample? AfterReconnect);

public sealed record ReceiptRequest(
    int ProtocolVersion,
    OperationIdentity Operation,
    MembershipScope Scope,
    string MessageId,
    ReceiptKind Kind,
    SeenObservation? Observation);

/// <param name="UnreadVersion">
/// Part 4d (plan/continuation-04d-visible-seen-unread.md): the version of the NAMED stint's unread
/// counter row (<c>SyncUnreadStates.Version</c>) as read inside the very transaction that accepted -
/// or confirmed as already applied - this receipt.
///
/// A device needs exactly one thing from it: a safe moment to STOP subtracting a reading of its own
/// that the authoritative count has not caught up with yet. Comparing it with the counter's own
/// <c>Version</c> is legitimate because both are values of the SAME row, and the row's version only
/// ever increases; "my stored count is at or past that version" therefore means "the value I hold was
/// produced at or after the write that already had this message marked Seen for this stint", which by
/// the server's own monotonicity cannot still be counting it. The client's proof is written out in
/// ChatAppClient docs/unread-reconciliation.md §5.2.
///
/// It decides nothing, orders nothing and changes no canonical Seen rule. It is NOT a watermark and
/// NOT a position in the change stream, and the row is never created just to answer it. Null whenever
/// there is nothing to state: a kind other than <see cref="ReceiptKind.Seen"/>, a frozen or
/// non-current stint (whose public marks and unread are untouched by any receipt), a terminal
/// <see cref="ReceiptDisposition.NotApplicable"/>, a stint that has no counter row at all, or an older
/// peer. A reader must treat "absent" as "this cannot be proved", never as zero.
/// </param>
public sealed record ReceiptResult(
    OperationIdentity Operation,
    string MessageId,
    ReceiptDisposition Disposition,
    string? StateVersion,
    string ServerReceivedAtUtc,
    string? UnreadVersion = null);

public sealed record MessageDeviceState(
    string MessageId,
    DeviceContext Device,
    string Version,
    string? CiphertextStoredAtUtc,
    string? ReceivedAtUtc,
    string? ObservedSeenAtUtc);

public sealed record RecipientSeen(
    SeenReason Reason,
    string SeenAtUtc);

/// <summary>
/// Part 4d (plan/continuation-04d-visible-seen-unread.md): what the PAGE'S OWN STINT's row says about
/// this message, as opposed to the person-wide fold in <see cref="MessageRecipientState.Seen"/>.
///
/// It exists because the fold structurally cannot answer the one question a device's local unread
/// effect turns on: has the stint whose counter this device holds stopped counting this message, and
/// from which committed position onwards? The fold is ONE fact per (message, person), and a rejoined
/// person legitimately holds several per-stint rows, so a mark carried by an archive's row says nothing
/// about the live stint's counter.
///
/// The record is present exactly when the server is SPEAKING about that row - a live (non-frozen)
/// scope, and this recipient being the caller's own account - which is what lets a reader tell
/// "this stint has no mark of its own" apart from "nobody said". Its absence is always the second.
/// </summary>
/// <param name="MembershipId">The stint this statement is about: the page's own <c>scope.MembershipId</c>.</param>
/// <param name="Seen">
/// Whether THAT row carries a Seen of its own. False is a positive statement - "this stint has not
/// stopped counting this message" - and is what makes the record worth sending at all; it is the only
/// way a reader can tell that apart from the person-wide fold being non-empty because of some OTHER
/// stint of theirs.
/// </param>
/// <param name="CommittedSequence">
/// The chat change position allocated by the transaction that wrote THAT row's Seen
/// (<c>SyncMessageRecipientStates.SeenScopeSequence</c>) - the stint's actual exclusion transition.
/// Null together with <paramref name="Seen"/> false means there is no mark to place; null WITH
/// <paramref name="Seen"/> true means the mark predates this provenance and its transition cannot be
/// stated, which a reader must treat as "cannot be proved" and never as either answer.
///
/// Deliberately NOT <c>SeenAcceptedSequence</c>: that is the person's CANONICAL first mark, and
/// <c>ApplyFirstSyncSeenAsync</c> copies it forward onto later stints' rows, so for a copied mark it
/// names a transaction that never touched this stint and always sits BELOW the real transition. A
/// reader using it would retire a local effect before the authoritative count had actually dropped.
///
/// The transition position is allocated under the chat lock by the transaction that writes the mark AND
/// recomputes that stint's counter, so a count that accounts for everything at or below it cannot still
/// be counting the message - and, symmetrically, a count whose marker is BELOW it still is.
/// </param>
public sealed record ScopeSeenProvenance(
    string MembershipId,
    bool Seen,
    string? CommittedSequence,
    // Independent per-stint row version. The public fold's Version cannot order this statement.
    string? Version = null,
    // True only when this stint's actual transition granted shared history without counting it.
    // Null on historical Seen rows whose original transition provenance was not stored.
    bool? NeverCounted = null);

/// <param name="ScopeSeen">
/// Part 4d: per-membership, per-message provenance beside the fold - see
/// <see cref="ScopeSeenProvenance"/>. Null means "this page states nothing about any one stint's row":
/// another person's state, an archive scope, or an older peer. A reader must treat null as "cannot be
/// proved", never as "not seen".
///
/// No new rule and no new ordering: canonical first-Seen behaviour, its instant, its reason, OwnSend,
/// HistoryShared and frozen archives are all exactly as they were.
/// </param>
public sealed record MessageRecipientState(
    string MessageId,
    string RecipientAccountContextId,
    string Version,
    string? ReceivedAtUtc,
    RecipientSeen? Seen,
    ScopeSeenProvenance? ScopeSeen = null,
    // Only on the author's own scope: this recipient's earlier, superseded account contexts in the chat,
    // which the author's device stops counting as separate people.
    IReadOnlyList<string>? SupersededAccountContextIds = null);

/// <param name="AccountedThroughSequence">
/// Part 4d (plan/continuation-04d-visible-seen-unread.md): the position in this chat's change-sequence
/// space that <paramref name="Count"/> ACCOUNTS FOR - exactly, in both directions. Every change-stream
/// commit at or below it is already in this count, and no commit above it is
/// (<c>SyncUnreadStateEntity.AccountedThroughChangeSequence</c>).
///
/// A device needs it for exactly one question: does this count still include a message the device has
/// read locally but whose Seen has not come back yet? Nothing else can answer it. The counter's own
/// <paramref name="Version"/> is a row version, not a stream position. The position a change is
/// DELIVERED at is only a LOWER bound (<c>SyncProjection.UnreadAsync</c> reads the live row, so the
/// value can legitimately be fresher). The chat's live committed maximum is only an UPPER bound. Either
/// bound alone leaves an interval in which neither "still counted" nor "already excluded" can be
/// decided - and guessing inside that interval is exactly how a read message reappears as unread, or a
/// count is lowered twice. An exact marker leaves no interval.
///
/// It is read inside the writing transaction, which already holds the chat's counter row, so it decides
/// no rights, orders nothing, and leaves every canonical Seen rule (first accepted mark, OwnSend,
/// HistoryShared, frozen archives) exactly as it is. Nullable, so a row written before this existed -
/// and a chat with no counter row at all - simply means "unknown", which a reader must answer by
/// publishing no overlay rather than by assuming anything.
/// </param>
public sealed record UnreadState(
    string ChatId,
    string AccountContextId,
    string MembershipId,
    string Version,
    string Count,
    string? OldestUnreadMessageId,
    string? LatestUnreadMessageId,
    string? LatestUnreadCreatedAtUtc,
    string? AccountedThroughSequence = null);

