using Microsoft.Extensions.Options;
using Services.Keys;

namespace RecoveryTests;

internal sealed class TestMasterSecretDirectory : IDisposable
{
	public string Path { get; }

	public TestMasterSecretDirectory()
	{
		Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"chatapp-recoverytests-{Guid.NewGuid():N}");
		Directory.CreateDirectory(Path);
	}

	public byte[] WriteVersion(string version, byte[]? bytes = null)
	{
		byte[] keyBytes = bytes ?? RandomBytes();
		File.WriteAllBytes(System.IO.Path.Combine(Path, $"{version}.key"), keyBytes);
		return keyBytes;
	}

	public IOptions<MasterSecretOptions> OptionsFor(string currentVersion) =>
		Options.Create(new MasterSecretOptions { DirectoryPath = Path, CurrentVersion = currentVersion });

	private static byte[] RandomBytes()
	{
		byte[] bytes = new byte[32];
		System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
		return bytes;
	}

	public void Dispose()
	{
		if (Directory.Exists(Path))
		{
			Directory.Delete(Path, recursive: true);
		}
	}
}
