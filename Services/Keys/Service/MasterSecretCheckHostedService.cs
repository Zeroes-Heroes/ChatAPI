using Database.Context;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Services.Keys.Interface;

namespace Services.Keys.Service;

/// <summary>
/// Verifies the current master secret when a replica starts. A wrong one stops the replica. While PostgreSQL
/// cannot answer, the replica runs with the secret closed (<see cref="VerifiedMasterSecretProvider"/>) and
/// asks again; nothing can be written without PostgreSQL anyway.
/// </summary>
public sealed class MasterSecretCheckHostedService(
	FileMasterSecretProvider files,
	VerifiedMasterSecretProvider gate,
	IServiceScopeFactory scopeFactory,
	IHostApplicationLifetime lifetime,
	TimeProvider clock,
	ILogger<MasterSecretCheck> checkLogger,
	ILogger<MasterSecretCheckHostedService> logger) : BackgroundService
{
	private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);

	private bool _established;

	public override async Task StartAsync(CancellationToken cancellationToken)
	{
		_established = await TryEstablishAsync(cancellationToken);
		await base.StartAsync(cancellationToken);
	}

	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		try
		{
			while (!_established)
			{
				await Task.Delay(RetryInterval, clock, stoppingToken);
				_established = await TryEstablishAsync(stoppingToken);
			}
			await EstablishOlderAsync(stoppingToken);
		}
		catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
		{
		}
		catch (Exception ex) when (ex is MasterSecretMismatchException or MasterSecretUnavailableException)
		{
			logger.LogCritical(ex, "The current master secret cannot be used; this replica stops.");
			Environment.ExitCode = 1;
			lifetime.StopApplication();
		}
	}

	/// <summary>Reads every key record, so it runs beside the replica's work and never holds the current secret closed.</summary>
	private async Task EstablishOlderAsync(CancellationToken ct)
	{
		try
		{
			await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
			await new MasterSecretCheck(files, clock, checkLogger)
				.EstablishOlderAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), ct);
		}
		catch (Exception ex) when (!ct.IsCancellationRequested)
		{
			logger.LogWarning(ex, "The older master secrets could not be recorded; the next start tries again.");
		}
	}

	private async Task<bool> TryEstablishAsync(CancellationToken ct)
	{
		try
		{
			await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
			await new MasterSecretCheck(files, clock, checkLogger)
				.EstablishAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), ct);
		}
		catch (Exception ex) when (ex is not (MasterSecretMismatchException or MasterSecretUnavailableException) && !ct.IsCancellationRequested)
		{
			logger.LogWarning(ex, "The current master secret could not be verified yet; nothing is protected or opened with it until then.");
			return false;
		}

		gate.Accept();
		return true;
	}
}
