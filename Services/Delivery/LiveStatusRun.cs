namespace Services.Delivery;

/// <summary>
/// Which marks of one transaction get their own live event. One send or share can mark a whole history;
/// past the limit only the last mark is live, and the gap in front of it makes a device read the rest in
/// HTTP pages.
/// </summary>
internal static class LiveStatusRun
{
	public const int MaxLive = 25;

	public static bool IsLive(int index, int count) => count <= MaxLive || index == count - 1;
}
