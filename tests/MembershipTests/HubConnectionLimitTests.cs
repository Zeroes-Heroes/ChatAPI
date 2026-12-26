using System.Net.WebSockets;
using System.Text;
using Database.Context;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace MembershipTests;

/// <summary>docs/replicas-rollout.md "Connection limits", over the production registrations.</summary>
[Collection(DatabaseCollection.Name)]
public class HubConnectionLimitTests(DatabaseFixture fixture)
{
	[Fact]
	public async Task AHubHandshakeThatArrivesAfterA26SecondRoundTrip_IsStillAnswered()
	{
		MembershipTestContext context = new(fixture);
		using AppDbContext db = context.CreateContext();
		TestMember member = await context.CreateMemberAsync(db);
		await using WebApplication app = await TestReplica.StartAsync(fixture, context.Clock, member.Principal);

		using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(40));
		using ClientWebSocket socket = new();
		await socket.ConnectAsync(new Uri(app.Urls.Single().Replace("http://", "ws://") + "/chatHub"), timeout.Token);
		await Task.Delay(TimeSpan.FromSeconds(26), timeout.Token);
		await socket.SendAsync(
			Encoding.UTF8.GetBytes("""{"protocol":"json","version":1}""" + "\u001e"), WebSocketMessageType.Text, true, timeout.Token);

		byte[] buffer = new byte[4096];
		WebSocketReceiveResult answer = await socket.ReceiveAsync(buffer, timeout.Token);
		Assert.Equal("{}\u001e", Encoding.UTF8.GetString(buffer, 0, answer.Count));
	}
}
