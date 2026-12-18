using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RetailFlow.Infrastructure.Persistence.Entities;

namespace RetailFlow.Infrastructure.Persistence.Configurations;

internal sealed class UserAccountConfiguration : IEntityTypeConfiguration<UserAccount>
{
    public void Configure(EntityTypeBuilder<UserAccount> builder)
    {
        builder.ToTable("users", table =>
        {
            table.HasCheckConstraint("ck_users_identity_issuer", "identity_issuer ~ '[^[:space:]]'");
            table.HasCheckConstraint("ck_users_identity_subject", "identity_subject ~ '[^[:space:]]'");
            table.HasCheckConstraint("ck_users_disabled_at", "disabled_at IS NULL OR disabled_at >= created_at");
        });
        builder.HasKey(user => user.Id).HasName("pk_users");
        builder.HasAlternateKey(user => new { user.IdentityIssuer, user.IdentitySubject }).HasName("uq_users_identity");

        builder.Property(user => user.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(user => user.IdentityIssuer).HasColumnName("identity_issuer").HasMaxLength(UserAccount.MaxIssuerLength).UseCollation("C");
        builder.Property(user => user.IdentitySubject).HasColumnName("identity_subject").HasMaxLength(UserAccount.MaxSubjectLength).UseCollation("C");
        builder.Property(user => user.IsAdmin).HasColumnName("is_admin");
        builder.Property(user => user.CreatedAt).HasColumnName("created_at").HasColumnType("timestamp with time zone");
        builder.Property(user => user.DisabledAt).HasColumnName("disabled_at").HasColumnType("timestamp with time zone");
        builder.HasIndex(user => new { user.CreatedAt, user.Id }).IsDescending(true, true).HasDatabaseName("ix_users_created_history");
    }
}
