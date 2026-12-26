namespace Database.Entities.Sync;

/// <summary>Server-authenticated evidence of one probe, retained independently of sync-session expiry.
/// The client supplies only its own receive timestamp later; the other three instants are immutable.
/// No age-based pruning: an old offline observation can still refer to this sample.
///
/// All three stored instants are canonical UTC milliseconds - the writer truncates before persisting -
/// because the wire carries exactly three fractional digits. Without that, a later echo of the SAME
/// instant could never compare equal to the row and every sample would read as tampered with.
///
/// <see cref="ConnectionId"/> is the PHYSICAL SignalR connection the probe was answered on, taken from
/// the hub context and never from a request field. It is what distinguishes a real reconnect from a
/// rights refresh on one unbroken transport.</summary>
public class SyncClockSampleEntity
{
    public SyncClockSampleEntity(string id, string accountId, string deviceRegistrationId,
        string localInstanceId, string connectionId, DateTime clientSentAtUtc,
        DateTime serverReceivedAtUtc, DateTime serverSentAtUtc)
    {
        Id = id;
        AccountId = accountId;
        DeviceRegistrationId = deviceRegistrationId;
        LocalInstanceId = localInstanceId;
        ConnectionId = connectionId;
        ClientSentAtUtc = clientSentAtUtc;
        ServerReceivedAtUtc = serverReceivedAtUtc;
        ServerSentAtUtc = serverSentAtUtc;
    }

    private SyncClockSampleEntity() { }

    public string Id { get; private set; } = null!;
    public string AccountId { get; private set; } = null!;
    public string DeviceRegistrationId { get; private set; } = null!;
    public string LocalInstanceId { get; private set; } = null!;
    public string ConnectionId { get; private set; } = null!;
    public DateTime ClientSentAtUtc { get; private set; }
    public DateTime ServerReceivedAtUtc { get; private set; }
    public DateTime ServerSentAtUtc { get; private set; }

    public virtual SyncDeviceRegistrationEntity DeviceRegistration { get; set; } = null!;
    public virtual SyncLocalInstanceEntity LocalInstance { get; set; } = null!;
}
