using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Services.Extensions;
using Services.Sessions.Authorization;
using Turbo.Controllers.Chat.Controller;
using Turbo.Controllers.Operations.Controller;
using Turbo.Controllers.Operations.Filters;
using Turbo.Controllers.Sync.Controller;
using Xunit;

namespace MembershipTests;

public class ControllerAuthorizationMetadataTests
{
	private static IAuthorizationPolicyProvider PolicyProvider()
	{
		IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
		{
			["TokenIssuer"] = "test-issuer",
			["TokenAudience"] = "test-audience",
			["TokenSigningKey"] = new string('k', 64),
		}).Build();

		ServiceCollection services = new();
		services.AddLogging();
		services.AddSingleton(configuration);
		// The REAL policy configuration this app runs with - not a hand-written copy of it.
		services.AddAuthenticationConfigured(configuration);
		return services.BuildServiceProvider().GetRequiredService<IAuthorizationPolicyProvider>();
	}

	private static async Task<AuthorizationPolicy> EffectivePolicyAsync(string actionName)
	{
		MethodInfo action = typeof(ChatController).GetMethod(actionName)
			?? throw new InvalidOperationException($"ChatController.{actionName} not found.");
		IReadOnlyList<IAuthorizeData> data =
		[
			.. typeof(ChatController).GetCustomAttributes<AuthorizeAttribute>(inherit: true),
			.. action.GetCustomAttributes<AuthorizeAttribute>(inherit: true),
		];

		return await AuthorizationPolicy.CombineAsync(PolicyProvider(), data)
			?? throw new InvalidOperationException("No policy applies to this action.");
	}

	public static TheoryData<string> ChatActions() =>
	[
		nameof(ChatController.CreateChat),
		nameof(ChatController.GetChats),
		nameof(ChatController.AddMembers),
		nameof(ChatController.RemoveMember),
		nameof(ChatController.Leave),
		nameof(ChatController.GetHistory),
		nameof(ChatController.ConfirmHistoryStored),
	];

	[Theory]
	[MemberData(nameof(ChatActions))]
	public async Task ChatEndpoints_RequireTheCurrentlyTrustedAppSessionRequirement(string actionName)
	{
		AuthorizationPolicy policy = await EffectivePolicyAsync(actionName);

		Assert.Contains(policy.Requirements, requirement => requirement is AppSessionRequirement);
		Assert.DoesNotContain(policy.Requirements, requirement => requirement is BootstrapRequirement);
	}

	[Theory]
	[MemberData(nameof(ChatActions))]
	public void ChatEndpoints_AreNeverAnonymous(string actionName)
	{
		MethodInfo action = typeof(ChatController).GetMethod(actionName)!;

		Assert.Empty(action.GetCustomAttributes<AllowAnonymousAttribute>(inherit: true));
		Assert.Empty(typeof(ChatController).GetCustomAttributes<AllowAnonymousAttribute>(inherit: true));
	}

	public static TheoryData<string> SyncActions() =>
	[
		nameof(SyncController.Catalog),
		nameof(SyncController.History),
		nameof(SyncController.Delta),
		nameof(SyncController.Profiles),
		nameof(SyncController.Recipients),
	];

	[Theory]
	[MemberData(nameof(SyncActions))]
	public async Task SyncEndpoints_RequireTheCurrentlyTrustedAppSessionRequirement(string actionName)
	{
		MethodInfo action = typeof(SyncController).GetMethod(actionName)
			?? throw new InvalidOperationException($"SyncController.{actionName} not found.");
		IReadOnlyList<IAuthorizeData> data =
		[
			.. typeof(SyncController).GetCustomAttributes<AuthorizeAttribute>(inherit: true),
			.. action.GetCustomAttributes<AuthorizeAttribute>(inherit: true),
		];

		AuthorizationPolicy policy = await AuthorizationPolicy.CombineAsync(PolicyProvider(), data)
			?? throw new InvalidOperationException("No policy applies to this action.");

		Assert.Contains(policy.Requirements, requirement => requirement is AppSessionRequirement);
		Assert.DoesNotContain(policy.Requirements, requirement => requirement is BootstrapRequirement);
		Assert.Empty(action.GetCustomAttributes<AllowAnonymousAttribute>(inherit: true));
		Assert.Empty(typeof(SyncController).GetCustomAttributes<AllowAnonymousAttribute>(inherit: true));
	}

	public static TheoryData<string> OperationsActions() =>
	[
		nameof(OperationsController.Connections),
		nameof(OperationsController.Drain),
		nameof(OperationsController.Rebalance),
		nameof(OperationsController.ReleaseOutbox),
		nameof(OperationsController.ReleasePush),
		nameof(OperationsController.RewrapKeys),
	];

	[Theory]
	[MemberData(nameof(OperationsActions))]
	public void OperationsEndpoints_AreAnonymousButRequireTheOperationsSecret(string actionName)
	{
		MethodInfo action = typeof(OperationsController).GetMethod(actionName)
			?? throw new InvalidOperationException($"OperationsController.{actionName} not found.");

		Assert.NotEmpty(typeof(OperationsController).GetCustomAttributes<AllowAnonymousAttribute>(inherit: true));
		Assert.NotEmpty(typeof(OperationsController).GetCustomAttributes<OperationsSecretAttribute>(inherit: true));
		Assert.Empty(action.GetCustomAttributes<AuthorizeAttribute>(inherit: true));
	}
}
