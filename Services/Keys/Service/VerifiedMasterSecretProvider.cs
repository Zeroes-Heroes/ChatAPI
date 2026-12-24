using Services.Keys.Interface;

namespace Services.Keys.Service;

/// <summary>
/// The mounted secrets, with the current one closed until <see cref="MasterSecretCheckHostedService"/> has
/// verified it: records written with a wrong one could be opened by no other replica.
/// </summary>
public sealed class VerifiedMasterSecretProvider(FileMasterSecretProvider files) : IMasterSecretProvider
{
	private volatile bool _verified;

	public string CurrentVersion => files.CurrentVersion;

	public void Accept() => _verified = true;

	public byte[] GetKey(string version) =>
		_verified || !string.Equals(version, files.CurrentVersion, StringComparison.Ordinal)
			? files.GetKey(version)
			: throw new MasterSecretUnavailableException($"Master secret version '{version}' is not verified yet.");

	public void Reload(string version) => files.Reload(version);
}
