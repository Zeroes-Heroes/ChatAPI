using Microsoft.AspNetCore.SignalR;
using Services.Sessions.Interface;
using Services.Sessions.Models;

namespace Services.Hubs.Filters;

public sealed class SessionGuardHubFilter(ISessionTrustChecker trustChecker) : IHubFilter
{
	public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext invocationContext, Func<HubInvocationContext, ValueTask<object?>> next)
	{
		TrustCheckResult result = await trustChecker.CheckAsync(invocationContext.Context.User, invocationContext.Context.ConnectionAborted);
		if (!result.IsTrusted)
		{
			invocationContext.Context.Abort();
			throw new HubException("Session is not currently trusted.");
		}

		return await next(invocationContext);
	}

	public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
	{
		TrustCheckResult result = await trustChecker.CheckAsync(context.Context.User, context.Context.ConnectionAborted);
		if (!result.IsTrusted)
		{
			context.Context.Abort();
			return;
		}

		await next(context);
	}
}
