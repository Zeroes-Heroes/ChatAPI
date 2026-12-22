using Microsoft.AspNetCore.SignalR;

namespace Services.Rollout.Service;

/// <summary>
/// Counts the hub invocations running on each connection, so <see cref="ConnectionDrain"/> can let them
/// finish before it closes the connection: closing cancels <c>Context.ConnectionAborted</c>, which the
/// invocations pass down to their work.
/// </summary>
public sealed class HubInvocationTracker : IHubFilter
{
	private sealed class Running
	{
		public int Count;
		public TaskCompletionSource? Idle;
	}

	private sealed class Invocation(HubInvocationTracker tracker, string connectionId) : IDisposable
	{
		private int _disposed;

		public void Dispose()
		{
			if (Interlocked.Exchange(ref _disposed, 1) == 0)
			{
				tracker.Exit(connectionId);
			}
		}
	}

	private readonly object _sync = new();
	private readonly Dictionary<string, Running> _byConnection = [];

	public ValueTask<object?> InvokeMethodAsync(HubInvocationContext invocationContext, Func<HubInvocationContext, ValueTask<object?>> next)
	{
		IDisposable invocation = Begin(invocationContext.Context.ConnectionId);
		// SignalR writes the invocation's answer only after this filter's task completes, and a write after
		// the connection is closed is dropped. Completing this source without asynchronous continuations
		// runs that write inline, so the invocation still counts as running until its answer is queued.
		TaskCompletionSource<object?> answered = new();
		_ = RunAsync();
		return new ValueTask<object?>(answered.Task);

		async Task RunAsync()
		{
			try
			{
				answered.SetResult(await next(invocationContext));
			}
			catch (Exception ex)
			{
				answered.SetException(ex);
			}
			finally
			{
				invocation.Dispose();
			}
		}
	}

	/// <summary>Marks one invocation on the connection as running until the result is disposed.</summary>
	public IDisposable Begin(string connectionId)
	{
		lock (_sync)
		{
			if (!_byConnection.TryGetValue(connectionId, out Running? running))
			{
				running = new Running();
				_byConnection[connectionId] = running;
			}

			running.Count++;
		}

		return new Invocation(this, connectionId);
	}

	/// <summary>Completes once no invocation is running on the connection.</summary>
	public Task WhenIdleAsync(string connectionId)
	{
		lock (_sync)
		{
			if (!_byConnection.TryGetValue(connectionId, out Running? running))
			{
				return Task.CompletedTask;
			}

			running.Idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			return running.Idle.Task;
		}
	}

	private void Exit(string connectionId)
	{
		TaskCompletionSource? idle = null;
		lock (_sync)
		{
			if (_byConnection.TryGetValue(connectionId, out Running? running) && --running.Count == 0)
			{
				_byConnection.Remove(connectionId);
				idle = running.Idle;
			}
		}

		idle?.TrySetResult();
	}
}
