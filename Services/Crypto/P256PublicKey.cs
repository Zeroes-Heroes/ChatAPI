using System.Security.Cryptography;

namespace Services.Crypto;

public static class P256PublicKey
{
	public static bool IsValid(byte[] spki)
	{
		const string NistP256Oid = "1.2.840.10045.3.1.7";

		try
		{
			using ECDsa ecdsa = ECDsa.Create();
			ecdsa.ImportSubjectPublicKeyInfo(spki, out int read);
			return read == spki.Length
				&& ecdsa.KeySize == 256
				&& string.Equals(ecdsa.ExportParameters(false).Curve.Oid.Value, NistP256Oid, StringComparison.Ordinal);
		}
		catch (Exception ex) when (ex is CryptographicException or ArgumentException)
		{
			return false;
		}
	}
}
