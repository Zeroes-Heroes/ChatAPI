using System.Text.Json;
using Services.Sync.Contracts;
using Xunit;

namespace SessionTests;

/// <summary>
/// The device/session and approval endpoints return contract DTOs through MVC's default serializer
/// (JsonSerializerDefaults.Web). docs/sync-contract-v1.md pins exact string enums, and the device signs the
/// challenge purpose as it arrives, so a number would make every proof fail.
/// </summary>
public class HttpContractEnumTests
{
	private static readonly JsonSerializerOptions Mvc = new(JsonSerializerDefaults.Web);

	private static JsonElement Serialize<T>(T value) => JsonDocument.Parse(JsonSerializer.Serialize(value, Mvc)).RootElement;

	[Theory]
	[InlineData(ChallengePurpose.Enrollment, "Enrollment")]
	[InlineData(ChallengePurpose.DeviceApproval, "DeviceApproval")]
	[InlineData(ChallengePurpose.SessionBinding, "SessionBinding")]
	public void DeviceChallenge_CarriesThePurposeName(ChallengePurpose purpose, string name)
	{
		DeviceChallenge challenge = new("challenge", purpose, "account", "device", new DevicePublicKey("key", "spki"), "nonce", "2026-01-01T00:00:00.000Z");

		Assert.Equal(name, Serialize(challenge).GetProperty("purpose").GetString());
	}

	[Fact]
	public void PendingApprovalRequest_CarriesThePurposeName()
	{
		PendingApprovalRequest request = new(
			"challenge", ChallengePurpose.DeviceApproval, "account", "device", new DevicePublicKey("key", "spki"), "instance", "nonce",
			"2026-01-01T00:00:00.000Z", "2026-01-01T00:05:00.000Z");

		Assert.Equal("DeviceApproval", Serialize(request).GetProperty("purpose").GetString());
	}

	[Fact]
	public void RefreshSessionResult_CarriesTheOutcomeName()
	{
		Assert.Equal("ReauthenticationRequired", Serialize(new RefreshSessionResult(RefreshOutcome.ReauthenticationRequired, null, null)).GetProperty("outcome").GetString());
	}

	[Fact]
	public void ApproveDeviceResult_CarriesTheOutcomeName()
	{
		Assert.Equal("AlreadyApproved", Serialize(new ApproveDeviceResult(DeviceApprovalOutcome.AlreadyApproved, "challenge", "device")).GetProperty("outcome").GetString());
	}

	[Theory]
	[InlineData("0")]
	[InlineData("\"deviceApproval\"")]
	public void SyncProtocolOptions_StayStrictForTheseEnums(string json)
	{
		Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ChallengePurpose>(json, SyncProtocol.CreateJsonOptions()));
	}
}
