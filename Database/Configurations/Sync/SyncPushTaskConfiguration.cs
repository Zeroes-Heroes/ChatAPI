using Database.Entities.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Database.Configurations.Sync;

internal class SyncPushTaskConfiguration : IEntityTypeConfiguration<SyncPushTaskEntity>
{
	public void Configure(EntityTypeBuilder<SyncPushTaskEntity> builder)
	{
		builder.ToTable("SyncPushTasks");

		builder.HasKey(e => e.Id);
		builder.Property(e => e.Id).UseIdentityAlwaysColumn();

		builder.Property(e => e.Kind).IsRequired().HasConversion<int>();
		builder.Property(e => e.Status).IsRequired().HasConversion<int>();
		builder.Property(e => e.SubjectUserId).IsRequired();
		builder.Property(e => e.SyncMessageId).HasMaxLength(100);
		builder.Property(e => e.LeaseOwner).HasMaxLength(100);
		builder.Property(e => e.LastError).HasMaxLength(500);
		builder.Property(e => e.CreatedAtUtc).IsRequired();
		builder.Property(e => e.DueAtUtc).IsRequired();

		builder.HasIndex(e => new { e.Status, e.DueAtUtc, e.Id });

		// One push per message, whichever path wrote it.
		builder.HasIndex(e => e.SyncMessageId).IsUnique().HasFilter("\"SyncMessageId\" IS NOT NULL");
		builder.HasIndex(e => e.LegacyMessageId).IsUnique().HasFilter("\"LegacyMessageId\" IS NOT NULL");
	}
}
