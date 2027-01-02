using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Services.Push.Interface;
using Services.Push.Models;

namespace Services.Push.Service;

/// <summary>
/// Drains due <c>SyncPushTasks</c>: one bounded claim per scope, and each claimed task dispatched in a scope of
/// its own, outside the claim's transaction. Owns nothing durable: a crash leaves the task leased until the
/// lease expires and any replica takes it again.
/// </summary>
public sealed class PushDispatchHostedService(
	IServiceScopeFactory scopeFactory,
	IOptions<PushOptions> options,
	ILogger<PushDispatchHostedService> logger) : BackgroundService
{
	private readonly string _owner = Owner();

	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		TimeSpan poll = TimeSpan.FromSeconds(options.Value.PollSeconds);

		while (!stoppingToken.IsCancellationRequested)
		{
			bool full;
			try
			{
				full = await DispatchOnePortionAsync(stoppingToken);
			}
			catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
			{
				return;
			}
			catch (Exception ex)
			{
				logger.LogError(ex, "Push dispatch portion failed; retrying after the poll interval.");
				full = false;
			}

			if (full)
			{
				continue;
			}

			try
			{
				await Task.Delay(poll, stoppingToken);
			}
			catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
			{
				return;
			}
		}
	}

	/// <summary>Claims and dispatches at most one batch; true when the batch came back full. Public so tests can run one portion deterministically.</summary>
	public async Task<bool> DispatchOnePortionAsync(CancellationToken ct)
	{
		int batch = options.Value.ClaimBatchSize;
		IReadOnlyList<PushTaskClaim> claims;
		await using (AsyncServiceScope scope = scopeFactory.CreateAsyncScope())
		{
			claims = await scope.ServiceProvider.GetRequiredService<IPushTaskStore>().ClaimAsync(_owner, batch, ct);
		}

		foreach (PushTaskClaim claim in claims)
		{
			try
			{
				await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
				await scope.ServiceProvider.GetRequiredService<IPushDispatchService>().DispatchAsync(claim, ct);
			}
			catch (OperationCanceledException) when (ct.IsCancellationRequested)
			{
				return false;
			}
			catch (Exception ex)
			{
				logger.LogWarning(ex, "Push task {TaskId} failed; it will be retried.", claim.Id);
				await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
				await scope.ServiceProvider.GetRequiredService<IPushTaskStore>()
					.ReleaseForRetryAsync(claim, $"dispatch failed: {ex.Message}", CancellationToken.None);
			}
		}

		return claims.Count >= batch;
	}

	private static string Owner()
	{
		string owner = $"{Environment.MachineName}:{Guid.NewGuid():N}";
		return owner.Length <= 100 ? owner : owner[^100..];
	}
}
