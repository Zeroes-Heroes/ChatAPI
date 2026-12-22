using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Services.Health.Service;
using Services.Hubs;
using Services.Hubs.Models;
using Services.Rollout;
using Services.Rollout.Models;
using Services.Rollout.Service;
using Services.Sessions.Models;
using Services.Sessions.Service;
using Services.Utilities.Statics;
using Xunit;
using WireContracts = Services.Sync.Contracts;

namespace SessionTests;

/// <summary>
/// <see cref="ConnectionDrain"/> against the real registry and a recording hub context: the notice goes
/// to each connection before that connection is closed, portions are kept apart, the overall bound
/// holds, a failing or hanging notice never keeps a connection open, running hub invocations finish
/// before their connection is closed unless the bound has run out, a drain waits for the closed
/// connections to finish sending, and a rebalance moves only old enough connections while readiness
/// stays on.
/// </summary>
public class ConnectionDrainTests
{
	private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

	public enum NoticeBehaviour { Deliver, Throw, Hang }

	private sealed class RecordingProxy(string connectionId, ConcurrentQueue<string> order, NoticeBehaviour behaviour) : IClientProxy
	{
		public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
		{
			switch (behaviour)
			{
				case NoticeBehaviour.Throw:
					throw new InvalidOperationException("simulated transport failure");
				case NoticeBehaviour.Hang:
					return Task.Delay(Timeout.Infinite, CancellationToken.None);
				default:
					SessionControlEvent notice = Assert.IsType<SessionControlEvent>(args[0]);
					order.Enqueue($"notice:{connectionId}:{method}:{notice.SessionId}:{notice.Reason}");
					return Task.CompletedTask;
			}
		}
	}

	private sealed class RecordingHubClients(ConcurrentQueue<string> order, NoticeBehaviour behaviour) : IHubClients
	{
		public IClientProxy Client(string connectionId) => new RecordingProxy(connectionId, order, behaviour);
		public IClientProxy All => throw new NotSupportedException();
		public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
		public IClientProxy Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
		public IClientProxy Group(string groupName) => throw new NotSupportedException();
		public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
		public IClientProxy Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
		public IClientProxy User(string userId) => throw new NotSupportedException();
		public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();
	}

	private sealed class RecordingHubContext(ConcurrentQueue<string> order, NoticeBehaviour behaviour) : IHubContext<BaseHub>
	{
		public IHubClients Clients { get; } = new RecordingHubClients(order, behaviour);
		public IGroupManager Groups => throw new NotSupportedException();
	}

	private sealed class Harness
	{
		public ConcurrentQueue<string> Order { get; } = new();
		public SessionConnectionRegistry Registry { get; } = new();
		public DependencyHealth Health { get; } = new();
		public FakeTimeProvider Clock { get; } = new(Now);
		public HubInvocationTracker Invocations { get; } = new();
		public ConnectionDrain Drain { get; }

		public Harness(RolloutOptions options, NoticeBehaviour behaviour = NoticeBehaviour.Deliver)
		{
			Health.Report(postgres: true, redis: true, broker: true);
			Drain = new ConnectionDrain(
				Registry, new RecordingHubContext(Order, behaviour), Health, Invocations, Options.Create(options), Clock, NullLogger<ConnectionDrain>.Instance);
		}

		public void Add(string connectionId, TimeSpan age, Task? closed = null) =>
			Registry.Register(new LiveSessionConnection(
				connectionId, "acct", $"sess-{connectionId}", "dev", 1, 1, Now.AddHours(1), Now - age,
				() => Order.Enqueue($"abort:{connectionId}"))
			{
				Closed = closed ?? Task.CompletedTask,
			});

		public int IndexOf(string entry) => Array.IndexOf(Order.ToArray(), entry);

		public string[] Aborted() => [.. Order.Where(e => e.StartsWith("abort:", StringComparison.Ordinal))];
	}

	private static RolloutOptions Fast(int portionSize = 100, int drainSeconds = 15, int intervalMs = 10, int noticeTimeoutMs = 2000) => new()
	{
		ReadinessGraceSeconds = 0,
		DrainSeconds = drainSeconds,
		PortionSize = portionSize,
		PortionIntervalMs = intervalMs,
		NoticeTimeoutMs = noticeTimeoutMs,
		MinConnectionAgeSeconds = 300,
	};

	private static async Task WaitUntilAsync(Func<bool> condition)
	{
		using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
		while (!condition())
		{
			await Task.Delay(10, timeout.Token);
		}
	}

	[Fact]
	public async Task DrainReplica_StopsReadiness_AndNoticesEveryConnectionWithDraining_BeforeClosingIt()
	{
		Harness harness = new(Fast());
		harness.Add("c1", TimeSpan.FromMinutes(1));
		harness.Add("c2", TimeSpan.FromMinutes(2));

		await harness.Drain.DrainReplicaAsync();

		Assert.True(harness.Health.IsDraining);
		Assert.False(harness.Health.IsReady);
		Assert.False(harness.Health.IsLiveAvailable);
		foreach (string id in new[] { "c1", "c2" })
		{
			int notice = harness.IndexOf($"notice:{id}:{LiveEvents.SessionControl}:sess-{id}:Draining");
			Assert.True(notice >= 0);
			Assert.True(notice < harness.IndexOf($"abort:{id}"));
		}
	}

	[Fact]
	public async Task DrainReplica_MovesOldestFirst_InPortionsThatDoNotOverlap()
	{
		Harness harness = new(Fast(portionSize: 2));
		for (int i = 1; i <= 5; i++)
		{
			harness.Add($"c{i}", TimeSpan.FromMinutes(10 - i));
		}

		await harness.Drain.DrainReplicaAsync();

		Assert.Equal(["abort:c1", "abort:c2", "abort:c3", "abort:c4", "abort:c5"], harness.Aborted().Order());
		string[][] portions = [["c1", "c2"], ["c3", "c4"], ["c5"]];
		for (int p = 1; p < portions.Length; p++)
		{
			int lastAbortBefore = portions[p - 1].Max(id => harness.IndexOf($"abort:{id}"));
			int firstNoticeAfter = portions[p].Min(id => harness.IndexOf($"notice:{id}:{LiveEvents.SessionControl}:sess-{id}:Draining"));
			Assert.True(lastAbortBefore < firstNoticeAfter);
		}
	}

	[Fact]
	public async Task DrainReplica_WhenTheBoundIsSpent_MovesEverythingLeftAtOnce()
	{
		Harness harness = new(Fast(portionSize: 1, drainSeconds: 0, intervalMs: 10_000));
		for (int i = 1; i <= 4; i++)
		{
			harness.Add($"c{i}", TimeSpan.FromMinutes(i));
		}

		Stopwatch elapsed = Stopwatch.StartNew();
		await harness.Drain.DrainReplicaAsync();

		Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(5));
		Assert.Equal(4, harness.Aborted().Length);
	}

	[Theory]
	[InlineData(NoticeBehaviour.Throw)]
	[InlineData(NoticeBehaviour.Hang)]
	public async Task DrainReplica_ClosesTheConnection_EvenWhenItsNoticeFailsOrNeverCompletes(NoticeBehaviour behaviour)
	{
		Harness harness = new(Fast(noticeTimeoutMs: 100), behaviour);
		harness.Add("c1", TimeSpan.FromMinutes(1));

		await harness.Drain.DrainReplicaAsync().WaitAsync(TimeSpan.FromSeconds(15));

		Assert.Equal(["abort:c1"], harness.Aborted());
	}

	[Fact]
	public async Task Rebalance_MovesUpToCountOfTheOldestConnectionsOldEnough_AndKeepsReadiness()
	{
		Harness harness = new(Fast());
		harness.Add("young", TimeSpan.FromSeconds(30));
		harness.Add("old-1", TimeSpan.FromMinutes(30));
		harness.Add("old-2", TimeSpan.FromMinutes(20));
		harness.Add("old-3", TimeSpan.FromMinutes(10));

		Assert.Equal(new ConnectionCount(4, 3, false), harness.Drain.Count());

		Assert.True(harness.Drain.TryStartRebalance(2, out int selected));
		Assert.Equal(2, selected);
		await WaitUntilAsync(() => harness.Aborted().Length == 2);

		Assert.Equal(["abort:old-1", "abort:old-2"], harness.Aborted().Order());
		Assert.True(harness.IndexOf($"notice:old-1:{LiveEvents.SessionControl}:sess-old-1:Draining") < harness.IndexOf("abort:old-1"));
		Assert.True(harness.Health.IsReady);
		Assert.False(harness.Health.IsDraining);
	}

	[Fact]
	public async Task Rebalance_IsRefusedWhileDraining_AndWhileAnotherOperationRuns()
	{
		Harness hanging = new(Fast(noticeTimeoutMs: 1000), NoticeBehaviour.Hang);
		hanging.Add("old", TimeSpan.FromHours(1));

		Assert.True(hanging.Drain.TryStartRebalance(1, out _));
		Assert.False(hanging.Drain.TryStartRebalance(1, out int whileRunning));
		Assert.Equal(0, whileRunning);
		Assert.False(hanging.Drain.TryStartDrain(out _));
		await WaitUntilAsync(() => hanging.Aborted().Length == 1);

		Harness draining = new(Fast());
		draining.Add("old", TimeSpan.FromHours(1));
		draining.Health.BeginDraining();
		Assert.False(draining.Drain.TryStartRebalance(1, out _));
		Assert.Empty(draining.Aborted());
	}

	[Fact]
	public async Task TryStartDrain_TurnsReadinessOffBeforeReturning_AndMovesEveryConnection()
	{
		Harness harness = new(Fast());
		harness.Add("c1", TimeSpan.FromSeconds(1));
		harness.Add("c2", TimeSpan.FromHours(1));

		Assert.True(harness.Drain.TryStartDrain(out int connections));
		Assert.Equal(2, connections);
		Assert.False(harness.Health.IsReady);

		await WaitUntilAsync(() => harness.Aborted().Length == 2);
		Assert.True(harness.Drain.Count().Draining);
	}

	[Fact]
	public async Task NotifyAll_SendsTheReasonToEveryConnection_AndClosesNone()
	{
		Harness harness = new(Fast());
		harness.Add("c1", TimeSpan.FromMinutes(1));
		harness.Add("c2", TimeSpan.FromMinutes(1));

		await harness.Drain.NotifyAllAsync(WireContracts.SessionControlReason.DependencyUnavailable);

		Assert.Equal(
			[$"notice:c1:{LiveEvents.SessionControl}:sess-c1:DependencyUnavailable", $"notice:c2:{LiveEvents.SessionControl}:sess-c2:DependencyUnavailable"],
			harness.Order.Order());
		Assert.Empty(harness.Aborted());
	}

	[Fact]
	public async Task DrainReplica_LetsARunningInvocationFinish_BeforeClosingItsConnection()
	{
		Harness harness = new(Fast());
		harness.Add("busy", TimeSpan.FromMinutes(2));
		harness.Add("idle", TimeSpan.FromMinutes(1));
		IDisposable invocation = harness.Invocations.Begin("busy");

		Task drain = harness.Drain.DrainReplicaAsync();
		await WaitUntilAsync(() => harness.Aborted().Contains("abort:idle"));
		await Task.Delay(200);

		Assert.True(harness.IndexOf($"notice:busy:{LiveEvents.SessionControl}:sess-busy:Draining") >= 0);
		Assert.DoesNotContain("abort:busy", harness.Aborted());
		Assert.False(drain.IsCompleted);

		harness.Order.Enqueue("invocation-finished:busy");
		invocation.Dispose();
		await drain.WaitAsync(TimeSpan.FromSeconds(15));

		Assert.True(harness.IndexOf("invocation-finished:busy") < harness.IndexOf("abort:busy"));
	}

	[Fact]
	public async Task DrainReplica_ClosesAConnectionWithARunningInvocation_OnceTheBoundHasRunOut()
	{
		Harness harness = new(Fast(drainSeconds: 0));
		harness.Add("busy", TimeSpan.FromMinutes(1));
		using IDisposable invocation = harness.Invocations.Begin("busy");

		await harness.Drain.DrainReplicaAsync().WaitAsync(TimeSpan.FromSeconds(15));

		Assert.Equal(["abort:busy"], harness.Aborted());
	}

	[Fact]
	public async Task DrainReplica_ReturnsOnlyOnceTheClosedConnectionsHaveFinishedSending()
	{
		Harness harness = new(Fast());
		TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
		harness.Add("c1", TimeSpan.FromMinutes(1), closed.Task);

		Task drain = harness.Drain.DrainReplicaAsync();
		await WaitUntilAsync(() => harness.Aborted().Length == 1);
		await Task.Delay(200);
		Assert.False(drain.IsCompleted);

		closed.SetResult();
		await drain.WaitAsync(TimeSpan.FromSeconds(15));
	}

	[Fact]
	public async Task DrainReplica_StopsWaitingForAConnectionThatNeverFinishesClosing_AfterTheNoticeBound()
	{
		Harness harness = new(Fast(drainSeconds: 0, noticeTimeoutMs: 100));
		harness.Add("c1", TimeSpan.FromMinutes(1), new TaskCompletionSource().Task);

		await harness.Drain.DrainReplicaAsync().WaitAsync(TimeSpan.FromSeconds(15));

		Assert.Equal(["abort:c1"], harness.Aborted());
	}

	[Fact]
	public async Task HubInvocationTracker_IsIdleOnlyWhenEveryInvocationOnThatConnectionHasEnded()
	{
		HubInvocationTracker tracker = new();
		Assert.True(tracker.WhenIdleAsync("c1").IsCompleted);

		IDisposable first = tracker.Begin("c1");
		IDisposable second = tracker.Begin("c1");
		using IDisposable other = tracker.Begin("c2");
		Task idle = tracker.WhenIdleAsync("c1");

		first.Dispose();
		first.Dispose();
		Assert.False(idle.IsCompleted);

		second.Dispose();
		await idle.WaitAsync(TimeSpan.FromSeconds(15));
		Assert.True(tracker.WhenIdleAsync("c1").IsCompleted);
		Assert.False(tracker.WhenIdleAsync("c2").IsCompleted);
	}
}
