using Database.Entities.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Database.Configurations.Sync;

internal class SyncMessageKeyConfiguration : IEntityTypeConfiguration<SyncMessageKeyEntity>
{
	public void Configure(EntityTypeBuilder<SyncMessageKeyEntity> builder)
	{
		builder.ToTable("SyncMessageKeys");

		builder.HasKey(e => e.MessageId);
		builder.Property(e => e.MessageId).HasMaxLength(100);
		builder.Property(e => e.ChatId).HasMaxLength(100).IsRequired();
		builder.Property(e => e.FormatVersion).HasMaxLength(20).IsRequired();
		builder.Property(e => e.Purpose).HasMaxLength(50).IsRequired();
		builder.Property(e => e.KeyVersion).HasMaxLength(50).IsRequired();

		builder.Property(e => e.ProtectedKey).IsRequired();
		builder.Property(e => e.Nonce).IsRequired();
		builder.Property(e => e.Tag).IsRequired();
		builder.Property(e => e.CreatedAtUtc).IsRequired();

		builder.HasIndex(e => new { e.ChatId, e.MessageId }).IsUnique().HasDatabaseName("IX_SyncMessageKeys_ChatId_MessageId");

		builder
			.HasOne(e => e.Message)
			.WithOne(e => e.Key)
			.HasForeignKey<SyncMessageKeyEntity>(e => new { e.ChatId, e.MessageId })
			.HasPrincipalKey<Database.Entities.Sync.SyncMessageEntity>(m => new { m.ChatId, m.Id })
			.HasConstraintName("FK_SyncMessageKeys_ChatId_MessageId_SyncMessages_ChatId_Id")
			.OnDelete(DeleteBehavior.Cascade);
	}
}
