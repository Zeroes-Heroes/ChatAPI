using System.Globalization;
using Services.Delivery.Models;

namespace Services.Sync.Service;

internal static class SyncEventId
{
	public static string Message(string chatId, long changeSequence) =>
		DeliveryEventId.ForChatChange(chatId, changeSequence);

	public static string RecipientState(string chatId, string messageId, string accountId, string version) =>
		$"{chatId}:recipientState:{messageId}:{accountId}:{version}";

	public static string DeviceState(string chatId, string messageId, string localInstanceId, string version) =>
		$"{chatId}:deviceState:{messageId}:{localInstanceId}:{version}";

	public static string Unread(string chatId, string membershipId, string version) =>
		$"{chatId}:unread:{membershipId}:{version}";

	public static string Membership(string chatId, string membershipId, string rightsVersion) =>
		$"{chatId}:membership:{membershipId}:{rightsVersion}";

	/// <summary>A stint has at most one Added and one end event, so the stint and the kind name it for good - no position needed.</summary>
	public static string MembershipEvent(string chatId, string membershipId, string kind) =>
		$"{chatId}:membershipEvent:{membershipId}:{kind}";

	public static string Chat(string chatId, long version) =>
		$"catalog:{chatId}:{version.ToString(CultureInfo.InvariantCulture)}";
}
