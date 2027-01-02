using Database.Context;
using Database.Entities;
using Database.Enums.Sync;
using Microsoft.EntityFrameworkCore;
using Services.Sessions;
using Services.Sync.Contracts;
using Services.Sync.Models;
using Xunit;
using static MembershipTests.SyncHistoryApiTests;

namespace MembershipTests;

/// <summary>
/// The membership events of a stint when some start positions were never recorded: by a replica of the
/// previous version, or because the addition had left the change journal.
/// </summary>
[Collection(LifeDatabaseCollection.Name)]
public class MembershipLifeTests(LifeDatabaseFixture fixture)
{
	public enum Starts
	{
		Recorded,

		/// <summary>A replica of the previous version made some of the additions; the journal still has them.</summary>
		MissingInTheRows,

		/// <summary>The same after retention has cleaned the journal.</summary>
		MissingUntilRetention,

		/// <summary>The journal of the first half of the chat's life was cleaned before positions were recorded.</summary>
		LostWithTheJournal,
	}

	private sealed record Stint(string Id, int Member, int From)
	{
		public int? To { get; set; }
		public MembershipEventKind End { get; set; }
	}

	private sealed record Expected(string Token, int Step, bool Visible, bool VisibleByTime);

	[Theory]
	[InlineData(Starts.Recorded, 0)]
	[InlineData(Starts.Recorded, 90)]
	[InlineData(Starts.MissingInTheRows, 0)]
	[InlineData(Starts.MissingInTheRows, 90)]
	[InlineData(Starts.MissingUntilRetention, 0)]
	[InlineData(Starts.MissingUntilRetention, 90)]
	[InlineData(Starts.LostWithTheJournal, 0)]
	[InlineData(Starts.LostWithTheJournal, 90)]
	public async Task EveryStint_SeesTheEventsOfItsOwnPeriod(Starts starts, int clockSkewSeconds)
	{
		List<string> wrong = [];
		for (int seed = 0; seed < 12; seed++)
		{
			wrong.AddRange(await LiveAsync(1000 + seed, starts, clockSkewSeconds));
		}

		Assert.True(wrong.Count == 0, $"{wrong.Count} wrong: {string.Join(" | ", wrong.Take(5))}");
	}

	[Fact]
	public async Task AnAdditionLostWithTheJournal_StaysHiddenFromAMemberWhoLeftBefore()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Assert.True((await context.Membership(db).LeaveAsync(group.Third.Principal, group.Chat.Id)).IsSuccess);
		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Assert.True((await context.Membership(db).AddMembersAsync(
			group.Founder.Principal, group.Chat.Id, [group.Outsider.LegacyUserId])).IsSuccess);
		await CleanJournalAsync(context, group.Chat.Id.ToString());
		await ForgetStartsAsync(db, await StintsOfAsync(db, group.Chat.Id.ToString()));

		Assert.DoesNotContain(
			(group.Outsider.Account.Id, MembershipEventKind.Added),
			await MembershipPeriodTests.EventsAsync(context, group.Third, group.Chat.Id, SyncMembershipState.Frozen, delta: false));
	}

	[Theory]
	[InlineData(-60)]
	[InlineData(60)]
	public async Task AMemberWhoseAdditionIsLost_KeepsTheLaterEventsUpToItsFreeze(int freezingClockOffsetSeconds)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		string chatId = group.Chat.Id.ToString();
		await CleanJournalAsync(context, chatId);
		await ForgetStartsAsync(db, await StintsOfAsync(db, chatId));

		Assert.True((await context.Membership(db).AddMembersAsync(
			group.Founder.Principal, group.Chat.Id, [group.Outsider.LegacyUserId])).IsSuccess);
		MembershipTestContext freezing = new(fixture, context.Clock.GetUtcNow().AddSeconds(freezingClockOffsetSeconds));
		Assert.True((await freezing.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Third.LegacyUserId)).IsSuccess);
		Assert.True((await context.Membership(db).LeaveAsync(group.Second.Principal, group.Chat.Id)).IsSuccess);

		(string Subject, MembershipEventKind Kind)[] seen =
			await MembershipPeriodTests.EventsAsync(context, group.Third, group.Chat.Id, SyncMembershipState.Frozen, delta: false);

		Assert.Equal(5, seen.Length);
		Assert.Contains((group.Outsider.Account.Id, MembershipEventKind.Added), seen);
		Assert.Contains((group.Third.Account.Id, MembershipEventKind.Removed), seen);
		Assert.DoesNotContain((group.Second.Account.Id, MembershipEventKind.Left), seen);
	}

	/// <summary>
	/// One random life of a group whose changes are stamped by replicas with different clocks, read by every
	/// stint and compared with the order of the changes. Where the order itself is lost and the clocks differ,
	/// a stint may only be wrong where the times alone are wrong too.
	/// </summary>
	private async Task<List<string>> LiveAsync(int seed, Starts starts, int clockSkewSeconds)
	{
		const int Steps = 10;
		Random random = new(seed);
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		List<TestMember> people = [];
		for (int i = 0; i < 6; i++)
		{
			people.Add(await context.CreateMemberAsync(db));
		}
		foreach (TestMember friend in people.Skip(1))
		{
			await MembershipTestContext.BefriendAsync(db, people[0].LegacyUserId, friend.LegacyUserId);
		}

		int[] founders = [.. people.Take(3).Select(p => p.LegacyUserId)];
		ChatEntity chat = await MembershipTestContext.CreateLegacyChatAsync(db, "Group", founders);
		string chatId = chat.Id.ToString();
		await using (var tx = await db.Database.BeginTransactionAsync())
		{
			await context.Membership(db).ProjectCreatedChatAsync(chat.Id, chat.Name, founders);
			await tx.CommitAsync();
		}

		List<Stint> stints = [];
		await LearnAsync(0);
		for (int step = 1; step <= Steps; step++)
		{
			if (starts == Starts.LostWithTheJournal && step == Steps / 2)
			{
				await CleanJournalAsync(context, chatId);
				await ForgetStartsAsync(db, stints.Select(s => s.Id));
			}

			context.Clock.Advance(TimeSpan.FromMilliseconds(random.Next(1000, 40_000)));
			MembershipTestContext replica = clockSkewSeconds == 0
				? context
				: new(fixture, context.Clock.GetUtcNow().AddMilliseconds(random.Next(-clockSkewSeconds * 1000, clockSkewSeconds * 1000)));
			await using AppDbContext write = context.CreateContext();
			int[] inside = [.. stints.Where(s => s.To is null && s.Member != 0).Select(s => s.Member).Order()];
			int[] outside = [.. Enumerable.Range(1, 5).Except(inside)];
			if (outside.Length > 0 && (inside.Length == 0 || random.Next(2) == 0))
			{
				random.Shuffle(outside);
				int[] added = outside[..random.Next(1, outside.Length + 1)];
				Assert.True((await replica.Membership(write).AddMembersAsync(
					people[0].Principal, chat.Id, [.. added.Select(i => people[i].LegacyUserId)])).IsSuccess);
				await LearnAsync(step);
				continue;
			}

			int gone = inside[random.Next(inside.Length)];
			Stint ending = stints.Single(s => s.To is null && s.Member == gone);
			ending.To = step;
			ending.End = random.Next(2) == 0 ? MembershipEventKind.Left : MembershipEventKind.Removed;
			Assert.True((ending.End == MembershipEventKind.Left
				? await replica.Membership(write).LeaveAsync(people[ending.Member].Principal, chat.Id)
				: await replica.Membership(write).RemoveMemberAsync(
					people[0].Principal, chat.Id, people[ending.Member].LegacyUserId)).IsSuccess);
		}

		if (starts is Starts.MissingInTheRows or Starts.MissingUntilRetention)
		{
			int[] byTheOldReplica = [.. stints.Select(s => s.From).Distinct().Where(_ => random.Next(2) == 0)];
			await ForgetStartsAsync(db, stints.Where(s => byTheOldReplica.Contains(s.From)).Select(s => s.Id));
		}
		if (starts == Starts.MissingUntilRetention)
		{
			await CleanJournalAsync(context, chatId);
		}

		Dictionary<string, (DateTime From, DateTime? To)> times = await db.SyncMemberships.AsNoTracking()
			.Where(m => m.ChatId == chatId)
			.ToDictionaryAsync(m => m.Id, m => (m.CreatedAtUtc, m.EndedAtUtc));
		bool journaled = starts is Starts.Recorded or Starts.MissingInTheRows;
		List<string> wrong = [];
		foreach (IGrouping<int, Stint> ofReader in stints.GroupBy(s => s.Member))
		{
			TestMember reader = people[ofReader.Key];
			await using AppDbContext read = context.CreateContext();
			SyncHandshakeResponse handshake = await HandshakeAsync(context, read, reader, $"conn-{Guid.NewGuid():N}");
			List<SyncBoundary> boundaries = await AllBoundariesAsync(context, read, reader, handshake);
			foreach (Stint own in ofReader)
			{
				SyncBoundary boundary = Assert.Single(boundaries, b => b.Scope!.MembershipId == own.Id);
				List<Expected> expected = ExpectedOf(own);
				foreach (bool delta in journaled ? new[] { false, true } : [false])
				{
					List<string> seen = await ReadAsync(read, reader, handshake, boundary, delta);
					foreach (Expected e in expected.Where(e => e.Visible != seen.Contains(e.Token)))
					{
						if (starts != Starts.LostWithTheJournal || clockSkewSeconds == 0 || e.VisibleByTime == e.Visible)
						{
							wrong.Add($"seed {seed} {(delta ? "delta" : "full")} member {own.Member} [{own.From}-{own.To}]: {e.Token} of step {e.Step} {(e.Visible ? "missing" : "shown")}");
						}
					}
					int[] steps = [.. seen.Select(token => expected.Single(e => e.Token == token).Step)];
					if (clockSkewSeconds == 0 && !steps.SequenceEqual(steps.Order()))
					{
						wrong.Add($"seed {seed} member {own.Member} [{own.From}-{own.To}]: order {string.Join(',', steps)}");
					}
				}
			}
		}
		return wrong;

		async Task LearnAsync(int step)
		{
			await using AppDbContext read = context.CreateContext();
			var rows = await read.SyncMemberships.AsNoTracking()
				.Where(m => m.ChatId == chatId).Select(m => new { m.Id, m.AccountId }).ToListAsync();
			stints.AddRange(rows.Where(r => stints.All(s => s.Id != r.Id))
				.Select(r => new Stint(r.Id, people.FindIndex(p => p.Account.Id == r.AccountId), step)).ToList());
		}

		List<Expected> ExpectedOf(Stint own)
		{
			(DateTime started, DateTime? ended) = times[own.Id];
			List<Expected> events = [];
			foreach (Stint stint in stints)
			{
				Add(stint, MembershipEventKind.Added, stint.From, times[stint.Id].From);
				if (stint.To is int end)
				{
					Add(stint, stint.End, end, times[stint.Id].To!.Value);
				}
			}
			return events;

			void Add(Stint stint, MembershipEventKind kind, int step, DateTime at) => events.Add(new Expected(
				TokenOf(people[stint.Member].Account.Id, kind, RfcTimestamp.Format(at)),
				step,
				stint.Id == own.Id || (step >= own.From && (own.To is null || step <= own.To)),
				stint.Id == own.Id || (at >= started && (ended is null || at <= ended))));
		}

		async Task<List<string>> ReadAsync(
			AppDbContext read, TestMember reader, SyncHandshakeResponse handshake, SyncBoundary boundary, bool delta)
		{
			List<string> seen = [];
			string? cursor = null;
			do
			{
				SyncPageRequest request = new(SyncProtocol.Version, handshake.SyncSessionId, boundary, cursor, 50);
				SyncResult<SyncPage> page = delta
					? await context.SyncPages(read).ReadDeltaAsync(reader.Principal, request)
					: await context.SyncPages(read).ReadHistoryAsync(reader.Principal, request);
				Assert.Null(page.Failure);
				seen.AddRange(page.Value!.Changes.Where(c => c.Kind == ChangeKind.MembershipEvent).Select(c =>
					TokenOf(c.MembershipEvent!.SubjectAccountContextId, c.MembershipEvent.Kind, c.MembershipEvent.OccurredAtUtc)));
				cursor = page.Value.NextCursor;
			}
			while (cursor is not null);
			return seen;
		}
	}

	private static string TokenOf(string account, MembershipEventKind kind, string at) => $"{account} {kind} {at}";

	private static Task<List<string>> StintsOfAsync(AppDbContext db, string chatId) =>
		db.SyncMemberships.Where(m => m.ChatId == chatId).Select(m => m.Id).ToListAsync();

	private static async Task ForgetStartsAsync(AppDbContext db, IEnumerable<string> stintIds)
	{
		string[] ids = [.. stintIds];
		await db.SyncMemberships.Where(m => ids.Contains(m.Id))
			.ExecuteUpdateAsync(set => set.SetProperty(m => m.StartedAtChangeSequence, (long?)null));
	}

	/// <summary>Moves the clock past the retention horizon and sweeps, a bounded portion at a time, until the chat's journal is empty.</summary>
	private static async Task CleanJournalAsync(MembershipTestContext context, string chatId)
	{
		context.Clock.Advance(TimeSpan.FromDays(40));
		await using AppDbContext db = context.CreateContext();
		for (int sweep = 0; sweep < 50 && await db.SyncChatChanges.AnyAsync(c => c.ChatId == chatId); sweep++)
		{
			await context.SyncRetention(db).PruneJournalsAsync();
		}
		Assert.False(await db.SyncChatChanges.AnyAsync(c => c.ChatId == chatId));
	}
}
