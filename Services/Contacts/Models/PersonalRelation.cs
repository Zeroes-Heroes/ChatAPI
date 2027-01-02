namespace Services.Contacts.Models;

public readonly record struct PersonalBlockPair(bool ViewerBlockedSubject, bool SubjectBlockedViewer)
{
	public static readonly PersonalBlockPair None = new(false, false);

	/// <summary>No new personal correspondence may be created while either side holds a block.</summary>
	public bool AnyBlock => ViewerBlockedSubject || SubjectBlockedViewer;
}

public sealed record ProfileIdentity(int UserId, bool IsKnown, string Name, string Phone)
{
	/// <summary>The exact text every output uses for a person the viewer has no relation with.</summary>
	public const string UnknownName = "unknown";

	public static ProfileIdentity Unknown(int userId) => new(userId, false, UnknownName, string.Empty);

	public static ProfileIdentity Known(int userId, string name, string phone) => new(userId, true, name, phone);
}
