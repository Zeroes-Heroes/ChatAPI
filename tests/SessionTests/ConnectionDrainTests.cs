using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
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
/// to each connection before that connection is closed, portions are kept apart and never wait for a
/// slow connection, the overall bound holds without a last burst, a failing or hanging notice never keeps
/// a connection open, running hub invocations finish before their connection is closed unless their grace
/// has run out, connections registered during a drain are drained too, a drain waits for the closed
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
				default:
					SessionControlEvent notice = Assert.IsType<SessionControlEvent>(args[0]);
					order.Enqueue($"notice:{connectionId}:{method}:{notice.SessionId}:{notice.Reason}");
					return behaviour == NoticeBehaviour.Hang ? Task.Delay(Timeout.Infinite, CancellationToken.None) : Task.CompletedTask;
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
		public HubInvocationTracker Invocations { get; } = new();
		public ConnectionDrain Drain { get; }

		public Harness(RolloutOptions options, NoticeBehaviour behaviour = NoticeBehaviour.Deliver, TimeProvider? clock = null)
		{
			Health.Report(postgres: true, redis: true, broker: true);
			Drain = new ConnectionDrain(
				Registry, new RecordingHubContext(Order, behaviour), Health, Invocations, Options.Create(options),
				clock ?? new FakeTimeProvider(Now), NullLogger<ConnectionDrain>.Instance);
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

	private static RolloutOptions Fast(
		int portionSize = 100, int drainSeconds = 15, int intervalMs = 10, int noticeTimeoutMs = 2000, int invocationGraceMs = 5000) => new()
	{
		ReadinessGraceSeconds = 0,
		DrainSeconds = drainSeconds,
		PortionSize = portionSize,
		PortionIntervalMs = intervalMs,
		NoticeTimeoutMs = noticeTimeoutMs,
		InvocationGraceMs = invocationGraceMs,
		MinConnectionAgeSeconds = 300,
	};

	private static string Notice(string id) => $"notice:{id}:{LiveEvents.SessionControl}:sess-{id}:Draining";

	private sealed class TestHub : Hub;

	/// <summary>Unlike <see cref="FakeTimeProvider"/>, its clock moves with the timers.</summary>
	private sealed class RunningClock(DateTimeOffset start) : TimeProvider
	{
		private readonly Stopwatch _elapsed = Stopwatch.StartNew();

		public override DateTimeOffset GetUtcNow() => start + _elapsed.Elapsed;
	}

	private sealed class TestCallerContext(string connectionId, CancellationToken aborted) : HubCallerContext
	{
		public override string ConnectionId => connectionId;
		public override string? UserIdentifier => null;
		public override ClaimsPrincipal? User => null;
		public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
		public override IFeatureCollection Features { get; } = new FeatureCollection();
		public override CancellationToken ConnectionAborted => aborted;
		public override void Abort() => throw new NotSupportedException();
	}

	private static readonly MethodInfo AnyHubMethod = typeof(TestHub).GetMethod(nameof(Hub.Dispose))!;

	private static HubInvocationContext Invocation(HubCallerContext caller) =>
		new(caller, new ServiceCollection().BuildServiceProvider(), new TestHub(), AnyHubMethod, []);

	private static HubLifetimeContext Lifetime(HubCallerContext caller) =>
		new(caller, new ServiceCollection().BuildServiceProvider(), new TestHub());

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
	public async Task DrainReplica_MovesOldestFirst_InPortions()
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
	public async Task DrainReplica_StartsTheNextPortions_WhileAConnectionOfAnEarlierOneIsStillBusy()
	{
		Harness harness = new(Fast(portionSize: 1, invocationGraceMs: 10_000));
		harness.Add("busy", TimeSpan.FromMinutes(3));
		harness.Add("c2", TimeSpan.FromMinutes(2));
		harness.Add("c3", TimeSpan.FromMinutes(1));
		IDisposable invocation = harness.Invocations.Begin("busy");

		Task drain = harness.Drain.DrainReplicaAsync();
		await WaitUntilAsync(() => harness.Aborted().Length == 2);

		Assert.Equal(["abort:c2", "abort:c3"], harness.Aborted());
		Assert.False(drain.IsCompleted);

		invocation.Dispose();
		await drain.WaitAsync(TimeSpan.FromSeconds(15));
		Assert.Equal("abort:busy", harness.Aborted().Last());
	}

	[Fact]
	public async Task DrainReplica_GrowsEveryPortionEvenly_WhenTheConfiguredOnesWouldNotFitTheBound()
	{
		// 3000 ms - 900 ms grace - 100 ms notice leaves room for portions starting at 0, 1000 and 2000 ms.
		Harness harness = new(Fast(portionSize: 1, drainSeconds: 3, intervalMs: 1000, noticeTimeoutMs: 100, invocationGraceMs: 900));
		List<IDisposable> running = [];
		for (int i = 1; i <= 6; i++)
		{
			harness.Add($"c{i}", TimeSpan.FromMinutes(10 - i));
			running.Add(harness.Invocations.Begin($"c{i}"));
		}

		Task drain = harness.Drain.DrainReplicaAsync();
		int Notices() => harness.Order.Count(e => e.StartsWith("notice:", StringComparison.Ordinal));
		foreach (int expected in new[] { 2, 4, 6 })
		{
			await WaitUntilAsync(() => Notices() >= expected);
			Assert.Equal(expected, Notices());
		}

		running.ForEach(r => r.Dispose());
		await drain.WaitAsync(TimeSpan.FromSeconds(15));
		Assert.Equal(6, harness.Aborted().Length);
	}

	[Fact]
	public async Task DrainReplica_AlsoDrainsAConnectionRegisteredWhileItRuns()
	{
		Harness harness = new(Fast());
		harness.Add("c1", TimeSpan.FromMinutes(1));
		IDisposable invocation = harness.Invocations.Begin("c1");

		Task drain = harness.Drain.DrainReplicaAsync();
		await WaitUntilAsync(() => harness.IndexOf(Notice("c1")) >= 0);
		harness.Add("late", TimeSpan.Zero);
		invocation.Dispose();
		await drain.WaitAsync(TimeSpan.FromSeconds(15));

		Assert.True(harness.IndexOf(Notice("late")) >= 0);
		Assert.True(harness.IndexOf(Notice("late")) < harness.IndexOf("abort:late"));
		Assert.True(harness.IndexOf("abort:c1") < harness.IndexOf(Notice("late")));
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
	public async Task Rebalance_KeepsTheConfiguredPortions_WhateverTheDrainBound()
	{
		Harness harness = new(Fast(portionSize: 1, drainSeconds: 0, intervalMs: 1000));
		harness.Add("old-1", TimeSpan.FromMinutes(30));
		harness.Add("old-2", TimeSpan.FromMinutes(20));

		Assert.True(harness.Drain.TryStartRebalance(2, out _));
		await WaitUntilAsync(() => harness.Aborted().Length >= 1);
		Assert.Equal(["abort:old-1"], harness.Aborted());

		await WaitUntilAsync(() => harness.Aborted().Length == 2);
		Assert.Equal("abort:old-2", harness.Aborted().Last());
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
	public async Task DrainReplica_RefusesANewInvocation_WhileTheDrainingNoticeIsStillSending()
	{
		Harness harness = new(Fast(noticeTimeoutMs: 500), NoticeBehaviour.Hang);
		using CancellationTokenSource aborted = new();
		TestCallerContext caller = new("c1", aborted.Token);
		await harness.Invocations.OnConnectedAsync(Lifetime(caller), _ => Task.CompletedTask);
		harness.Add("c1", TimeSpan.FromMinutes(1));

		Task drain = harness.Drain.DrainReplicaAsync();
		Assert.Contains(Notice("c1"), harness.Order);

		bool started = false;
		Task<object?> send = harness.Invocations.InvokeMethodAsync(Invocation(caller), _ =>
		{
			started = true;
			return ValueTask.FromResult<object?>(null);
		}).AsTask();

		Assert.False(started);
		Assert.False(drain.IsCompleted);
		await drain.WaitAsync(TimeSpan.FromSeconds(15));
		aborted.Cancel();
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send.WaitAsync(TimeSpan.FromSeconds(15)));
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
	public async Task DrainReplica_ClosesAConnectionWithARunningInvocation_OnceItsGraceHasRunOut()
	{
		Harness harness = new(Fast(invocationGraceMs: 100));
		harness.Add("busy", TimeSpan.FromMinutes(1));
		using IDisposable invocation = harness.Invocations.Begin("busy");

		await harness.Drain.DrainReplicaAsync().WaitAsync(TimeSpan.FromSeconds(15));

		Assert.Equal(["abort:busy"], harness.Aborted());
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
	public async Task DrainReplica_KeepsTheOverallBound_AsTimePasses_EvenForAConnectionRegisteredDuringIt()
	{
		Harness harness = new(Fast(drainSeconds: 1, noticeTimeoutMs: 100, invocationGraceMs: 5000), clock: new RunningClock(Now));
		harness.Add("c1", TimeSpan.FromMinutes(1));
		using IDisposable first = harness.Invocations.Begin("c1");

		Stopwatch elapsed = Stopwatch.StartNew();
		Task drain = harness.Drain.DrainReplicaAsync();
		await WaitUntilAsync(() => harness.IndexOf(Notice("c1")) >= 0);
		harness.Add("late", TimeSpan.Zero);
		using IDisposable second = harness.Invocations.Begin("late");
		await drain.WaitAsync(TimeSpan.FromSeconds(15));

		// The late connection gets what is left of the 1 s bound, not a grace of its own.
		Assert.InRange(elapsed.ElapsedMilliseconds, 900, 1700);
		Assert.Equal(["abort:c1", "abort:late"], harness.Aborted());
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
		IDisposable first = tracker.Begin("c1");
		IDisposable second = tracker.Begin("c1");
		using IDisposable other = tracker.Begin("c2");
		Task idle = tracker.DrainAsync("c1");

		first.Dispose();
		first.Dispose();
		Assert.False(idle.IsCompleted);

		second.Dispose();
		await idle.WaitAsync(TimeSpan.FromSeconds(15));
		Assert.True(tracker.DrainAsync("c1").IsCompleted);
		Assert.False(tracker.DrainAsync("c2").IsCompleted);
	}

	[Fact]
	public async Task HubInvocationTracker_CountsASynchronouslyCompletedInvocation_UntilItsCallerHasTakenTheAnswer()
	{
		HubInvocationTracker tracker = new();
		ValueTask<object?> answer = tracker.InvokeMethodAsync(
			Invocation(new TestCallerContext("c1", CancellationToken.None)), _ => ValueTask.FromResult<object?>("done"));
		Task idle = tracker.DrainAsync("c1");
		Assert.False(idle.IsCompleted);

		bool idleWhenAnswered = true;
		async Task TakeAnswerAsync()
		{
			Assert.Equal("done", await answer);
			idleWhenAnswered = idle.IsCompleted;
		}

		await TakeAnswerAsync().WaitAsync(TimeSpan.FromSeconds(15));
		Assert.False(idleWhenAnswered);
		await idle.WaitAsync(TimeSpan.FromSeconds(15));
	}

	[Fact]
	public async Task HubInvocationTracker_DoesNotStartAnInvocationArrivingWhileDraining_AndEndsItWithTheConnection()
	{
		HubInvocationTracker tracker = new();
		using CancellationTokenSource aborted = new();
		TestCallerContext caller = new("c1", aborted.Token);
		await tracker.OnConnectedAsync(Lifetime(caller), _ => Task.CompletedTask);
		Assert.True(tracker.DrainAsync("c1").IsCompleted);

		bool started = false;
		ValueTask<object?> refused = tracker.InvokeMethodAsync(Invocation(caller), _ =>
		{
			started = true;
			return ValueTask.FromResult<object?>(null);
		});

		Assert.False(started);
		Assert.False(refused.IsCompleted);
		Assert.True(tracker.DrainAsync("c1").IsCompleted);

		aborted.Cancel();
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refused.AsTask().WaitAsync(TimeSpan.FromSeconds(15)));

		await tracker.OnDisconnectedAsync(Lifetime(caller), null, (_, _) => Task.CompletedTask);
		object? answer = await tracker.InvokeMethodAsync(Invocation(caller), _ => ValueTask.FromResult<object?>("after-reconnect-id-reuse"));
		Assert.Equal("after-reconnect-id-reuse", answer);
	}

	[Fact]
	public async Task HubInvocationTracker_RefusesInvocations_WhenTheDrainReachedTheConnectionWhileItWasStillConnecting()
	{
		HubInvocationTracker tracker = new();
		TestCallerContext caller = new("connecting", CancellationToken.None);
		await tracker.OnConnectedAsync(Lifetime(caller), _ =>
		{
			Assert.True(tracker.DrainAsync("connecting").IsCompleted);
			return Task.CompletedTask;
		});

		bool started = false;
		ValueTask<object?> refused = tracker.InvokeMethodAsync(Invocation(caller), _ =>
		{
			started = true;
			return ValueTask.FromResult<object?>(null);
		});

		Assert.False(started);
		Assert.False(refused.IsCompleted);
	}

	[Fact]
	public async Task HubInvocationTracker_KeepsNothing_WhenADrainReachesAConnectionThatHasAlreadyDisconnected()
	{
		HubInvocationTracker tracker = new();
		TestCallerContext caller = new("gone", CancellationToken.None);
		await tracker.OnConnectedAsync(Lifetime(caller), _ => Task.CompletedTask);
		await tracker.OnDisconnectedAsync(Lifetime(caller), null, (_, _) => Task.CompletedTask);

		Assert.True(tracker.DrainAsync("gone").IsCompleted);

		object? answer = await tracker.InvokeMethodAsync(Invocation(caller), _ => ValueTask.FromResult<object?>("not-draining"))
			.AsTask().WaitAsync(TimeSpan.FromSeconds(15));
		Assert.Equal("not-draining", answer);
	}
}
