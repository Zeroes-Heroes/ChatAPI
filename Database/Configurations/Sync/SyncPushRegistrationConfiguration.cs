using Database.Entities.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Database.Configurations.Sync;

internal class SyncPushRegistrationConfiguration : IEntityTypeConfiguration<SyncPushRegistrationEntity>
{
	public void Configure(EntityTypeBuilder<SyncPushRegistrationEntity> builder)
	{
		builder.ToTable("SyncPushRegistrations", tb =>
			tb.HasCheckConstraint("CK_SyncPushRegistrations_EndedNotBeforeCreated", "\"EndedAtUtc\" IS NULL OR \"EndedAtUtc\" >= \"CreatedAtUtc\""));

		builder.HasKey(e => e.DeviceRegistrationId);
		builder.Property(e => e.DeviceRegistrationId).HasMaxLength(100);
		builder.Property(e => e.Platform).IsRequired().HasConversion<int>();
		builder.Property(e => e.Token).IsRequired().HasMaxLength(512);
		builder.Property(e => e.NotificationsEnabled).IsRequired();
		builder.Property(e => e.CreatedAtUtc).IsRequired();
		builder.Property(e => e.UpdatedAtUtc).IsRequired();

		// A provider token addresses one app installation, so at most one active binding may hold it.
		builder
			.HasIndex(e => e.Token)
			.IsUnique()
			.HasFilter("\"EndedAtUtc\" IS NULL")
			.HasDatabaseName("IX_SyncPushRegistrations_Token_Active");

		builder
			.HasOne(e => e.DeviceRegistration)
			.WithOne()
			.HasForeignKey<SyncPushRegistrationEntity>(e => e.DeviceRegistrationId)
			.HasConstraintName("FK_SyncPushRegistrations_DeviceRegistrationId_SyncDeviceRegistrations")
			.OnDelete(DeleteBehavior.Restrict);
	}
}
