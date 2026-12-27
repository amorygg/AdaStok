using System.Text.Json;
using AdaStok.Infrastructure.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace AdaStok.Infrastructure.Tenancy;

/// <summary>
/// Business data. Every table carries the business ID in its key and a forced row policy.
/// Open it through <see cref="TenantGate"/>, which sets the business for one transaction.
/// </summary>
public sealed class TenantDb(DbContextOptions<TenantDb> options) : DbContext(options)
{
    public const string Schema = "adastok";

    public DbSet<Business> Businesses => Set<Business>();
    public DbSet<Membership> Memberships => Set<Membership>();
    public DbSet<Site> Sites => Set<Site>();
    public DbSet<Role> Roles => Set<Role>();
    public DbSet<Assignment> Assignments => Set<Assignment>();
    public DbSet<Invitation> Invitations => Set<Invitation>();
    public DbSet<SettingsVersion> SettingsVersions => Set<SettingsVersion>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasDefaultSchema(Schema);

        model.Entity<Business>(b =>
        {
            b.ToTable("businesses", t => t.HasCheckConstraint("status_known", "status IN ('setup','active','suspended','closed')"));
            b.HasKey(x => x.TenantId);
            b.Property(x => x.TenantId).ValueGeneratedNever();
            b.Property(x => x.DisplayName).HasMaxLength(100);
            b.Property(x => x.Status).HasConversion(v => SnakeCase.Of(v.ToString()), v => Enum.Parse<BusinessStatus>(v, true)).HasMaxLength(20);
        });
        model.Entity<Membership>(b =>
        {
            Owned(b, "memberships");
            b.HasIndex(x => new { x.TenantId, x.IdentityUserId }).IsUnique();
            b.HasIndex(x => x.IdentityUserId);
            b.Property(x => x.DisplayName).HasMaxLength(100);
            b.Property(x => x.Email).HasMaxLength(256);
        });
        model.Entity<Site>(b =>
        {
            // The plan calls this table branches. Site is the word staff see on screen.
            Owned(b, "branches");
            b.ToTable(t => t.HasCheckConstraint("code_format", "code ~ '^[A-Z0-9-]{1,12}$'"));
            b.HasIndex(x => new { x.TenantId, x.Code }).IsUnique();
            b.Property(x => x.Code).HasMaxLength(12);
            b.Property(x => x.Name).HasMaxLength(100);
        });
        model.Entity<Role>(b =>
        {
            Owned(b, "roles");
            b.HasIndex(x => new { x.TenantId, x.Key }).IsUnique();
            b.Property(x => x.Key).HasMaxLength(40);
            b.HasMany(x => x.Permissions).WithOne().HasForeignKey(x => new { x.TenantId, x.RoleId }).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<RolePermission>(b =>
        {
            b.ToTable("role_permissions");
            b.HasKey(x => new { x.TenantId, x.RoleId, x.Permission });
            b.Property(x => x.Permission).HasMaxLength(60);
        });
        model.Entity<Assignment>(b =>
        {
            Owned(b, "assignments");
            b.HasOne(x => x.Member).WithMany().HasForeignKey(x => new { x.TenantId, x.MemberId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Role).WithMany().HasForeignKey(x => new { x.TenantId, x.RoleId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Site>().WithMany().HasForeignKey(x => new { x.TenantId, x.SiteId }).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.TenantId, x.MemberId, x.RoleId, x.SiteId }).IsUnique()
                .AreNullsDistinct(false).HasFilter("ends_at IS NULL").HasDatabaseName("one_open_assignment");
        });
        model.Entity<Invitation>(b =>
        {
            Owned(b, "invitations");
            b.Property(x => x.NormalizedEmail).HasMaxLength(256);
            b.HasOne(x => x.Role).WithMany().HasForeignKey(x => new { x.TenantId, x.RoleId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Site>().WithMany().HasForeignKey(x => new { x.TenantId, x.SiteId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Membership>().WithMany().HasForeignKey(x => new { x.TenantId, x.InvitedBy }).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.TenantId, x.SecretHash }).IsUnique();
            b.HasIndex(x => new { x.TenantId, x.NormalizedEmail, x.RoleId, x.SiteId }).IsUnique()
                .AreNullsDistinct(false).HasFilter("accepted_at IS NULL AND revoked_at IS NULL").HasDatabaseName("one_open_invitation");
        });
        model.Entity<SettingsVersion>(b =>
        {
            b.ToTable("settings_versions", t => t.HasCheckConstraint("revision_positive", "revision > 0"));
            b.HasKey(x => new { x.TenantId, x.Revision });
            b.Property(x => x.Revision).ValueGeneratedNever();
            b.Property(x => x.Currency).HasMaxLength(3);
            b.HasOne<Business>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Actor).WithMany().HasForeignKey(x => new { x.TenantId, x.ActorId }).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<AuditEvent>(b =>
        {
            b.ToTable("audit_events");
            b.HasKey(x => new { x.TenantId, x.Id });
            b.Property(x => x.Id).UseIdentityAlwaysColumn();
            b.Property(x => x.RecordedAt).HasDefaultValueSql("clock_timestamp()");
            b.Property(x => x.Details).HasColumnType("jsonb").HasConversion(
                v => JsonSerializer.Serialize(v, JsonSerializerOptions.Default),
                v => JsonSerializer.Deserialize<Dictionary<string, string>>(v, JsonSerializerOptions.Default)!,
                new ValueComparer<Dictionary<string, string>>((a, c) => ReferenceEquals(a, c), v => v.Count, v => v));
            b.HasOne<Business>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Actor).WithMany().HasForeignKey(x => new { x.TenantId, x.ActorId }).OnDelete(DeleteBehavior.Restrict);
        });
        SnakeCase.NameColumns(model);
    }

    private static void Owned<T>(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<T> entity, string table) where T : TenantRow
    {
        entity.ToTable(table);
        entity.HasKey("TenantId", "Id");
        entity.Property<Guid>("Id").ValueGeneratedNever();
        entity.HasOne<Business>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}
