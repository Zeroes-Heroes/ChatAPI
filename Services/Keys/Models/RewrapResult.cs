namespace Services.Keys.Models;

/// <param name="MasterKeyVersion">The version the records were moved to.</param>
/// <param name="Failed">Records this call could not open; they are still under their old version.</param>
/// <param name="Remaining">Records still under another version after this call, failed ones included.</param>
public sealed record RewrapResult(string MasterKeyVersion, int Rewrapped, int Failed, long Remaining);
