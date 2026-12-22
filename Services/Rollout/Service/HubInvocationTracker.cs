using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;
using Microsoft.AspNetCore.SignalR;

namespace Services.Rollout.Service;

/// <summary>
/// Counts the hub invocations running on each connection, so <see cref="ConnectionDrain"/> can let them
/// finish before it closes the connection: closing cancels <c>Context.ConnectionAborted</c>, which the
/// invocations pass down to their work. A connection has its entry from connect to disconnect, so a drain
/// that reaches a connection already gone keeps nothing.
/// </summary>
public sealed class HubInvocationTracker : IHubFilter
{
	private sealed class Running
	{
		public int Count;
		public bool Draining;
		public bool Disconnected;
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

	/// <summary>
	/// SignalR writes an invocation's answer in its continuation of the task this filter returns, and a
	/// write after the connection is closed is dropped. This source stays pending until SignalR has
	/// registered that continuation and then runs it inline, so the invocation counts as running until
	/// the continuation first yields, even when the hub method completed synchronously.
	/// </summary>
	private sealed class Answer(IDisposable invocation) : IValueTaskSource<object?>
	{
		private readonly object _sync = new();
		private Action<object?>? _continuation;
		private object? _state;
		private ExecutionContext? _executionContext;
		private bool _awaited;
		private bool _completed;
		private object? _result;
		private ExceptionDispatchInfo? _error;

		public void SetResult(object? result) => Complete(result, null);

		public void SetException(Exception error) => Complete(null, ExceptionDispatchInfo.Capture(error));

		public ValueTaskSourceStatus GetStatus(short token)
		{
			lock (_sync)
			{
				if (!_awaited || !_completed)
				{
					return ValueTaskSourceStatus.Pending;
				}

				return _error is null ? ValueTaskSourceStatus.Succeeded
					: _error.SourceException is OperationCanceledException ? ValueTaskSourceStatus.Canceled
					: ValueTaskSourceStatus.Faulted;
			}
		}

		public object? GetResult(short token)
		{
			lock (_sync)
			{
				_error?.Throw();
				return _result;
			}
		}

		public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
		{
			ExecutionContext? executionContext = (flags & ValueTaskSourceOnCompletedFlags.FlowExecutionContext) != 0 ? ExecutionContext.Capture() : null;
			bool completed;
			lock (_sync)
			{
				_awaited = true;
				completed = _completed;
				if (!completed)
				{
					_continuation = continuation;
					_state = state;
					_executionContext = executionContext;
				}
			}

			if (completed)
			{
				// Running it inline here would re-enter SignalR's method before it has finished suspending.
				ThreadPool.UnsafeQueueUserWorkItem(_ => Resume(continuation, state, executionContext), null);
			}
		}

		private void Complete(object? result, ExceptionDispatchInfo? error)
		{
			Action<object?>? continuation;
			object? state;
			ExecutionContext? executionContext;
			lock (_sync)
			{
				_result = result;
				_error = error;
				_completed = true;
				continuation = _continuation;
				state = _state;
				executionContext = _executionContext;
			}

			if (continuation is not null)
			{
				Resume(continuation, state, executionContext);
			}
		}

		private void Resume(Action<object?> continuation, object? state, ExecutionContext? executionContext)
		{
			try
			{
				if (executionContext is null)
				{
					continuation(state);
				}
				else
				{
					ExecutionContext.Run(executionContext, s => continuation(s), state);
				}
			}
			finally
			{
				invocation.Dispose();
			}
		}
	}

	private readonly object _sync = new();
	private readonly Dictionary<string, Running> _byConnection = [];

	public ValueTask<object?> InvokeMethodAsync(HubInvocationContext invocationContext, Func<HubInvocationContext, ValueTask<object?>> next)
	{
		string connectionId = invocationContext.Context.ConnectionId;
		if (!TryEnter(connectionId))
		{
			// Started after its connection began draining, it could be cut off midway by the close, so it
			// never starts and fails with the connection, like an invocation lost in transport.
			return new ValueTask<object?>(EndWithConnectionAsync(invocationContext.Context.ConnectionAborted));
		}

		Answer answer = new(new Invocation(this, connectionId));
		_ = RunAsync();
		return new ValueTask<object?>(answer, 0);

		async Task RunAsync()
		{
			try
			{
				answer.SetResult(await next(invocationContext));
			}
			catch (Exception ex)
			{
				answer.SetException(ex);
			}
		}
	}

	public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
	{
		string connectionId = context.Context.ConnectionId;
		// Before the hub registers the connection, so a drain that finds it there also finds its entry.
		lock (_sync)
		{
			Entry(connectionId);
		}

		try
		{
			await next(context);
		}
		catch
		{
			Forget(connectionId);
			throw;
		}
	}

	public async Task OnDisconnectedAsync(HubLifetimeContext context, Exception? exception, Func<HubLifetimeContext, Exception?, Task> next)
	{
		try
		{
			await next(context, exception);
		}
		finally
		{
			Forget(context.Context.ConnectionId);
		}
	}

	/// <summary>Marks one invocation on the connection as running until the result is disposed.</summary>
	public IDisposable Begin(string connectionId)
	{
		lock (_sync)
		{
			Entry(connectionId).Count++;
		}

		return new Invocation(this, connectionId);
	}

	/// <summary>
	/// From now on, invocations arriving on the connection are not started and end when it closes. The
	/// task completes once none of the invocations already running is left, at once for a connection that
	/// has already disconnected.
	/// </summary>
	public Task DrainAsync(string connectionId)
	{
		lock (_sync)
		{
			if (!_byConnection.TryGetValue(connectionId, out Running? running))
			{
				return Task.CompletedTask;
			}

			running.Draining = true;
			if (running.Count == 0)
			{
				return Task.CompletedTask;
			}

			running.Idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			return running.Idle.Task;
		}
	}

	private static async Task<object?> EndWithConnectionAsync(CancellationToken connectionAborted)
	{
		await Task.Delay(Timeout.Infinite, connectionAborted);
		return null;
	}

	private Running Entry(string connectionId)
	{
		if (!_byConnection.TryGetValue(connectionId, out Running? running))
		{
			running = new Running();
			_byConnection[connectionId] = running;
		}

		return running;
	}

	private bool TryEnter(string connectionId)
	{
		lock (_sync)
		{
			Running running = Entry(connectionId);
			if (running.Draining)
			{
				return false;
			}

			running.Count++;
			return true;
		}
	}

	private void Exit(string connectionId)
	{
		TaskCompletionSource? idle = null;
		lock (_sync)
		{
			if (_byConnection.TryGetValue(connectionId, out Running? running) && --running.Count == 0)
			{
				idle = running.Idle;
				running.Idle = null;
				if (running.Disconnected)
				{
					_byConnection.Remove(connectionId);
				}
			}
		}

		idle?.TrySetResult();
	}

	private void Forget(string connectionId)
	{
		lock (_sync)
		{
			if (_byConnection.TryGetValue(connectionId, out Running? running))
			{
				running.Disconnected = true;
				if (running.Count == 0)
				{
					_byConnection.Remove(connectionId);
				}
			}
		}
	}
}
