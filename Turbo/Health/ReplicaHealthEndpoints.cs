using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Services.Health.Interface;

namespace Turbo.Health;

/// <summary>
/// <c>/health/live</c> answers 200 while the process serves requests; <c>/health/ready</c> answers 200 or
/// 503 from <see cref="IDependencyHealth.IsReady"/>. Both are anonymous and carry only the status.
/// </summary>
public static class ReplicaHealthEndpoints
{
	public const string PathPrefix = "/health";

	private const string ReadyTag = "ready";

	public static IServiceCollection AddReplicaHealthChecks(this IServiceCollection services)
	{
		services.AddHealthChecks().AddCheck<ReadinessHealthCheck>("readiness", tags: [ReadyTag]);
		return services;
	}

	public static IEndpointRouteBuilder MapReplicaHealth(this IEndpointRouteBuilder endpoints)
	{
		endpoints.MapHealthChecks(PathPrefix + "/live", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
		endpoints.MapHealthChecks(PathPrefix + "/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains(ReadyTag) }).AllowAnonymous();
		return endpoints;
	}

	private sealed class ReadinessHealthCheck(IDependencyHealth health) : IHealthCheck
	{
		public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
			Task.FromResult(health.IsReady ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy());
	}
}
