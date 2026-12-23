namespace Services.Keys;

/// <summary>The form of a master key version id.</summary>
public static class MasterKeyVersion
{
	private const int MaxLength = 32;

	/// <summary>Restricted to a filename-safe id so a version string can never path-traverse out of the mounted directory.</summary>
	public static bool IsWellFormed(string version) =>
		version.Length is > 0 and <= MaxLength && version.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
