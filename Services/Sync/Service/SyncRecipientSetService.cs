using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Database.Context;
using Database.Entities.Sync;
using Microsoft.EntityFrameworkCore;
using Services.Membership.Interface;
using Services.Membership.Models;
using Services.Sessions;
using Services.Sync.Contracts;
using Services.Sync.Interface;
using Services.Sync.Models;
using static Services.Sync.Service.SyncWire;

namespace Services.Sync.Service;

/// <summary>See <see cref="ISyncRecipientSetService"/>.</summary>
public sealed class SyncRecipientSetService(AppDbContext db, IChatAccessAuthority authority, SyncProjection projection)
	: ISyncRecipientSetService
{
	private static readonly JsonSerializerOptions SyncJson = SyncProtocol.CreateJsonOptions();

	public async Task<SyncResult<MessageRecipientSet>> ReadAsync(
		ClaimsPrincipal caller, RecipientSetQuery query, CancellationToken ct = default)
	{
		if (query?.Scope is null || query.MessageId is null)
		{
			return SyncResult<MessageRecipientSet>.Fail(SyncErrorCode.InvalidRequest);
		}

		if (query.ProtocolVersion != SyncProtocol.Version)
		{
			return SyncResult<MessageRecipientSet>.Fail(SyncErrorCode.UnsupportedVersion);
		}

		MembershipScope scope = query.Scope;
		if (!RestrictedAsciiId.IsValid(query.MessageId)
			|| !RestrictedAsciiId.IsValid(scope.MembershipId)
			|| !SyncProtocol.IsSequence(scope.RightsVersion)
			|| !int.TryParse(scope.ChatId, NumberStyles.None, CultureInfo.InvariantCulture, out int legacyChatId))
		{
			return SyncResult<MessageRecipientSet>.Fail(SyncErrorCode.InvalidRequest);
		}

		SyncCallerIdentity? identity = await SyncCallerIdentity.ResolveAsync(db, caller, ct);
		if (identity is null || !await db.SyncAccounts.AsNoTracking()
				.AnyAsync(a => a.Id == identity.AccountContextId && a.EndedAtUtc == null, ct))
		{
			return SyncResult<MessageRecipientSet>.Fail(SyncErrorCode.SessionExpired);
		}

		SyncMembershipEntity? stint = await db.SyncMemberships.AsNoTracking()
			.FirstOrDefaultAsync(m => m.Id == scope.MembershipId
				&& m.ChatId == scope.ChatId
				&& m.AccountId == identity.AccountContextId, ct);
		SyncMessageEntity? message = stint is null ? null : await db.SyncMessages.AsNoTracking()
			.FirstOrDefaultAsync(m => m.Id == query.MessageId
				&& m.ChatId == scope.ChatId
				&& m.SenderAccountId == identity.AccountContextId, ct);
		if (stint is null || message is null)
		{
			return SyncResult<MessageRecipientSet>.Fail(SyncErrorCode.InvalidRequest);
		}

		ChatAccess access = await authority.GetAsync(caller, legacyChatId, ct);
		if (!access.CanRead || !string.Equals(scope.RightsVersion, Seq(stint.RightsVersion), StringComparison.Ordinal))
		{
			return SyncResult<MessageRecipientSet>.Fail(SyncErrorCode.RightsChanged);
		}

		// Live delivery picks the author's scope for this message by the same rule.
		MessageSequenceRange? range = access.RangeAt(message.MessageSequence);
		if (!string.Equals(range?.MembershipId, stint.Id, StringComparison.Ordinal))
		{
			return SyncResult<MessageRecipientSet>.Fail(SyncErrorCode.InvalidRequest);
		}

		SyncScopeContext context = new(
			stint.ChatId, stint.Id, stint.RightsVersion, message.ChangeSequence, range!.IsFrozen, stint.Id);
		IReadOnlyDictionary<string, IReadOnlyList<string>> sets = await projection.RecipientSetsAsync(context, [message], ct);

		MessageRecipientSet answer = new(message.Id, sets.GetValueOrDefault(message.Id) ?? []);
		return JsonSerializer.SerializeToUtf8Bytes(answer, SyncJson).Length > SyncProtocol.MaxPageBytes
			? SyncResult<MessageRecipientSet>.Fail(SyncErrorCode.Unavailable)
			: SyncResult<MessageRecipientSet>.Ok(answer);
	}
}
