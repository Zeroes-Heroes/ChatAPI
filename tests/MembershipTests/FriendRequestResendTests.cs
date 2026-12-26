using System.Net;
using Database.Context;
using Database.Entities;
using Database.Enums;
using Microsoft.EntityFrameworkCore;
using Services.Friendship.Models;
using Services.Utilities;
using Xunit;

namespace MembershipTests;

/// <summary>
/// Sending an ended request again by user id: the other party reads <c>unknown</c> by then, so the caller
/// has no phone to send it with.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class FriendRequestResendTests(DatabaseFixture fixture)
{
	[Fact]
	public async Task TheSenderOfARejectedRequest_SendsItAgain_AndTheRecipientCanAcceptIt()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		(TestMember sender, TestMember target) = await PairAsync(context, db, FriendshipStatus.Rejected);

		FriendshipDTO listed = Assert.Single(await context.Friendships(db).GetUserFriendships(sender.LegacyUserId, FriendshipStatus.Rejected, isInitiator: true));
		Assert.Equal(string.Empty, listed.Phone);

		Result<FriendshipDTO> resent = await context.Friendships(db).ResendFriendRequest(sender.LegacyUserId, listed.UserId, sender.Principal);

		Assert.True(resent.IsSuccess);
		Assert.Equal((target.LegacyUserId, (int)FriendshipStatus.Pending, true),
			(resent.Data.UserId, resent.Data.FriendshipStatus, resent.Data.IsInitiator));
		Assert.True((await context.Friendships(db).RespondToFriendRequest(
			sender.LegacyUserId, target.LegacyUserId, FriendshipStatus.Accepted, target.Principal)).IsSuccess);
	}

	[Fact]
	public async Task AnyoneWhoDidNotSendTheRequest_IsAnsweredLikeForAnUnknownId()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		(TestMember sender, TestMember target) = await PairAsync(context, db, FriendshipStatus.Rejected);
		TestMember neverMet = await context.CreateMemberAsync(db);

		Result<FriendshipDTO> unknownId = await context.Friendships(db).ResendFriendRequest(target.LegacyUserId, int.MaxValue, target.Principal);

		Assert.Equal((int)HttpStatusCode.NotFound, unknownId.StatusCode);
		Assert.Equal(unknownId, await context.Friendships(db).ResendFriendRequest(target.LegacyUserId, neverMet.LegacyUserId, target.Principal));
		Assert.Equal(unknownId, await context.Friendships(db).ResendFriendRequest(target.LegacyUserId, sender.LegacyUserId, target.Principal));
		Assert.Equal(FriendshipStatus.Rejected, await StatusAsync(db, sender, target));
	}

	[Theory]
	[InlineData(FriendshipStatus.Pending)]
	[InlineData(FriendshipStatus.Accepted)]
	public async Task ARequestThatHasNotEnded_IsNotSentAgain(FriendshipStatus status)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		(TestMember sender, TestMember target) = await PairAsync(context, db, status);

		Result<FriendshipDTO> resent = await context.Friendships(db).ResendFriendRequest(sender.LegacyUserId, target.LegacyUserId, sender.Principal);

		Assert.Equal((int)HttpStatusCode.Conflict, resent.StatusCode);
		Assert.Equal(status, await StatusAsync(db, sender, target));
	}

	[Fact]
	public async Task ABlockedSender_CannotSendItsRequestAgain()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		(TestMember sender, TestMember target) = await PairAsync(context, db, FriendshipStatus.Rejected);
		Assert.True((await context.PersonalRelations(db).BlockAsync(target.Principal, sender.LegacyUserId)).IsSuccess);

		Result<FriendshipDTO> resent = await context.Friendships(db).ResendFriendRequest(sender.LegacyUserId, target.LegacyUserId, sender.Principal);

		Assert.Equal((int)HttpStatusCode.Forbidden, resent.StatusCode);
		Assert.Equal(FriendshipStatus.Rejected, await StatusAsync(db, sender, target));
	}

	private static async Task<(TestMember Sender, TestMember Target)> PairAsync(MembershipTestContext context, AppDbContext db, FriendshipStatus status)
	{
		TestMember sender = await context.CreateMemberAsync(db);
		TestMember target = await context.CreateMemberAsync(db);
		db.Friendships.Add(new FriendshipEntity(sender.LegacyUserId, target.LegacyUserId) { Status = status });
		await db.SaveChangesAsync();
		return (sender, target);
	}

	private static async Task<FriendshipStatus> StatusAsync(AppDbContext db, TestMember sender, TestMember target) =>
		(await db.Friendships.AsNoTracking().SingleAsync(f =>
			f.SenderUserId == sender.LegacyUserId && f.TargetUserId == target.LegacyUserId)).Status;
}
