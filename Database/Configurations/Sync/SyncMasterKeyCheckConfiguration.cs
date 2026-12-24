using Database.Entities.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Database.Configurations.Sync;

internal class SyncMasterKeyCheckConfiguration : IEntityTypeConfiguration<SyncMasterKeyCheckEntity>
{
	public void Configure(EntityTypeBuilder<SyncMasterKeyCheckEntity> builder)
	{
		builder.ToTable("SyncMasterKeyChecks");

		builder.HasKey(e => e.Version);
		builder.Property(e => e.Version).HasMaxLength(50);
		builder.Property(e => e.Ciphertext).IsRequired();
		builder.Property(e => e.Nonce).IsRequired();
		builder.Property(e => e.Tag).IsRequired();
		builder.Property(e => e.CreatedAtUtc).IsRequired();
	}
}
