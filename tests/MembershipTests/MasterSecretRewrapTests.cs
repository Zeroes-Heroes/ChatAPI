using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Database.Context;
using Database.Entities.Sync;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Services.Keys;
using Services.Keys.Interface;
using Services.Keys.Models;
using Services.Keys.Service;
using Services.Recovery.Interface;
using Services.Recovery.Service;
using Services.Sessions.Service;
using Services.Sessions.Models;
using Xunit;
using static MembershipTests.SyncHistoryApiTests;

namespace MembershipTests;

/// <summary>
/// The operator's rotation of the master secret over real HTTP and PostgreSQL. "v1" is the secret the
/// other fixtures write with, "v2" the new current one.
/// </summary>
[Collection(RewrapDatabaseCollection.Name)]
public class MasterSecretRewrapTests(RewrapDatabaseFixture fixture)
{
	[Fact]
	public async Task Rewrap_MovesEveryProtectedRecord_AndTheOldSecretCanThenBeRetired()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted[] sent = await SendManyAsync(context, db, group, 3);
		byte[][] rawKeys = [.. await Task.WhenAll(sent.Select(RawKeyV1Async))];
		(byte[] envelope, byte[] escrow) = await SeedRecoveryAsync(db, group.Founder);
		SyncMessageEntity before = await db.SyncMessages.AsNoTracking().SingleAsync(m => m.Id == sent[0].Message.MessageId);
		await using WebApplication app = await StartAsync(context);

		using HttpResponseMessage response = await RewrapAsync(app, 1000);

		Assert.Equal(HttpStatusCode.OK, response.StatusCode);
		JsonElement answer = await response.Content.ReadFromJsonAsync<JsonElement>();
		Assert.Equal("v2", answer.GetProperty("masterKeyVersion").GetString());
		Assert.Equal(0, answer.GetProperty("failed").GetInt32());
		Assert.Equal(0, answer.GetProperty("remaining").GetInt64());

		// Only the new secret is mounted from here on.
		MessageKeyProvisioningService newKeys = new(new AesGcmMessageKeyProtector(new Secrets("v2")));
		for (int i = 0; i < sent.Length; i++)
		{
			SyncMessageKeyEntity row = await KeyRowAsync(db, sent[i]);
			Assert.Equal("v2", row.KeyVersion);
			Assert.Equal(rawKeys[i], newKeys.UnwrapForAuthorizedDelivery(row, new MessageKeyAccessContext(row.MessageId, row.ChatId)));
		}

		Secrets secrets = new("v2");
		AesGcmMessageKeyProtector newOnly = new(secrets);
		string accountId = group.Founder.Account.Id;
		SyncRecoveryEnvelopeEntity envelopeRow = await db.SyncRecoveryEnvelopes.AsNoTracking().SingleAsync(e => e.AccountId == accountId);
		Assert.Equal(envelope, newOnly.Unprotect(
			new ProtectedKeyMaterial(envelopeRow.MasterKeyVersion, envelopeRow.Nonce, envelopeRow.ProtectedEnvelope, envelopeRow.Tag), EnvelopeContext(accountId)));
		SyncAuthorKeyEscrowEntity escrowRow = await db.SyncAuthorKeyEscrows.AsNoTracking().SingleAsync(e => e.AccountId == accountId);
		Assert.Equal(escrow, newOnly.Unprotect(
			new ProtectedKeyMaterial(escrowRow.MasterKeyVersion, escrowRow.Nonce, escrowRow.ProtectedPayload, escrowRow.Tag), EscrowContext(accountId)));

		IRecoveryEnvelopeService recovery = new RecoveryEnvelopeService(newOnly, new SessionTrustChecker(db, context.Clock),
			MasterSecretCheckTests.CheckOf(secrets),
			Microsoft.Extensions.Logging.Abstractions.NullLogger<RecoveryEnvelopeService>.Instance);
		Assert.Single((await recovery.GetCurrentAsync(db, accountId)).Candidates);
		Assert.Single(await recovery.GetAuthorKeyEscrowsAsync(db, accountId));

		SyncMessageEntity after = await db.SyncMessages.AsNoTracking().SingleAsync(m => m.Id == sent[0].Message.MessageId);
		Assert.Equal(before.SignedPackage, after.SignedPackage);
		Assert.Equal(before.ChangeSequence, after.ChangeSequence);
	}

	[Fact]
	public async Task Rewrap_PreservesRefreshReplayAndItsOriginalExpiry()
	{
		MembershipTestContext context = new(fixture);
		await using var db = context.CreateContext();
		var member = await context.CreateMemberAsync(db);
		var now = context.Clock.GetUtcNow().UtcDateTime;
		var binding = new ReplayProtectionContext(member.Account.Id, member.Session.Id, "rotation");
		byte[] original = RandomNumberGenerator.GetBytes(64);
		var wrapped = new AesGcmReplayPayloadProtector(new Secrets("v1")).Protect(original, binding);
		db.SyncRefreshTokenRotations.Add(new SyncRefreshTokenRotationEntity(member.Session.Id, "rotation",
			RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32), now, now.AddMinutes(5), wrapped.Ciphertext)
		{
			ProtectedReplayNonce = wrapped.Nonce,
			ProtectedReplayTag = wrapped.Tag,
			ProtectedReplayMasterKeyVersion = wrapped.MasterKeyVersion,
		});
		await db.SaveChangesAsync();
		await using WebApplication app = await StartAsync(context);
		Assert.Equal(0, (await CountsAsync(app, 1000)).Remaining);
		var row = await db.SyncRefreshTokenRotations.AsNoTracking().SingleAsync(r => r.SessionId == member.Session.Id);
		Assert.Equal("v2", row.ProtectedReplayMasterKeyVersion);
		Assert.Equal(row.CreatedAtUtc.AddMinutes(5), row.ReplayExpiresAtUtc);
		Assert.Equal(original, new AesGcmReplayPayloadProtector(new Secrets("v2")).Unprotect(
			new ProtectedReplayPayload("v2", row.ProtectedReplayNonce!, row.ProtectedReplayPayload!, row.ProtectedReplayTag!), binding));
	}

	[Fact]
	public async Task Rewrap_DoesAtMostTheRequestedWork_AndIsSafeToRepeat()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		await using WebApplication app = await StartAsync(context);
		using (HttpResponseMessage clean = await RewrapAsync(app, 1000))
		{
			Assert.Equal(HttpStatusCode.OK, clean.StatusCode);
		}

		await SendManyAsync(context, db, group, 5);

		Assert.Equal((2, 0, 3), await CountsAsync(app, 2));
		Assert.Equal((3, 0, 0), await CountsAsync(app, 1000));
		Assert.Equal((0, 0, 0), await CountsAsync(app, 1000));
	}

	[Fact]
	public async Task Rewrap_FromTwoReplicasAtOnce_TakesEveryRecordOnce()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		await using WebApplication first = await StartAsync(context);
		await using WebApplication second = await StartAsync(context);
		using (HttpResponseMessage clean = await RewrapAsync(first, 1000))
		{
			Assert.Equal(HttpStatusCode.OK, clean.StatusCode);
		}

		// More than one portion is left for the last call.
		Accepted[] sent = await SendManyAsync(context, db, group, 120);
		byte[][] rawKeys = [.. await Task.WhenAll(sent.Select(RawKeyV1Async))];

		(int Rewrapped, int Failed, long Remaining)[] answers = await Task.WhenAll(
			Enumerable.Range(0, 8).Select(i => CountsAsync(i % 2 == 0 ? first : second, 2)));
		(int Rewrapped, int Failed, long Remaining) rest = await CountsAsync(first, 1000);

		Assert.Equal(120, answers.Sum(a => a.Rewrapped) + rest.Rewrapped);
		Assert.All(answers, a => Assert.Equal(0, a.Failed));
		Assert.Equal(0, rest.Remaining);
		MessageKeyProvisioningService newKeys = new(new AesGcmMessageKeyProtector(new Secrets("v2")));
		for (int i = 0; i < sent.Length; i++)
		{
			SyncMessageKeyEntity row = await KeyRowAsync(db, sent[i]);
			Assert.Equal(rawKeys[i], newKeys.UnwrapForAuthorizedDelivery(row, new MessageKeyAccessContext(row.MessageId, row.ChatId)));
		}
	}

	[Fact]
	public async Task Rewrap_LeavesADamagedRecordAsItIs_ReportsIt_AndMovesTheRest()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		await using WebApplication app = await StartAsync(context);
		using (HttpResponseMessage clean = await RewrapAsync(app, 1000))
		{
			Assert.Equal(HttpStatusCode.OK, clean.StatusCode);
		}

		Accepted[] sent = await SendManyAsync(context, db, group, 3);
		string damagedId = sent.Select(s => s.Message.MessageId).Order(StringComparer.Ordinal).First();
		byte[] goodTag = (await db.SyncMessageKeys.AsNoTracking().SingleAsync(k => k.MessageId == damagedId)).Tag;
		byte[] badTag = [.. goodTag.Select(b => (byte)(b ^ 1))];
		await db.SyncMessageKeys.Where(k => k.MessageId == damagedId).ExecuteUpdateAsync(s => s.SetProperty(k => k.Tag, badTag));

		// The damaged record comes first and must not use up the work of the call.
		Assert.Equal((2, 1, 1), await CountsAsync(app, 2));
		SyncMessageKeyEntity damaged = await db.SyncMessageKeys.AsNoTracking().SingleAsync(k => k.MessageId == damagedId);
		Assert.Equal("v1", damaged.KeyVersion);
		Assert.Equal(badTag, damaged.Tag);

		await db.SyncMessageKeys.Where(k => k.MessageId == damagedId).ExecuteUpdateAsync(s => s.SetProperty(k => k.Tag, goodTag));
		Assert.Equal((1, 0, 0), await CountsAsync(app, 1000));
	}

	[Fact]
	public async Task Rewrap_RefusesAForeignCaller_AnUnboundedRequest_AndAReplicaOnAnotherCurrentVersion()
	{
		MembershipTestContext context = new(fixture);
		await using WebApplication app = await StartAsync(context);

		using HttpResponseMessage noSecret = await RewrapAsync(app, 1, secret: null);
		Assert.Equal(HttpStatusCode.Unauthorized, noSecret.StatusCode);
		using HttpResponseMessage zero = await RewrapAsync(app, 0);
		Assert.Equal(HttpStatusCode.BadRequest, zero.StatusCode);
		using HttpResponseMessage tooMany = await RewrapAsync(app, 1001);
		Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
		using HttpResponseMessage otherVersion = await RewrapAsync(app, 1, version: "v1");
		Assert.Equal(HttpStatusCode.Conflict, otherVersion.StatusCode);
	}

	private Task<WebApplication> StartAsync(MembershipTestContext context) =>
		TestReplica.StartAsync(fixture, context.Clock, masterSecrets: new Secrets("v1", "v2"));

	private static async Task<HttpResponseMessage> RewrapAsync(
		WebApplication app, int count, string version = "v2", string? secret = TestReplica.OperationsSecret)
	{
		using HttpClient http = new() { BaseAddress = new Uri(app.Urls.Single()) };
		using HttpRequestMessage request = new(HttpMethod.Post, "/operations/keys/rewrap")
		{
			Content = JsonContent.Create(new { masterKeyVersion = version, count }),
		};
		if (secret is not null)
		{
			request.Headers.Add("X-Operations-Secret", secret);
		}

		return await http.SendAsync(request);
	}

	private static async Task<(int Rewrapped, int Failed, long Remaining)> CountsAsync(WebApplication app, int count)
	{
		using HttpResponseMessage response = await RewrapAsync(app, count);
		Assert.Equal(HttpStatusCode.OK, response.StatusCode);
		JsonElement answer = await response.Content.ReadFromJsonAsync<JsonElement>();
		return (answer.GetProperty("rewrapped").GetInt32(), answer.GetProperty("failed").GetInt32(), answer.GetProperty("remaining").GetInt64());
	}

	private static async Task<Accepted[]> SendManyAsync(
		MembershipTestContext context, AppDbContext db, SharedHistoryTests.Group group, int count)
	{
		Accepted[] sent = new Accepted[count];
		for (int i = 0; i < count; i++)
		{
			sent[i] = await SendAsync(context, db, group.Founder, group.Chat.Id, $"message {i}");
		}

		return sent;
	}

	private async Task<byte[]> RawKeyV1Async(Accepted sent)
	{
		await using AppDbContext db = fixture.CreateContext();
		SyncMessageKeyEntity row = await KeyRowAsync(db, sent);
		Assert.Equal("v1", row.KeyVersion);
		return new MessageKeyProvisioningService(new AesGcmMessageKeyProtector(new Secrets("v1")))
			.UnwrapForAuthorizedDelivery(row, new MessageKeyAccessContext(row.MessageId, row.ChatId));
	}

	private static Task<SyncMessageKeyEntity> KeyRowAsync(AppDbContext db, Accepted sent) =>
		db.SyncMessageKeys.AsNoTracking().SingleAsync(k => k.MessageId == sent.Message.MessageId);

	/// <summary>One recovery envelope and one escrowed author key of <paramref name="member"/>, protected under "v1".</summary>
	private static async Task<(byte[] Envelope, byte[] Escrow)> SeedRecoveryAsync(AppDbContext db, TestMember member)
	{
		AesGcmMessageKeyProtector old = new(new Secrets("v1"));
		string accountId = member.Account.Id;
		DateTime now = DateTime.UtcNow;
		byte[] spki = member.Device.PublicKeySpki;
		byte[] envelope = RandomNumberGenerator.GetBytes(200);
		byte[] escrow = RandomNumberGenerator.GetBytes(120);
		ProtectedKeyMaterial envelopeWrap = old.Protect(envelope, EnvelopeContext(accountId));
		ProtectedKeyMaterial escrowWrap = old.Protect(escrow, EscrowContext(accountId));
		db.SyncRecoveryEnvelopes.Add(new SyncRecoveryEnvelopeEntity(
			accountId, 1, "1", "argon2id", 19, RandomNumberGenerator.GetBytes(16), 65536, 3, 1,
			envelopeWrap.MasterKeyVersion, envelopeWrap.Nonce, envelopeWrap.Ciphertext, envelopeWrap.Tag, spki, member.Device.Id, now));
		db.SyncAuthorKeyEscrows.Add(new SyncAuthorKeyEscrowEntity(
			accountId, 1, "authkey-1", "chat-1", "1", "1", spki,
			escrowWrap.MasterKeyVersion, escrowWrap.Nonce, escrowWrap.Ciphertext, escrowWrap.Tag, member.Device.Id, now));
		await db.SaveChangesAsync();
		return (envelope, escrow);
	}

	private static KeyProtectionContext EnvelopeContext(string accountId) => new("1", "recovery-envelope", accountId, "1");

	private static KeyProtectionContext EscrowContext(string accountId) => new("1", "authorkey-escrow", accountId, "1:authkey-1");

	/// <summary>The mounted secret files, last one current. "v1" has the bytes the other fixtures protect with.</summary>
	private sealed class Secrets(params string[] mounted) : IMasterSecretProvider
	{
		public string CurrentVersion => mounted[^1];

		public byte[] GetKey(string version) => !mounted.Contains(version)
			? throw new MasterSecretUnavailableException($"No master secret for version '{version}'.")
			: version == "v1" ? new FixedMasterSecretProvider().GetKey("v1") : [.. Enumerable.Range(0, 32).Select(i => (byte)(i * 5 + 1))];
	}
}
