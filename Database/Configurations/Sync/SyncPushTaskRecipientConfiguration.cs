using Database.Entities.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Database.Configurations.Sync;

internal class SyncPushTaskRecipientConfiguration : IEntityTypeConfiguration<SyncPushTaskRecipientEntity>
{
	public void Configure(EntityTypeBuilder<SyncPushTaskRecipientEntity> builder)
	{
		builder.ToTable("SyncPushTaskRecipients", tb =>
			tb.HasCheckConstraint("CK_SyncPushTaskRecipients_OutcomeRequiresDecision", "(\"Outcome\" IS NULL) = (\"DecidedAtUtc\" IS NULL)"));

		builder.HasKey(e => new { e.TaskId, e.RecipientUserId });
		builder.Property(e => e.Outcome).HasConversion<int?>();

		builder
			.HasOne(e => e.Task)
			.WithMany(t => t.Recipients)
			.HasForeignKey(e => e.TaskId)
			.HasConstraintName("FK_SyncPushTaskRecipients_TaskId_SyncPushTasks")
			.OnDelete(DeleteBehavior.Restrict);
	}
}
