using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Database.Context;
using Database.Entities;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Services.Utilities;
using Xunit;

namespace MembershipTests;

/// <summary>
/// JSON can carry two kinds of text that no PostgreSQL column holds: U+0000 and a lone surrogate. A request
/// with either of them anywhere is a malformed one, never a server error.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class UnstorableTextTests(DatabaseFixture fixture)
{
	private const string RegisteredPhone = "+15550001";
	private const string Kdf = """{"algorithm":"argon2id","salt":"AAAAAAAAAAAAAAAAAAAAAA","memoryKiB":65536,"iterations":3,"parallelism":1}""";
	private const string Content = """{"nonce":"AAAAAAAAAAAAAAAA","ciphertext":"AAAA","tag":"AAAAAAAAAAAAAAAAAAAAAA"}""";
	private const string Proof = """{"challengeId":"challenge-1","signature":"AAAA"}""";
	private const string DeviceKey = """{"deviceRegistrationId":"device-1","publicKey":{"keyId":"key-1","spki":"AAAA"},"localInstanceId":"instance-1"}""";
	private const string Device = """{"accountContextId":"account-1","deviceRegistrationId":"device-1","localInstanceId":"instance-1"}""";
	private const string Scope = """{"chatId":"1","membershipId":"membership-1","rightsVersion":"1"}""";
	private const string Operation = $$"""{"device":{{Device}},"clientOperationId":"operation-1"}""";
	private const string Page = $$"""
		{"protocolVersion":1,"syncSessionId":"session-1","boundary":{"scope":{{Scope}},"through":{"streamKind":"Chat","chatId":"1",
		"membershipId":"membership-1","sequence":"1"},"snapshotId":"snapshot-1"},"cursor":"cursor-1","limit":10,"appliedThroughSequence":"0"}
		""";

	static UnstorableTextTests()
	{
		// Development sends no SMS.
		IConfiguration configuration = new ConfigurationBuilder()
			.AddInMemoryCollection(new Dictionary<string, string?> { ["ASPNETCORE_ENVIRONMENT"] = "Development" })
			.Build();
		ServiceLocator.Configure(new ServiceCollection().AddSingleton(configuration).BuildServiceProvider());
	}

	public static TheoryData<string, string> HttpRequests() => new()
	{
		{ "authorization/register", """{"phone":"+15550002","name":"Test","deviceId":"device-1"}""" },
		{ "authorization/request-sms-code", $$"""{"phone":"{{RegisteredPhone}}","deviceId":"device-1"}""" },
		{ "authorization/verify-sms-code", $$"""{"phone":"{{RegisteredPhone}}","deviceId":"device-1","smsVerificationCode":"000000"}""" },
		{ "authorization/login", $$"""{"phone":"{{RegisteredPhone}}","deviceId":"device-1","secretLoginCode":"6f9619ff-8b86-d011-b42d-00c04fc964ff"}""" },
		{ "notification", """{"token":"token-1","os":"ios"}""" },
		{ "chat/create-chat", """{"userIds":[1,2],"chatName":"Name"}""" },
		{ "device-session/challenge", DeviceKey },
		{ "device-session/register", $$"""
			{"localInstanceId":"instance-1","proof":{{Proof}},"approval":{"challengeId":"challenge-1","approvingSession":
			{"device":{{Device}},"sessionId":"session-1","trustVersion":"1"},"signature":"AAAA"} }
			""" },
		{ "device-session/session-binding-challenge", """{"sessionId":"session-1","refreshOperationId":"operation-1"}""" },
		{ "device-session/refresh", $$"""{"sessionId":"session-1","refreshOperationId":"operation-1","refreshToken":"token-1","proof":{{Proof}}}""" },
		{ "device-session/revoke", """{"targetDeviceRegistrationId":"device-1"}""" },
		{ "recovery/envelope", $$"""{"protocolVersion":1,"version":"1","kdf":{{Kdf}},"content":{{Content}},"verificationKeySpki":"AAAA"}""" },
		{ "recovery/envelope/confirm", """{"version":"1"}""" },
		{ "recovery/author-keys", $$"""
			{"protocolVersion":1,"entries":[{"recoveryVersion":"1","authorKeyId":"key-1","chatId":"1","authorKeyVersion":"1",
			"ephemeralPublicKeySpki":"AAAA","content":{{Content}} }]}
			""" },
		{ "recovery/bootstrap-challenge", DeviceKey },
		{ "recovery/bootstrap-register", $$"""{"localInstanceId":"instance-1","proof":{{Proof}},"recoveryVersion":"1","recoveryProof":{{Proof}}}""" },
		{ "recovery/approvals", $$"""{"challengeId":"challenge-1","signature":"AAAA","handoff":{"ephemeralPublicKeySpki":"AAAA","content":{{Content}} } }""" },
		{ "recovery/handoff/ack", """{"challengeId":"challenge-1"}""" },
		{ "recovery/new-context", """{"operationId":"operation-1"}""" },
		{ "sync/v1/catalog", Page },
		{ "sync/v1/history", Page },
		{ "sync/v1/delta", Page },
		{ "sync/v1/profiles", """{"protocolVersion":1,"accountContextIds":["account-1"]}""" },
		{ "sync/v1/recipients", $$"""{"protocolVersion":1,"scope":{{Scope}},"messageId":"message-1"}""" },
	};

	[Theory]
	[MemberData(nameof(HttpRequests))]
	public async Task AnHttpRequestWithSuchAText_IsRefusedAsMalformed(string path, string body)
	{
		await using WebApplication app = await StartAsync();
		using HttpClient client = new() { BaseAddress = new Uri(app.Urls.Single()) };

		List<string> answers = [];
		foreach ((string field, string request) in WithSuchATextInEachField(body))
		{
			using StringContent content = new(request, Encoding.UTF8, "application/json");
			using HttpResponseMessage response = await client.PostAsync(path, content);
			answers.Add($"{field}: {(int)response.StatusCode}");
		}

		Assert.All(answers, answer => Assert.EndsWith($": {(int)HttpStatusCode.BadRequest}", answer));
	}

	public static TheoryData<string, string> HubRequests() => new()
	{
		{ "sync-register-author-key", """
			{"protocolVersion":1,"reference":{"accountContextId":"account-1","chatId":"1","authorKeyId":"key-1","authorKeyVersion":"1"},"spki":"AAAA"}
			""" },
		{ "sync-send-message", $$"""{"protocolVersion":1,"scope":{{Scope}},"signedPackage":"AAAA","messageKey":"AAAA"}""" },
		{ "sync-query-operation", $$"""{"protocolVersion":1,"operation":{{Operation}}}""" },
		{ "sync-cancel-operation", $$"""{"protocolVersion":1,"operation":{{Operation}}}""" },
		{ "sync-clock-probe", $$"""{"protocolVersion":1,"device":{{Device}},"clientSentAtUtc":"2026-01-01T00:00:00.000Z"}""" },
		{ "sync-receipt", $$"""{"protocolVersion":1,"operation":{{Operation}},"scope":{{Scope}},"messageId":"message-1","kind":"Received"}""" },
		{ "sync-handshake", $$"""{"protocolVersion":1,"session":{"device":{{Device}},"sessionId":"session-1","trustVersion":"1"} }""" },
		{ "sync-boundary-page", """{"protocolVersion":1,"syncSessionId":"session-1","cursor":"cursor-1","limit":10}""" },
		{ "sync-exchange-positions", """
			{"protocolVersion":1,"syncSessionId":"session-1","connectionId":"connection-1","rightsVersion":"1","exchangeId":"exchange-1",
			"kind":"Resume","batchIndex":0,"positions":[{"streamKind":"Chat","chatId":"1","membershipId":"membership-1","sequence":"1"}],"final":true}
			""" },
	};

	[Theory]
	[MemberData(nameof(HubRequests))]
	public async Task AHubRequestWithSuchAText_IsAnswered(string method, string body)
	{
		await using WebApplication app = await StartAsync();

		List<string> errors = [];
		foreach ((string field, string request) in WithSuchATextInEachField(body))
		{
			if (await TestReplica.InvokeAsync(app, method, request) is string error)
			{
				errors.Add($"{field}: {error}");
			}
		}

		Assert.Empty(errors);
	}

	[Fact]
	public async Task AReadinessQuestionWithSuchAText_IsAnswered()
	{
		await using WebApplication app = await StartAsync();

		Assert.Null(await TestReplica.InvokeAsync(app, "sync-readiness", "session-1\0"));
	}

	private async Task<WebApplication> StartAsync()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember caller = await context.CreateMemberAsync(db);
		if (!await db.Users.AnyAsync(user => user.Phone == RegisteredPhone))
		{
			db.Users.Add(new UserEntity("Test", RegisteredPhone));
			await db.SaveChangesAsync();
		}

		return await TestReplica.StartAsync(fixture, context.Clock, caller.Principal);
	}

	private static IEnumerable<(string Field, string Request)> WithSuchATextInEachField(string body)
	{
		const string Mark = "unstorable";
		int count = Texts(JsonNode.Parse(body)).Count();
		Assert.True(count > 0, "The request must contain at least one text field.");
		for (int index = 0; index < count; index++)
		{
			JsonNode request = JsonNode.Parse(body)!;
			JsonValue text = Texts(request).ElementAt(index);
			string field = text.GetPath();
			text.ReplaceWith(text.GetValue<string>() + Mark);
			foreach (string character in new[] { @"\u0000", @"\ud800" })
			{
				yield return ($"{field} {character}", request.ToJsonString().Replace(Mark, character));
			}
		}
	}

	private static IEnumerable<JsonValue> Texts(JsonNode? node) => node switch
	{
		JsonObject item => item.SelectMany(property => Texts(property.Value)),
		JsonArray items => items.SelectMany(Texts),
		JsonValue value when value.TryGetValue(out string? _) => [value],
		_ => [],
	};
}
