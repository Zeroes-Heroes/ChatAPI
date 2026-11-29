using Database.Entities.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Database.Configurations.Sync;

internal class SyncClockSampleConfiguration : IEntityTypeConfiguration<SyncClockSampleEntity>
{
    public void Configure(EntityTypeBuilder<SyncClockSampleEntity> builder)
    {
        builder.ToTable("SyncClockSamples", tb =>
            // The two server instants come from one clock, in this order. A row that reversed them could
            // only be produced by a backwards step of the server clock, and the issuing service refuses
            // exactly that case rather than minting evidence whose own interval is inverted.
            tb.HasCheckConstraint("CK_SyncClockSamples_ServerOrder", "\"ServerSentAtUtc\" >= \"ServerReceivedAtUtc\""));

        // The server-issued sample id IS the key: a probe answer names one row, and the device can only
        // ever cite a row that this server wrote for it.
        builder.HasKey(e => e.Id);

        builder.Property(e => e.Id).HasMaxLength(100);
        builder.Property(e => e.AccountId).IsRequired().HasMaxLength(100);
        builder.Property(e => e.DeviceRegistrationId).IsRequired().HasMaxLength(100);
        builder.Property(e => e.LocalInstanceId).IsRequired().HasMaxLength(100);
        // The PHYSICAL SignalR connection the probe was answered on, taken from the hub's own
        // Context.ConnectionId and never from the request body. The offline rule is "two probes from two
        // different transports", so this column is an authorization-grade fact, not diagnostics.
        builder.Property(e => e.ConnectionId).IsRequired().HasMaxLength(256);
        // Stored as claimed at issuance - that is what makes the sample a commitment the device cannot
        // revise later. The two server instants are the server's own.
        builder.Property(e => e.ClientSentAtUtc).IsRequired();
        builder.Property(e => e.ServerReceivedAtUtc).IsRequired();
        builder.Property(e => e.ServerSentAtUtc).IsRequired();

        // Composite: the registration must belong to the same account as the sample, so one account's
        // device can never launder another's clock. Restrict for the same reason every evidence row uses
        // it - a sample whose device is gone must not disappear from under an observation that cites it.
        builder.HasOne(e => e.DeviceRegistration).WithMany()
            .HasForeignKey(e => new { e.AccountId, e.DeviceRegistrationId })
            .HasPrincipalKey(d => new { d.AccountId, d.Id })
            .HasConstraintName("FK_SyncClockSamples_Account_Device")
            .OnDelete(DeleteBehavior.Restrict);

        // Composite: the SQLite copy must belong to that same registration. Binding is to
        // (account, registration, local instance) and deliberately NOT to a device session: a session
        // ends at every token refresh, while the interval a sample has to bracket spans refreshes,
        // reconnects and restarts.
        builder.HasOne(e => e.LocalInstance).WithMany()
            .HasForeignKey(e => new { e.DeviceRegistrationId, e.LocalInstanceId })
            .HasPrincipalKey(l => new { l.DeviceRegistrationId, l.Id })
            .HasConstraintName("FK_SyncClockSamples_Device_Instance")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
