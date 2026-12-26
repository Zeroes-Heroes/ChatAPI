using System.Text.Json.Serialization;

namespace Services.Sync.Contracts;

public enum OperationKind { SendText }
public enum ReceiptKind { CiphertextStored, Received, Seen }
public enum ReceiptDisposition { Applied, AlreadyApplied, NotApplicable }
public enum SeenReason { Observed, HistoryShared, OwnSend }
public enum StreamKind { Catalog, Chat }
public enum SyncMode { Full, Delta }
public enum MembershipState { Active, Frozen }
public enum ChatKind { Direct, Group }
public enum ChangeKind { Chat, Message, RecipientState, DeviceState, Unread, Membership, MembershipEvent }
public enum SyncErrorCode { CursorInvalid, RightsChanged, SessionExpired, DeviceRevoked, Unavailable, UnsupportedVersion, InvalidRequest }
// These three travel through MVC controllers, whose default serializer would write numbers; a converter in
// SyncProtocol.CreateJsonOptions() still takes precedence over these attributes.
[JsonConverter(typeof(JsonStringEnumConverter<ChallengePurpose>))]
public enum ChallengePurpose { Enrollment, Recovery, SessionBinding, DeviceApproval }
[JsonConverter(typeof(JsonStringEnumConverter<RefreshOutcome>))]
public enum RefreshOutcome { Rotated, Retryable, ReauthenticationRequired, DeviceRevoked, ReplayDetected }
public enum SessionControlReason { Expired, Revoked, Draining, DependencyUnavailable }
public enum OperationErrorCode { Unavailable, RateLimited, SessionExpired, DeviceRevoked, MembershipChanged, Forbidden, InvalidPackage, OperationConflict, UnsupportedVersion, PayloadTooLarge }

/// <summary>Stage 06: result of recording an approval grant for one exact pending registration. Only success shapes - every refusal (unknown/expired request, untrusted approver) is an HTTP failure, never a value here.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DeviceApprovalOutcome>))]
public enum DeviceApprovalOutcome { Recorded, AlreadyApproved }

public enum PositionExchangeKind { Resume, Acknowledge, Check }
public enum MembershipEventKind { Added, Left, Removed }
