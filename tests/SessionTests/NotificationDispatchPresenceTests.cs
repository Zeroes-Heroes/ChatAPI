using System.Reflection;
using Database.Entities;
using Database.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Services.Contacts.Interface;
using Services.Contacts.Models;
using Services.NotificationDispatch.Interface;
using Services.NotificationDispatch.Models;
using Services.NotificationDispatch.Service;
using Services.Presence.Models;
using Services.Repositories.DeviceNotificationConfig.Interface;
using Services.Repositories.User.Interface;
using Xunit;

namespace SessionTests;

public class NotificationDispatchPresenceTests
{
	private sealed class FakeDeviceRepository : IDeviceNotificationConfigRepository
	{
		public readonly List<int> Queried = [];

		private static DeviceData Device(int userId) => new() { OS = OperatingSystemType.ios, Token = $"token-{userId}", IsNotificationEnabled = true };

		public Task<List<DeviceData>> FetchEnabledUserDeviceDataById(int userId)
		{
			Queried.Add(userId);
			return Task.FromResult<List<DeviceData>>([Device(userId)]);
		}

		public Task<List<DeviceData>> FetchEnabledUsersDevicesDataByIds(int[] userId)
		{
			Queried.AddRange(userId);
			return Task.FromResult<List<DeviceData>>([.. userId.Select(Device)]);
		}

		public void AddDeviceData(DeviceNotificationConfigEntity notificationEntity) => throw new NotSupportedException();
		public Task<bool> UpdateDeviceData(int userId, string deviceId, bool isNotificationEnabled) => throw new NotSupportedException();
		public Task<bool> DoesTokenExistForUser(string deviceToken, int userId) => throw new NotSupportedException();
		public Task<bool> IsUserDeviceNotificationEnabled(string deviceId, int userId) => throw new NotSupportedException();
		public Task SaveChangesAsync() => throw new NotSupportedException();
	}

	private sealed class RecordingAppleService : IAppleService
	{
		public readonly List<string> Tokens = [];

		public Task SendPushNotification(string deviceToken, AppleNotificationPayload payload)
		{
			Tokens.Add(deviceToken);
			return Task.CompletedTask;
		}
	}

	private sealed class StrangerProfiles : IProfileVisibility
	{
		public Task<IReadOnlyDictionary<int, ProfileIdentity>> ResolveAsync(int viewerLegacyUserId, IReadOnlyCollection<int> subjectLegacyUserIds, CancellationToken ct = default) =>
			Task.FromResult<IReadOnlyDictionary<int, ProfileIdentity>>(subjectLegacyUserIds.ToDictionary(id => id, ProfileIdentity.Unknown));

		public Task<ProfileIdentity> ResolveAsync(int viewerLegacyUserId, int subjectLegacyUserId, CancellationToken ct = default) =>
			Task.FromResult(ProfileIdentity.Unknown(subjectLegacyUserId));

		public Task<IReadOnlySet<int>> ViewersWhoKnowAsync(int subjectLegacyUserId, IReadOnlyCollection<int> viewerLegacyUserIds, CancellationToken ct = default) =>
			Task.FromResult<IReadOnlySet<int>>(new HashSet<int>());
	}

	public class UnusedProxy : DispatchProxy
	{
		protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
			throw new NotSupportedException($"{targetMethod?.Name} is not used by these tests.");
	}

	private readonly FakePresenceService _presence = new();
	private readonly FakeDeviceRepository _devices = new();
	private readonly RecordingAppleService _apple = new();

	private NotificationDispatchService Dispatch() => new(
		_devices, DispatchProxy.Create<IUserRepository, UnusedProxy>(), _apple, _presence, new StrangerProfiles(),
		NullLogger<NotificationDispatchService>.Instance);

	[Fact]
	public async Task NotificationForNewMessage_SendsOnlyToOfflineRecipients_NeverToOnlineOrUnavailableOnes()
	{
		_presence.States[1] = PresenceState.Online;
		_presence.States[2] = PresenceState.Offline;
		_presence.States[3] = PresenceState.Unavailable;

		await Dispatch().NotificationForNewMessage([1, 2, 3], 9, "hello", 42);

		Assert.Equal([2], _devices.Queried);
		Assert.Equal(["token-2"], _apple.Tokens);
	}

	[Fact]
	public async Task NotificationForNewMessage_SkipsTheSender()
	{
		await Dispatch().NotificationForNewMessage([9, 2], 9, "hello", 42);

		Assert.Equal(["token-2"], _apple.Tokens);
	}

	[Theory]
	[InlineData(PresenceState.Online, false)]
	[InlineData(PresenceState.Unavailable, false)]
	[InlineData(PresenceState.Offline, true)]
	public async Task SingleRecipientPush_IsSentOnlyWhenTheRecipientIsOffline(PresenceState state, bool sent)
	{
		_presence.States[5] = state;

		await Dispatch().NotificationForNewFriendshipRequest(5, "someone");

		string[] expectedTokens = sent ? ["token-5"] : [];
		int[] expectedQueried = sent ? [5] : [];
		Assert.Equal(expectedTokens, _apple.Tokens);
		Assert.Equal(expectedQueried, _devices.Queried);
	}
}
