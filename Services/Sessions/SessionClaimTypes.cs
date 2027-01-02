namespace Services.Sessions;

public static class SessionClaimTypes
{
	private const string Prefix = "http://schemas.turbo.com/claims/session/";

	public const string VerificationId = Prefix + "verificationId";
	public const string TokenPurpose = Prefix + "purpose";
	public const string AccountContextId = Prefix + "accountContextId";
	public const string SessionId = Prefix + "sessionId";
	public const string DeviceRegistrationId = Prefix + "deviceRegistrationId";
	public const string LocalInstanceId = Prefix + "localInstanceId";
	public const string TrustVersion = Prefix + "trustVersion";

	public const string BootstrapPurpose = "bootstrap";
	public const string AppPurpose = "app";
}
