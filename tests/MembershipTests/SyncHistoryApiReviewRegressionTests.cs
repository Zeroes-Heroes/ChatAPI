using Database.Context;
using Microsoft.EntityFrameworkCore;
using Services.Sync.Contracts;
using Services.Sync.Models;
using Xunit;

namespace MembershipTests;

/// <summary>
/// Below the pruned watermark, a Delta session reads the full catalogue from its fixed boundaries
/// while the delta surface refuses the read. At the watermark the catalogue continues from the journal.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class SyncHistoryApiReviewRegressionTests(DatabaseFixture fixture)
{
	private static SessionContext SessionOf(TestMember member) =>
		new(new DeviceContext(member.Account.Id, member.Device.Id, member.Instance.Id),
			member.Session.Id,
			member.Device.TrustVersion.ToString());

	[Fact]
	public async Task DeltaModeCatalogPage_BelowThePrunedWatermark_ReturnsTheFullCatalogWhileDeltaIsRefused()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);

		// Completing the initial restoration makes the next handshake a Delta one.
		string instanceId = group.Second.Instance.Id;
		await using (AppDbContext marker = context.CreateContext())
		{
			await marker.SyncLocalInstances
				.Where(i => i.Id == instanceId)
				.ExecuteUpdateAsync(set => set.SetProperty(
					i => i.InitialRestoreCompletedAtUtc, context.Clock.GetUtcNow().UtcDateTime));
		}

		db.ChangeTracker.Clear();

		SyncResult<SyncHandshakeResponse> handshake = await context.SyncSessions(db).HandshakeAsync(
			group.Second.Principal, "conn-catalog-prune",
			new SyncHandshakeRequest(SyncProtocol.Version, SessionOf(group.Second)));

		Assert.Null(handshake.Failure);
		Assert.Equal(SyncMode.Delta, handshake.Value!.Mode);

		// With no uploaded catalogue position, the device starts at zero.
		string accountId = group.Second.Account.Id;
		long catalogBound = long.Parse(handshake.Value.CatalogBoundary.Through.Sequence);
		Assert.True(catalogBound > 0);
		await using (AppDbContext maintenance = context.CreateContext())
		{
			await maintenance.SyncAccountCatalogCounters
				.Where(c => c.AccountId == accountId)
				.ExecuteUpdateAsync(set => set.SetProperty(c => c.PrunedThroughCatalogSequence, catalogBound));
		}

		SyncPageRequest request = new(
			SyncProtocol.Version, handshake.Value.SyncSessionId, handshake.Value.CatalogBoundary, null, 50);

		SyncResult<SyncPage> delta = await context.SyncPages(db).ReadDeltaAsync(group.Second.Principal, request);
		Assert.Equal(SyncErrorCode.CursorInvalid, delta.Failure!.Code);

		SyncResult<SyncPage> catalog = await context.SyncPages(db).ReadCatalogAsync(group.Second.Principal, request);
		Assert.Null(catalog.Failure);
		Assert.True(catalog.Value!.Complete);
		Assert.Null(catalog.Value.NextCursor);
		SyncChange chat = Assert.Single(catalog.Value.Changes);
		Assert.Equal(ChangeKind.Chat, chat.Kind);
		Assert.Equal(group.Chat.Id.ToString(), chat.Chat!.ChatId);
		Assert.Equal(handshake.Value.CatalogBoundary.Through, catalog.Value.AppliedThrough);
	}

	[Fact]
	public async Task DeltaModeCatalogPage_BelowThePrunedWatermark_AppliesTheBoundOnlyAfterEveryChat()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		var (member, handshake, chatIds) = await DeltaCatalogAsync(context, db, uploaded: 1, prunedThrough: 2);

		List<string> seen = [];
		string? cursor = null;
		StreamPosition bound = handshake.CatalogBoundary.Through;
		for (int i = 0; i < chatIds.Count; i++)
		{
			SyncResult<SyncPage> page = await context.SyncPages(db).ReadCatalogAsync(
				member.Principal, new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, handshake.CatalogBoundary, cursor, 1));

			Assert.Null(page.Failure);
			SyncChange chat = Assert.Single(page.Value!.Changes);
			Assert.Equal(ChangeKind.Chat, chat.Kind);
			seen.Add(chat.Chat!.ChatId);
			bool terminal = i == chatIds.Count - 1;
			Assert.Equal(terminal, page.Value.Complete);
			Assert.Equal(terminal ? bound : bound with { Sequence = "0" }, page.Value.AppliedThrough);
			cursor = page.Value.NextCursor;
			Assert.Equal(terminal, cursor is null);
		}

		Assert.Equal(chatIds.Order(), seen.Order());
	}

	[Fact]
	public async Task DeltaModeCatalogPage_AtThePrunedWatermark_ReturnsOnlyLaterJournalEntries()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		var (member, handshake, chatIds) = await DeltaCatalogAsync(context, db, uploaded: 2, prunedThrough: 2);

		SyncResult<SyncPage> page = await context.SyncPages(db).ReadCatalogAsync(
			member.Principal, new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, handshake.CatalogBoundary, null, 50));

		Assert.Null(page.Failure);
		Assert.True(page.Value!.Complete);
		Assert.Null(page.Value.NextCursor);
		SyncChange chat = Assert.Single(page.Value.Changes);
		Assert.Equal(ChangeKind.Chat, chat.Kind);
		Assert.Equal(chatIds[^1], chat.Chat!.ChatId);
		Assert.Equal(handshake.CatalogBoundary.Through, page.Value.AppliedThrough);
	}

	private static async Task<(TestMember Member, SyncHandshakeResponse Handshake, List<string> ChatIds)> DeltaCatalogAsync(
		MembershipTestContext context, AppDbContext db, long uploaded, long prunedThrough)
	{
		TestMember member = await context.CreateMemberAsync(db);
		TestMember partner = await context.CreateMemberAsync(db);
		member.Instance.InitialRestoreCompletedAtUtc = context.Clock.GetUtcNow().UtcDateTime;
		await db.SaveChangesAsync();

		List<string> chatIds = [];
		for (int i = 0; i < 3; i++)
		{
			var chat = await MembershipTestContext.CreateLegacyChatAsync(db, $"Chat {i}", member.LegacyUserId, partner.LegacyUserId);
			await using var tx = await db.Database.BeginTransactionAsync();
			await context.Membership(db).ProjectCreatedChatAsync(chat.Id, chat.Name, [member.LegacyUserId, partner.LegacyUserId]);
			await tx.CommitAsync();
			chatIds.Add(chat.Id.ToString());
		}

		await db.SyncAccountCatalogCounters
			.Where(c => c.AccountId == member.Account.Id)
			.ExecuteUpdateAsync(set => set.SetProperty(c => c.PrunedThroughCatalogSequence, prunedThrough));
		db.ChangeTracker.Clear();

		SyncHandshakeResponse handshake = await SyncHistoryApiTests.HandshakeAsync(context, db, member, "conn-catalog-resume");
		Assert.Equal(SyncMode.Delta, handshake.Mode);
		SyncResult<SyncPositionBatchResult> resume = await context.SyncSessions(db).ExchangePositionsAsync(
			member.Principal, handshake.ConnectionId,
			new SyncPositionBatch(
				SyncProtocol.Version, handshake.SyncSessionId, handshake.ConnectionId, handshake.RightsVersion,
				"exchange-resume", PositionExchangeKind.Resume, 0,
				[new StreamPosition(StreamKind.Catalog, null, null, uploaded.ToString())], true));
		Assert.Null(resume.Failure);

		return (member, handshake, chatIds);
	}
}
