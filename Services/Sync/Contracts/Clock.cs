namespace Services.Sync.Contracts;

/// <summary>One bounded probe on the authenticated physical hub connection.</summary>
public sealed record ClockProbeRequest(int ProtocolVersion, DeviceContext Device, string ClientSentAtUtc);

/// <summary>The client adds its receive timestamp to form a ClockSample. Server fields are persisted
/// before this answer, and cannot be replaced by their later client echoes.</summary>
public sealed record ClockProbeResult(DeviceContext Device, string SampleId, string ClientSentAtUtc,
    string ServerReceivedAtUtc, string ServerSentAtUtc);
