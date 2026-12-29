using System.Security.Cryptography;
using Database.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Services.Keys;
using Services.Keys.Interface;
using Services.Keys.Service;
using Services.Sync.Contracts;
using Services.Sync.Models;
using Xunit;
using static MembershipTests.SyncHistoryApiTests;

namespace MembershipTests;

/// <summary>
/// A master secret mounted with the wrong bytes against real PostgreSQL. Every test has versions of its own.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class MasterSecretCheckTests(DatabaseFixture fixture)
{
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task AWrongMountedSecret_HoldsThePage_AndTheMessagesArriveOnceItIsCorrected(bool delta)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);

		Secrets right = new(NewVersion());
		context.MasterSecrets = right;
		Accepted first = await SendAsync(context, db, group.Founder, group.Chat.Id, "first");
		Accepted damaged = await SendAsync(context, db, group.Founder, group.Chat.Id, "damaged for good");
		Accepted last = await SendAsync(context, db, group.Founder, group.Chat.Id, "last");
		await db.SyncMessageKeys.Where(k => k.MessageId == damaged.Message.MessageId)
			.ExecuteUpdateAsync(set => set.SetProperty(k => k.Tag, new byte[16]));

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Second, $"conn-wrong-secret-{delta}");
		SyncBoundary boundary = Assert.Single(
			await AllBoundariesAsync(context, db, group.Second, handshake), b => b.Scope!.ChatId == group.Chat.Id.ToString());

		Secrets wrong = new(right.CurrentVersion);
		context.MasterSecrets = wrong;
		Assert.Equal(SyncErrorCode.Unavailable, (await ReadAsync()).Failure?.Code);
		Assert.NotEqual(0, wrong.Reloads);

		// The same with a check record, which needs no other record to tell.
		context.MasterSecrets = right;
		await CheckOf(right).EstablishAsync(db);
		context.MasterSecrets = wrong;
		Assert.Equal(SyncErrorCode.Unavailable, (await ReadAsync()).Failure?.Code);

		context.MasterSecrets = right;
		SyncResult<SyncPage> arrived = await ReadAsync();
		Assert.Null(arrived.Failure);
		Assert.True(arrived.Value!.Complete);
		Assert.Equal(
			new[] { first.Message.MessageId, last.Message.MessageId }.Order(),
			arrived.Value.Changes.Where(c => c.Kind == ChangeKind.Message).Select(c => c.Message!.Message.MessageId).Order());

		async Task<SyncResult<SyncPage>> ReadAsync()
		{
			await using AppDbContext read = context.CreateContext();
			SyncPageRequest request = new(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 50);
			return delta
				? await context.SyncPages(read).ReadDeltaAsync(group.Second.Principal, request)
				: await context.SyncPages(read).ReadHistoryAsync(group.Second.Principal, request);
		}
	}

	[Fact]
	public async Task TheFirstReplicaFixesTheSecretOfAVersion_AndOneWithOtherBytesIsRefused()
	{
		await using AppDbContext db = fixture.CreateContext();
		Secrets first = new(NewVersion());
		await CheckOf(first).EstablishAsync(db);

		await CheckOf(first).EstablishAsync(db);
		Secrets other = new(first.CurrentVersion);
		MasterSecretMismatchException refused = await Assert.ThrowsAsync<MasterSecretMismatchException>(
			() => CheckOf(other).EstablishAsync(db));

		Assert.Contains(first.CurrentVersion, refused.Message);
		Assert.DoesNotContain(Convert.ToBase64String(other.GetKey(other.CurrentVersion)), refused.ToString());
		Assert.Equal(1, await db.SyncMasterKeyChecks.CountAsync(c => c.Version == first.CurrentVersion));
	}

	[Fact]
	public async Task RecordsWrittenBeforeTheCheckExisted_RefuseASecretThatOpensNoneOfThem()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Secrets right = new(NewVersion());
		context.MasterSecrets = right;
		await SendAsync(context, db, group.Founder, group.Chat.Id, "already stored");

		await Assert.ThrowsAsync<MasterSecretMismatchException>(() => CheckOf(new Secrets(right.CurrentVersion)).EstablishAsync(db));
		Assert.False(await db.SyncMasterKeyChecks.AnyAsync(c => c.Version == right.CurrentVersion));

		await CheckOf(right).EstablishAsync(db);
		Assert.True(await db.SyncMasterKeyChecks.AnyAsync(c => c.Version == right.CurrentVersion));
	}

	[Theory]
	[InlineData(5, 1)]
	[InlineData(30, 1)]
	public async Task AWrongSecretThatAlreadyWroteRecords_IsRefused_AndTheRightOneStarts(int rightRecords, int wrongRecords)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Secrets right = new(NewVersion());
		Secrets wrong = new(right.CurrentVersion);
		await SendManyAsync(context, db, group, right, rightRecords);
		await SendManyAsync(context, db, group, wrong, wrongRecords);

		await Assert.ThrowsAsync<MasterSecretMismatchException>(() => CheckOf(wrong).EstablishAsync(db));
		await CheckOf(right).EstablishAsync(db);
		await Assert.ThrowsAsync<MasterSecretMismatchException>(() => CheckOf(wrong).EstablishAsync(db));
	}

	[Fact]
	public async Task OneDamagedRecordAmongReadableOnes_DoesNotRefuseTheRightSecret()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Secrets right = new(NewVersion());
		List<Accepted> sent = await SendManyAsync(context, db, group, right, 3);
		await DamageAsync(db, sent[0]);

		await CheckOf(right).EstablishAsync(db);

		Assert.True(await CheckOf(right).IsRightSecretAsync(db, right.CurrentVersion));
	}

	/// <summary>
	/// One damaged record, or as many records of each of two secrets: the data cannot tell the right secret, so
	/// both are refused. A new version, with the refused secret as an older one, lets the replicas start.
	/// </summary>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task ASecretTheRecordsCannotProve_IsRefusedWithWhatWasTried_AndStartsAsAnOlderVersion(bool damaged)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Secrets right = new(NewVersion());
		Secrets wrong = new(right.CurrentVersion);
		List<Accepted> sent = await SendManyAsync(context, db, group, right, 1);
		if (damaged)
		{
			await DamageAsync(db, sent[0]);
		}
		else
		{
			await SendManyAsync(context, db, group, wrong, 1);
		}

		MasterSecretMismatchException refused = await Assert.ThrowsAsync<MasterSecretMismatchException>(
			() => CheckOf(right).EstablishAsync(db));
		Assert.Contains(damaged ? "opens 0 of the 1 records" : "opens 1 of the 2 records", refused.Message);
		await Assert.ThrowsAsync<MasterSecretMismatchException>(() => CheckOf(wrong).EstablishAsync(db));
		Assert.False(await db.SyncMasterKeyChecks.AnyAsync(c => c.Version == right.CurrentVersion));

		Secrets next = new(NewVersion(), right);
		await CheckOf(next).EstablishAsync(db);

		Assert.True(await db.SyncMasterKeyChecks.AnyAsync(c => c.Version == next.CurrentVersion));
		Assert.False(await db.SyncMasterKeyChecks.AnyAsync(c => c.Version == right.CurrentVersion));
	}

	[Theory]
	[InlineData(1)]
	[InlineData(2)]
	public async Task AWrongOlderSecretFromTheFirstStart_HoldsThePage_UntilItIsCorrected(int oldRecords)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Secrets old = new(NewVersion());
		await SendManyAsync(context, db, group, old, oldRecords);

		Secrets mounted = new(NewVersion(), new Secrets(old.CurrentVersion));
		await CheckOf(mounted).EstablishAsync(db);
		Assert.False(await db.SyncMasterKeyChecks.AnyAsync(c => c.Version == old.CurrentVersion));
		await SendManyAsync(context, db, group, mounted, 1);

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Second, $"conn-wrong-older-{oldRecords}");
		SyncBoundary boundary = Assert.Single(
			await AllBoundariesAsync(context, db, group.Second, handshake), b => b.Scope!.ChatId == group.Chat.Id.ToString());
		SyncPageRequest request = new(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 50);

		SyncResult<SyncPage> held = await context.SyncPages(db).ReadHistoryAsync(group.Second.Principal, request);
		Assert.Equal(SyncErrorCode.Unavailable, held.Failure?.Code);

		context.MasterSecrets = new Secrets(NewVersion(), old, mounted);
		SyncResult<SyncPage> arrived = await context.SyncPages(db).ReadHistoryAsync(group.Second.Principal, request);
		Assert.Null(arrived.Failure);
		Assert.Equal(oldRecords + 1, arrived.Value!.Changes.Count(c => c.Kind == ChangeKind.Message));
	}

	[Fact]
	public async Task ANewCurrentVersion_AlsoFixesTheOlderOnesWhoseRecordsItsReplicaCanOpen()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Secrets old = new(NewVersion());
		context.MasterSecrets = old;
		await SendAsync(context, db, group.Founder, group.Chat.Id, "under the old secret");

		Secrets rotated = new(NewVersion(), old);
		await CheckOf(rotated).EstablishAsync(db);
		await CheckOf(rotated).EstablishOlderAsync(db);

		Assert.True(await db.SyncMasterKeyChecks.AnyAsync(c => c.Version == old.CurrentVersion));
		Assert.True(await CheckOf(rotated).IsRightSecretAsync(db, old.CurrentVersion));
		Assert.False(await CheckOf(new Secrets(old.CurrentVersion)).IsRightSecretAsync(db, old.CurrentVersion));
	}

	[Fact]
	public async Task ALaterStartWithTheSameCurrentSecret_EstablishesTheMissingOlderCheck()
	{
		using SecretDirectory directory = new();
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Secrets old = new(NewVersion());
		await SendManyAsync(context, db, group, old, 1);

		string current = NewVersion();
		directory.Write(current);
		await StartAsync();
		Assert.True(await db.SyncMasterKeyChecks.AnyAsync(c => c.Version == current));
		Assert.False(await db.SyncMasterKeyChecks.AnyAsync(c => c.Version == old.CurrentVersion));

		directory.Write(old.CurrentVersion, old.GetKey(old.CurrentVersion));
		await StartAsync();
		Assert.True(await db.SyncMasterKeyChecks.AnyAsync(c => c.Version == old.CurrentVersion));

		async Task StartAsync()
		{
			await using ServiceProvider provider = Provider(directory, current, () => fixture.CreateContext());
			MasterSecretCheckHostedService service = provider.GetRequiredService<MasterSecretCheckHostedService>();
			await service.StartAsync(CancellationToken.None);
			await service.ExecuteTask!;
		}
	}

	[Fact]
	public async Task AReplica_DoesNotStartWithAWrongSecret()
	{
		using SecretDirectory right = new();
		using SecretDirectory wrong = new();
		string version = NewVersion();
		right.Write(version);
		wrong.Write(version);

		await using (ServiceProvider provider = Provider(right, version, () => fixture.CreateContext()))
		{
			VerifiedMasterSecretProvider secrets = provider.GetRequiredService<VerifiedMasterSecretProvider>();
			Assert.Throws<MasterSecretUnavailableException>(() => secrets.GetKey(version));
			await provider.GetRequiredService<MasterSecretCheckHostedService>().StartAsync(CancellationToken.None);
			Assert.Equal(32, secrets.GetKey(version).Length);
		}

		await using (ServiceProvider provider = Provider(wrong, version, () => fixture.CreateContext()))
		{
			await Assert.ThrowsAsync<MasterSecretMismatchException>(
				() => provider.GetRequiredService<MasterSecretCheckHostedService>().StartAsync(CancellationToken.None));
			Assert.Throws<MasterSecretUnavailableException>(
				() => provider.GetRequiredService<VerifiedMasterSecretProvider>().GetKey(version));
		}
	}

	[Fact]
	public async Task WhileTheDatabaseCannotAnswer_TheReplicaStarts_ButProtectsNothing()
	{
		using SecretDirectory directory = new();
		string version = NewVersion();
		directory.Write(version);
		await using ServiceProvider provider = Provider(directory, version, () => new AppDbContext(
			new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=127.0.0.1;Port=1;Username=none;Database=none;Timeout=1").Options));
		MasterSecretCheckHostedService service = provider.GetRequiredService<MasterSecretCheckHostedService>();

		await service.StartAsync(CancellationToken.None);
		try
		{
			Assert.Throws<MasterSecretUnavailableException>(
				() => provider.GetRequiredService<VerifiedMasterSecretProvider>().GetKey(version));
			Assert.False(provider.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested);
		}
		finally
		{
			await service.StopAsync(CancellationToken.None);
		}
	}

	private static async Task<List<Accepted>> SendManyAsync(
		MembershipTestContext context, AppDbContext db, SharedHistoryTests.Group group, Secrets secrets, int count)
	{
		context.MasterSecrets = secrets;
		List<Accepted> sent = [];
		for (int i = 0; i < count; i++)
		{
			sent.Add(await SendAsync(context, db, group.Founder, group.Chat.Id, $"message {i}"));
		}
		return sent;
	}

	private static Task DamageAsync(AppDbContext db, Accepted message) =>
		db.SyncMessageKeys.Where(k => k.MessageId == message.Message.MessageId)
			.ExecuteUpdateAsync(set => set.SetProperty(k => k.Tag, new byte[16]));

	private static string NewVersion() => Guid.NewGuid().ToString("N");

	internal static MasterSecretCheck CheckOf(IMasterSecretProvider secrets) =>
		new(secrets, TimeProvider.System, NullLogger<MasterSecretCheck>.Instance);

	private static ServiceProvider Provider(SecretDirectory directory, string version, Func<AppDbContext> database)
	{
		ServiceCollection services = new();
		services.AddLogging();
		services.AddSingleton(TimeProvider.System);
		services.AddSingleton(Options.Create(new MasterSecretOptions { DirectoryPath = directory.Path, CurrentVersion = version }));
		services.AddSingleton<FileMasterSecretProvider>();
		services.AddSingleton<VerifiedMasterSecretProvider>();
		services.AddSingleton<IHostApplicationLifetime, Lifetime>();
		services.AddSingleton<MasterSecretCheckHostedService>();
		services.AddScoped(_ => database());
		return services.BuildServiceProvider();
	}

	/// <summary>Random bytes for its own version; the older ones keep theirs.</summary>
	private sealed class Secrets(string current, params Secrets[] older) : IMasterSecretProvider
	{
		private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

		public string CurrentVersion => current;

		public int Reloads { get; private set; }

		public byte[] GetKey(string version) => version == current
			? [.. _key]
			: older.FirstOrDefault(o => o.CurrentVersion == version)?.GetKey(version)
				?? throw new MasterSecretUnavailableException($"No master secret for version '{version}'.");

		public void Reload(string version) => Reloads++;
	}

	private sealed class SecretDirectory : IDisposable
	{
		public string Path { get; } = Directory.CreateTempSubdirectory("chatapp-membershiptests-").FullName;

		public void Write(string version, byte[]? key = null) =>
			File.WriteAllBytes(System.IO.Path.Combine(Path, $"{version}.key"), key ?? RandomNumberGenerator.GetBytes(32));

		public void Dispose() => Directory.Delete(Path, recursive: true);
	}

	private sealed class Lifetime : IHostApplicationLifetime
	{
		private readonly CancellationTokenSource _stopping = new();

		public CancellationToken ApplicationStarted => CancellationToken.None;
		public CancellationToken ApplicationStopping => _stopping.Token;
		public CancellationToken ApplicationStopped => CancellationToken.None;
		public void StopApplication() => _stopping.Cancel();
	}
}
