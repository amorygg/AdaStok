using System.Text.Json;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Database;
using AdaStok.Infrastructure.Imports;
using AdaStok.Infrastructure.Purchasing;
using AdaStok.Infrastructure.Stock;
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

    /// <summary>
    /// The business this context works for. The row policy in the database already hides every other business. Naming it
    /// in each query as well is a second safeguard, and it tells the planner how many rows to expect. Without that it
    /// takes a large business for an average one and chooses plans that are a hundred times slower.
    /// </summary>
    public Guid Bound { get; internal set; }

    public DbSet<Business> Businesses => Set<Business>();
    public DbSet<Membership> Memberships => Set<Membership>();
    public DbSet<Site> Sites => Set<Site>();
    public DbSet<Role> Roles => Set<Role>();
    public DbSet<Assignment> Assignments => Set<Assignment>();
    public DbSet<Invitation> Invitations => Set<Invitation>();
    public DbSet<SettingsVersion> SettingsVersions => Set<SettingsVersion>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<Sku> Skus => Set<Sku>();
    public DbSet<Pack> Packs => Set<Pack>();
    public DbSet<ItemCode> ItemCodes => Set<ItemCode>();
    public DbSet<FieldDefinition> FieldDefinitions => Set<FieldDefinition>();
    public DbSet<ImportJob> ImportJobs => Set<ImportJob>();
    public DbSet<ImportRow> ImportRows => Set<ImportRow>();
    public DbSet<OpeningPosition> OpeningPositions => Set<OpeningPosition>();
    public DbSet<Location> Locations => Set<Location>();
    public DbSet<Document> Documents => Set<Document>();
    public DbSet<DocumentLine> DocumentLines => Set<DocumentLine>();
    public DbSet<Posting> Postings => Set<Posting>();
    public DbSet<Movement> Movements => Set<Movement>();
    public DbSet<Balance> Balances => Set<Balance>();
    public DbSet<Hold> Holds => Set<Hold>();
    public DbSet<Exchange> Exchanges => Set<Exchange>();
    public DbSet<Freeze> Freezes => Set<Freeze>();
    public DbSet<PurchaseOrder> PurchaseOrders => Set<PurchaseOrder>();
    public DbSet<PurchaseLine> PurchaseLines => Set<PurchaseLine>();
    public DbSet<ReorderRule> ReorderRules => Set<ReorderRule>();
    public DbSet<StockAlert> StockAlerts => Set<StockAlert>();
    public DbSet<StockCount> StockCounts => Set<StockCount>();
    public DbSet<CountLine> CountLines => Set<CountLine>();
    public DbSet<CountAttempt> CountAttempts => Set<CountAttempt>();
    public DbSet<Supplier> Suppliers => Set<Supplier>();
    public DbSet<SlipClaim> SlipClaims => Set<SlipClaim>();
    public DbSet<CommandReceipt> CommandReceipts => Set<CommandReceipt>();
    public DbSet<LedgerMismatch> LedgerMismatches => Set<LedgerMismatch>();
    public DbSet<LedgerCheckup> LedgerCheckups => Set<LedgerCheckup>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasDefaultSchema(Schema);

        model.Entity<Business>(b =>
        {
            b.ToTable("businesses", t => t.HasCheckConstraint("status_known", "status IN ('setup','active','paused','suspended','closed')"));
            b.HasKey(x => x.TenantId);
            b.Property(x => x.TenantId).ValueGeneratedNever();
            b.Property(x => x.DisplayName).HasMaxLength(100);
            b.Property(x => x.Status).HasConversion(v => SnakeCase.Of(v.ToString()), v => Enum.Parse<BusinessStatus>(v, true)).HasMaxLength(20);
        });
        model.Entity<Membership>(b =>
        {
            Owned(b, "memberships");
            b.ToTable(t => t.HasCheckConstraint("person_or_app", "automatic = (identity_user_id IS NULL) AND NOT (automatic AND active)"));
            b.HasIndex(x => x.TenantId).IsUnique().HasFilter("automatic").HasDatabaseName("one_app_member");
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
            Json(b.Property(x => x.Details));
            b.HasOne<Business>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Actor).WithMany().HasForeignKey(x => new { x.TenantId, x.ActorId }).OnDelete(DeleteBehavior.Restrict);
        });
        ConfigureCatalog(model);
        ConfigureImports(model);
        ConfigureStock(model);
        ConfigurePurchasing(model);
        foreach (var row in model.Model.GetEntityTypes().Select(e => e.ClrType).Where(t => t.IsSubclassOf(typeof(TenantRow))).ToList())
            typeof(TenantDb).GetMethod(nameof(OnlyBound), System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.MakeGenericMethod(row).Invoke(this, [model]);
        SnakeCase.NameColumns(model);
    }

    private void OnlyBound<T>(ModelBuilder model) where T : TenantRow => model.Entity<T>().HasQueryFilter(row => row.TenantId == Bound);

    private static void ConfigureCatalog(ModelBuilder model)
    {
        model.Entity<Product>(b =>
        {
            Owned(b, "products");
            b.Property(x => x.Name).HasMaxLength(200);
            b.Property(x => x.Category).HasMaxLength(100);
        });
        model.Entity<Sku>(b =>
        {
            Owned(b, "skus");
            b.ToTable(t =>
            {
                t.HasCheckConstraint("code_clean", "code = btrim(code) AND code <> '' AND code_key = upper(code)");
                t.HasCheckConstraint("scale_range", "scale BETWEEN 0 AND 6");
                t.HasCheckConstraint("extras_are_named", "jsonb_typeof(extras) = 'object'");
            });
            Json(b.Property(x => x.Extras));
            b.Property(x => x.Code).HasMaxLength(60);
            b.Property(x => x.CodeKey).HasMaxLength(60);
            b.Property(x => x.BaseUnit).HasMaxLength(20);
            b.Property(x => x.OptionKey).HasMaxLength(400);
            Json(b.Property(x => x.Options));
            b.HasOne(x => x.Product).WithMany().HasForeignKey(x => new { x.TenantId, x.ProductId }).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.TenantId, x.CodeKey }).IsUnique().HasDatabaseName("one_sku_code");
            b.HasIndex(x => new { x.TenantId, x.ProductId, x.OptionKey }).IsUnique().HasFilter("active").HasDatabaseName("one_active_variant");
        });
        model.Entity<FieldDefinition>(b =>
        {
            Owned(b, "field_definitions");
            Named(b.Property(x => x.Type));
            b.ToTable(t =>
            {
                t.HasCheckConstraint("key_format", "key ~ '^[a-z0-9_]{1,40}$'");
                t.HasCheckConstraint("has_a_name", "coalesce(name_id, name_en) <> ''");
                t.HasCheckConstraint("choices_for_choice", "(type = 'choice') = (cardinality(choices) > 0)");
            });
            b.Property(x => x.Key).HasMaxLength(40);
            b.Property(x => x.NameId).HasMaxLength(60);
            b.Property(x => x.NameEn).HasMaxLength(60);
            b.HasIndex(x => new { x.TenantId, x.Key }).IsUnique();
        });
        model.Entity<Pack>(b =>
        {
            Owned(b, "packs");
            b.ToTable(t =>
            {
                t.HasCheckConstraint("factor_range", "factor > 0 AND factor < 100000000000000");
                t.HasCheckConstraint("entry_scale_range", "entry_scale BETWEEN 0 AND 6");
                t.HasCheckConstraint("base_is_one", "NOT is_base OR (factor = 1 AND retired_at IS NULL)");
            });
            b.Property(x => x.Label).HasMaxLength(40);
            b.Property(x => x.LabelKey).HasMaxLength(40);
            b.Property(x => x.Factor).HasPrecision(20, 6);
            b.HasOne(x => x.Sku).WithMany().HasForeignKey(x => new { x.TenantId, x.SkuId }).OnDelete(DeleteBehavior.Restrict);
            b.HasAlternateKey(x => new { x.TenantId, x.SkuId, x.Id });
            b.HasOne<Pack>().WithMany().HasForeignKey(x => new { x.TenantId, x.SkuId, x.ReplacesId }).HasPrincipalKey(x => new { x.TenantId, x.SkuId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.TenantId, x.SkuId, x.LabelKey }).IsUnique().HasFilter("retired_at IS NULL").HasDatabaseName("one_current_pack");
            b.HasIndex(x => new { x.TenantId, x.SkuId }).IsUnique().HasFilter("is_base").HasDatabaseName("one_base_pack");
        });
        model.Entity<ItemCode>(b =>
        {
            Owned(b, "item_codes");
            b.ToTable(t =>
            {
                t.HasCheckConstraint("code_clean", "code = btrim(code) AND code <> ''");
                t.HasCheckConstraint("origin_known", "origin IN ('internal','printed')");
            });
            b.Property(x => x.Code).HasMaxLength(64);
            b.Property(x => x.Origin).HasConversion(v => SnakeCase.Of(v.ToString()), v => Enum.Parse<CodeOrigin>(v, true)).HasMaxLength(20);
            // Points at the pack and its SKU together, so a code cannot name a pack of a different item.
            b.HasOne(x => x.Pack).WithMany().HasForeignKey(x => new { x.TenantId, x.SkuId, x.PackId }).HasPrincipalKey(x => new { x.TenantId, x.SkuId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            // A printed label may still be on a shelf after its code ends, so an internal code is never issued twice.
            // Both indexes cover the same columns. EF keeps them apart only when the name is part of the call.
            b.HasIndex(x => new { x.TenantId, x.Code }, "one_internal_code").IsUnique().HasFilter("origin = 'internal'");
            b.HasIndex(x => new { x.TenantId, x.PackId, x.Code }).IsUnique().HasFilter("ended_at IS NULL").HasDatabaseName("one_open_code");
            b.HasIndex(x => new { x.TenantId, x.Code }, "scan_lookup").HasFilter("ended_at IS NULL");
        });
    }

    private static void ConfigureImports(ModelBuilder model)
    {
        model.Entity<ImportJob>(b =>
        {
            Owned(b, "import_jobs");
            b.ToTable(t => t.HasCheckConstraint("state_known", "state IN ('mapping','review','saved','posted','discarded')"));
            b.Property(x => x.FileName).HasMaxLength(200);
            b.Property(x => x.SheetName).HasMaxLength(100);
            b.Property(x => x.Fingerprint).HasMaxLength(64);
            b.Property(x => x.State).HasConversion(v => SnakeCase.Of(v.ToString()), v => Enum.Parse<ImportState>(v, true)).HasMaxLength(20);
            b.Property(x => x.Mapping).HasColumnType("jsonb").HasConversion(
                v => JsonSerializer.Serialize(v, JsonSerializerOptions.Default), v => JsonSerializer.Deserialize<Core.Imports.ImportMapping>(v, JsonSerializerOptions.Default));
            Json(b.Property(x => x.SiteNames));
            b.HasOne(x => x.AssignedTo).WithMany().HasForeignKey(x => new { x.TenantId, x.AssignedToId }).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.TenantId, x.Number }).IsUnique();
            b.HasIndex(x => new { x.TenantId, x.Fingerprint }).IsUnique().HasFilter("state <> 'discarded'").HasDatabaseName("one_open_file");
        });
        model.Entity<ImportRow>(b =>
        {
            b.ToTable("import_rows", t => t.HasCheckConstraint("decision_has_reason", "NOT excluded OR note IS NOT NULL"));
            b.HasKey(x => new { x.TenantId, x.JobId, x.RowNo });
            b.Property(x => x.RowNo).ValueGeneratedNever();
            b.Property(x => x.Kinds).HasMaxLength(40);
            b.Property(x => x.Quantity).HasPrecision(20, 6);
            b.Property(x => x.Note).HasMaxLength(300);
            b.HasOne<ImportJob>().WithMany().HasForeignKey(x => new { x.TenantId, x.JobId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.DecidedBy).WithMany().HasForeignKey(x => new { x.TenantId, x.DecidedById }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Pack>().WithMany().HasForeignKey(x => new { x.TenantId, x.SkuId, x.PackId }).HasPrincipalKey(x => new { x.TenantId, x.SkuId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Site>().WithMany().HasForeignKey(x => new { x.TenantId, x.SiteId }).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<OpeningPosition>(b =>
        {
            Owned(b, "opening_positions");
            b.ToTable(t => t.HasCheckConstraint("quantity_range", "quantity >= 0 AND quantity < 100000000000000"));
            b.Property(x => x.Quantity).HasPrecision(20, 6);
            b.HasOne(x => x.Job).WithMany().HasForeignKey(x => new { x.TenantId, x.JobId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Sku>().WithMany().HasForeignKey(x => new { x.TenantId, x.SkuId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Site>().WithMany().HasForeignKey(x => new { x.TenantId, x.SiteId }).OnDelete(DeleteBehavior.Restrict);
            // Keyed by what was counted, not by the file, so an edited file can never add a second opening.
            b.HasIndex(x => new { x.TenantId, x.SkuId, x.SiteId }).IsUnique().HasFilter("released_at IS NULL").HasDatabaseName("one_opening_per_position");
        });
    }

    private static void ConfigureStock(ModelBuilder model)
    {
        model.Entity<Location>(b =>
        {
            Owned(b, "locations");
            Named(b.Property(x => x.Kind));
            b.ToTable(t => t.HasCheckConstraint("main_is_for_sale", "NOT is_main OR (kind = 'sellable' AND active)"));
            b.Property(x => x.Code).HasMaxLength(12);
            b.Property(x => x.Name).HasMaxLength(60);
            b.HasOne<Site>().WithMany().HasForeignKey(x => new { x.TenantId, x.SiteId }).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.TenantId, x.SiteId, x.Code }).IsUnique();
            b.HasIndex(x => new { x.TenantId, x.SiteId }, "one_main_place").IsUnique().HasFilter("is_main");
            b.HasIndex(x => new { x.TenantId, x.SiteId }, "one_quarantine").IsUnique().HasFilter("kind = 'quarantine'");
        });
        model.Entity<Document>(b =>
        {
            Owned(b, "documents");
            Named(b.Property(x => x.Kind));
            Named(b.Property(x => x.State));
            b.Property(x => x.Number).HasMaxLength(20);
            b.Property(x => x.Reason).HasMaxLength(300);
            b.HasOne(x => x.Site).WithMany().HasForeignKey(x => new { x.TenantId, x.SiteId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.CreatedBy).WithMany().HasForeignKey(x => new { x.TenantId, x.CreatedById }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.AssignedTo).WithMany().HasForeignKey(x => new { x.TenantId, x.AssignedToId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Supplier).WithMany().HasForeignKey(x => new { x.TenantId, x.SupplierId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Document>().WithMany().HasForeignKey(x => new { x.TenantId, x.ReplacesId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Document>().WithMany().HasForeignKey(x => new { x.TenantId, x.ParentId }).OnDelete(DeleteBehavior.Restrict);
            b.Property(x => x.Party).HasMaxLength(100);
            b.HasOne<Exchange>().WithMany().HasForeignKey(x => new { x.TenantId, x.ExchangeId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<PurchaseOrder>().WithMany().HasForeignKey(x => new { x.TenantId, x.OrderId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.ToSite).WithMany().HasForeignKey(x => new { x.TenantId, x.ToSiteId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Location>().WithMany().HasForeignKey(x => new { x.TenantId, x.PlaceId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Location>().WithMany().HasForeignKey(x => new { x.TenantId, x.ToPlaceId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<StockCount>().WithMany().HasForeignKey(x => new { x.TenantId, x.CountId }).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.TenantId, x.CountId }).IsUnique().HasFilter("count_id IS NOT NULL").HasDatabaseName("one_correction_per_count");
            b.HasIndex(x => new { x.TenantId, x.ReplacesId }).IsUnique().HasFilter("replaces_id IS NOT NULL AND state <> 'void'").HasDatabaseName("one_replacement");
            b.Property(x => x.SlipNo).HasMaxLength(60);
            b.Property(x => x.Note).HasMaxLength(300);
            b.Property(x => x.SeparateReason).HasMaxLength(300);
            b.HasOne<ImportJob>().WithMany().HasForeignKey(x => new { x.TenantId, x.ImportJobId }).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.TenantId, x.Number }).IsUnique();
            b.HasIndex(x => new { x.TenantId, x.Kind, x.State, x.CreatedAt });
            b.HasIndex(x => new { x.TenantId, x.ImportJobId, x.SiteId }).IsUnique().HasFilter("import_job_id IS NOT NULL").HasDatabaseName("one_opening_document");
        });
        model.Entity<Supplier>(b =>
        {
            Owned(b, "suppliers");
            b.Property(x => x.Name).HasMaxLength(100);
            b.Property(x => x.NameKey).HasMaxLength(100);
            b.Property(x => x.Contact).HasMaxLength(200);
            b.ToTable(t => t.HasCheckConstraint("lead_days_range", "lead_days BETWEEN 0 AND 365"));
            b.HasIndex(x => new { x.TenantId, x.NameKey }).IsUnique();
        });
        model.Entity<SlipClaim>(b =>
        {
            Owned(b, "supplier_slip_claims");
            b.Property(x => x.SlipKey).HasMaxLength(60);
            b.HasOne<Supplier>().WithMany().HasForeignKey(x => new { x.TenantId, x.SupplierId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Document>().WithMany().HasForeignKey(x => new { x.TenantId, x.DocumentId }).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.TenantId, x.SupplierId, x.SlipKey }).IsUnique().HasFilter("released_at IS NULL").HasDatabaseName("one_receipt_per_slip");
        });
        model.Entity<DocumentLine>(b =>
        {
            Owned(b, "document_lines");
            b.ToTable(t => t.HasCheckConstraint("quantity_exact", "(entered IS NULL) = (quantity IS NULL) AND (entered IS NULL OR entered >= 0 AND quantity = entered * factor)"));
            b.Property(x => x.Entered).HasPrecision(20, 6);
            b.Property(x => x.Factor).HasPrecision(20, 6);
            b.Property(x => x.Quantity).HasPrecision(20, 6);
            Named(b.Property(x => x.Condition));
            b.HasOne(x => x.Document).WithMany().HasForeignKey(x => new { x.TenantId, x.DocumentId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Location>().WithMany().HasForeignKey(x => new { x.TenantId, x.ToLocationId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<DocumentLine>().WithMany().HasForeignKey(x => new { x.TenantId, x.OriginLineId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<PurchaseLine>().WithMany().HasForeignKey(x => new { x.TenantId, x.OrderLineId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<DocumentLine>().WithMany().HasForeignKey(x => new { x.TenantId, x.SourceLineId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Sku).WithMany().HasForeignKey(x => new { x.TenantId, x.SkuId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Pack).WithMany().HasForeignKey(x => new { x.TenantId, x.SkuId, x.PackId }).HasPrincipalKey(x => new { x.TenantId, x.SkuId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Location>().WithMany().HasForeignKey(x => new { x.TenantId, x.LocationId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Hold>().WithMany().HasForeignKey(x => new { x.TenantId, x.HoldId }).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.TenantId, x.DocumentId, x.LineNo }).IsUnique();
            b.HasIndex(x => new { x.TenantId, x.DocumentId, x.PackId, x.Condition, x.HoldId, x.SourceLineId }).IsUnique().AreNullsDistinct(false).HasFilter("NOT removed").HasDatabaseName("one_line_per_pack");
        });
        model.Entity<Exchange>(b =>
        {
            Owned(b, "exchanges");
            b.ToTable(t => t.HasCheckConstraint("quantity_positive", "quantity > 0"));
            b.Property(x => x.Number).HasMaxLength(20);
            b.Property(x => x.Reason).HasMaxLength(300);
            b.Property(x => x.Quantity).HasPrecision(20, 6);
            b.HasOne(x => x.Return).WithMany().HasForeignKey(x => new { x.TenantId, x.ReturnId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Sku).WithMany().HasForeignKey(x => new { x.TenantId, x.SkuId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.CreatedBy).WithMany().HasForeignKey(x => new { x.TenantId, x.CreatedById }).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.TenantId, x.Number }).IsUnique();
        });
        model.Entity<Hold>(b =>
        {
            Owned(b, "holds");
            b.ToTable(t => t.HasCheckConstraint("remaining_range", "quantity > 0 AND remaining >= 0 AND remaining <= quantity"));
            b.Property(x => x.Quantity).HasPrecision(20, 6);
            b.Property(x => x.Remaining).HasPrecision(20, 6);
            b.HasOne(x => x.Document).WithMany().HasForeignKey(x => new { x.TenantId, x.DocumentId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<DocumentLine>().WithOne().HasForeignKey<Hold>(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Sku).WithMany().HasForeignKey(x => new { x.TenantId, x.SkuId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Location).WithMany().HasForeignKey(x => new { x.TenantId, x.LocationId }).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.TenantId, x.DocumentId });
            b.HasIndex(x => x.ExpiresAt).HasFilter("remaining > 0").HasDatabaseName("open_holds_by_time");
        });
        model.Entity<Posting>(b =>
        {
            Owned(b, "postings");
            // Taken by the database after the positions are locked, so it follows the order of balance versions.
            b.Property(x => x.PostedAt).HasDefaultValueSql("clock_timestamp()");
            b.HasOne(x => x.Document).WithMany().HasForeignKey(x => new { x.TenantId, x.DocumentId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Actor).WithMany().HasForeignKey(x => new { x.TenantId, x.ActorId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Posting>().WithMany().HasForeignKey(x => new { x.TenantId, x.ReversesId }).OnDelete(DeleteBehavior.Restrict);
            // Every report of a period starts here.
            b.HasIndex(x => new { x.TenantId, x.PostedAt });
            b.HasIndex(x => new { x.TenantId, x.ReversesId }).IsUnique().HasFilter("reverses_id IS NOT NULL").HasDatabaseName("one_reversal");
        });
        model.Entity<Movement>(b =>
        {
            b.ToTable("movements", t =>
            {
                t.HasCheckConstraint("moves_something", "delta <> 0 OR reserved_delta <> 0");
                t.HasCheckConstraint("reserved_for_someone", "(reserved_delta <> 0) = (hold_id IS NOT NULL)");
            });
            b.HasKey(x => new { x.TenantId, x.Id });
            b.Property(x => x.Id).UseIdentityAlwaysColumn();
            b.Property(x => x.Delta).HasPrecision(20, 6);
            b.Property(x => x.BalanceAfter).HasPrecision(20, 6).ValueGeneratedOnAdd();
            b.Property(x => x.BalanceVersion).ValueGeneratedOnAdd();
            b.Property(x => x.ReservedDelta).HasPrecision(20, 6);
            b.Property(x => x.ReservedAfter).HasPrecision(20, 6).ValueGeneratedOnAdd();
            b.HasOne<Hold>().WithMany().HasForeignKey(x => new { x.TenantId, x.HoldId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Posting).WithMany().HasForeignKey(x => new { x.TenantId, x.PostingId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<DocumentLine>().WithMany().HasForeignKey(x => new { x.TenantId, x.LineId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Sku>().WithMany().HasForeignKey(x => new { x.TenantId, x.SkuId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Location).WithMany().HasForeignKey(x => new { x.TenantId, x.LocationId }).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.TenantId, x.SkuId, x.LocationId, x.BalanceVersion }).IsUnique();
        });
        model.Entity<Balance>(b =>
        {
            b.ToTable("balances", t =>
            {
                t.HasCheckConstraint("never_negative", "on_hand >= 0 AND on_hand < 100000000000000");
                t.HasCheckConstraint("reserved_is_there", "reserved >= 0 AND reserved <= on_hand");
            });
            b.Property(x => x.Reserved).HasPrecision(20, 6);
            b.HasKey(x => new { x.TenantId, x.SkuId, x.LocationId });
            b.Property(x => x.OnHand).HasPrecision(20, 6);
            b.HasOne<Sku>().WithMany().HasForeignKey(x => new { x.TenantId, x.SkuId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Location).WithMany().HasForeignKey(x => new { x.TenantId, x.LocationId }).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<CommandReceipt>(b =>
        {
            b.ToTable("command_receipts");
            b.HasKey(x => new { x.TenantId, x.Key });
            b.Property(x => x.Fingerprint).HasMaxLength(64);
            b.HasOne<Membership>().WithMany().HasForeignKey(x => new { x.TenantId, x.ActorId }).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<StockCount>(b =>
        {
            Owned(b, "stock_counts");
            Named(b.Property(x => x.State));
            b.Property(x => x.Number).HasMaxLength(20);
            b.Property(x => x.Reason).HasMaxLength(300);
            b.HasOne(x => x.Site).WithMany().HasForeignKey(x => new { x.TenantId, x.SiteId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Membership>().WithMany().HasForeignKey(x => new { x.TenantId, x.CreatedById }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Counter).WithMany().HasForeignKey(x => new { x.TenantId, x.CounterId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Reviewer).WithMany().HasForeignKey(x => new { x.TenantId, x.ReviewerId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Location>().WithMany().HasForeignKey(x => new { x.TenantId, x.LocationId }).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.TenantId, x.Number }).IsUnique();
            b.HasIndex(x => new { x.TenantId, x.State, x.CounterId });
        });
        model.Entity<CountLine>(b =>
        {
            Owned(b, "count_lines");
            b.ToTable(t => t.HasCheckConstraint("counted_by_someone", "(counted IS NULL) = (counted_by_id IS NULL) AND (counted IS NULL OR counted >= 0)"));
            b.Property(x => x.Expected).HasPrecision(20, 6);
            b.Property(x => x.Counted).HasPrecision(20, 6);
            Json(b.Property(x => x.Entries));
            b.HasOne<StockCount>().WithMany().HasForeignKey(x => new { x.TenantId, x.CountId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Sku).WithMany().HasForeignKey(x => new { x.TenantId, x.SkuId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Location>().WithMany().HasForeignKey(x => new { x.TenantId, x.LocationId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.CountedBy).WithMany().HasForeignKey(x => new { x.TenantId, x.CountedById }).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.TenantId, x.CountId, x.SkuId, x.LocationId }).IsUnique();
        });
        model.Entity<CountAttempt>(b =>
        {
            b.ToTable("count_attempts");
            b.HasKey(x => new { x.TenantId, x.LineId, x.Attempt });
            b.Property(x => x.Expected).HasPrecision(20, 6);
            b.Property(x => x.Counted).HasPrecision(20, 6);
            Named(b.Property(x => x.Outcome));
            b.HasOne<CountLine>().WithMany().HasForeignKey(x => new { x.TenantId, x.LineId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.CountedBy).WithMany().HasForeignKey(x => new { x.TenantId, x.CountedById }).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<Freeze>(b =>
        {
            Owned(b, "position_freezes");
            b.ToTable(t => t.HasCheckConstraint("fewer_than_promised", "observed >= 0 AND observed < promised"));
            b.Property(x => x.Observed).HasPrecision(20, 6);
            b.Property(x => x.Promised).HasPrecision(20, 6);
            b.Property(x => x.Resolution).HasConversion(v => v == null ? null : SnakeCase.Of(v.Value.ToString()), v => v == null ? null : Enum.Parse<CountState>(v, true)).HasMaxLength(20);
            b.HasOne(x => x.Count).WithMany().HasForeignKey(x => new { x.TenantId, x.CountId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Sku>().WithMany().HasForeignKey(x => new { x.TenantId, x.SkuId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Location).WithMany().HasForeignKey(x => new { x.TenantId, x.LocationId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Membership>().WithMany().HasForeignKey(x => new { x.TenantId, x.StartedById }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Membership>().WithMany().HasForeignKey(x => new { x.TenantId, x.EndedById }).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.TenantId, x.SkuId, x.LocationId }).IsUnique().HasFilter("ended_at IS NULL").HasDatabaseName("one_open_freeze");
        });
        model.Entity<LedgerCheckup>(b =>
        {
            Owned(b, "ledger_checkups");
            b.HasIndex(x => new { x.TenantId, x.CheckedAt });
        });
        model.Entity<LedgerMismatch>(b => { b.ToView("ledger_mismatches"); b.HasNoKey(); });
    }

    private static void ConfigurePurchasing(ModelBuilder model)
    {
        model.Entity<PurchaseOrder>(b =>
        {
            Owned(b, "purchase_orders");
            Named(b.Property(x => x.State));
            b.Property(x => x.Number).HasMaxLength(20);
            b.Property(x => x.Note).HasMaxLength(300);
            b.Property(x => x.Reason).HasMaxLength(300);
            b.HasOne(x => x.Supplier).WithMany().HasForeignKey(x => new { x.TenantId, x.SupplierId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Site).WithMany().HasForeignKey(x => new { x.TenantId, x.SiteId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.CreatedBy).WithMany().HasForeignKey(x => new { x.TenantId, x.CreatedById }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.ApprovedBy).WithMany().HasForeignKey(x => new { x.TenantId, x.ApprovedById }).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.TenantId, x.Number }).IsUnique();
            b.HasIndex(x => new { x.TenantId, x.State, x.ExpectedOn });
        });
        model.Entity<PurchaseLine>(b =>
        {
            Owned(b, "purchase_lines");
            b.ToTable(t =>
            {
                t.HasCheckConstraint("quantity_exact", "(entered IS NULL) = (quantity IS NULL) AND (entered IS NULL OR entered >= 0 AND quantity = entered * factor)");
                t.HasCheckConstraint("closed_short_range", "closed_short >= 0 AND closed_short <= coalesce(quantity, 0)");
                t.HasCheckConstraint("price_range", "price >= 0");
            });
            b.Property(x => x.Factor).HasPrecision(20, 6);
            b.Property(x => x.Entered).HasPrecision(20, 6);
            b.Property(x => x.Quantity).HasPrecision(20, 6);
            b.Property(x => x.ClosedShort).HasPrecision(20, 6);
            b.Property(x => x.Price).HasPrecision(20, 4);
            b.HasOne(x => x.Order).WithMany().HasForeignKey(x => new { x.TenantId, x.OrderId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Sku).WithMany().HasForeignKey(x => new { x.TenantId, x.SkuId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Pack).WithMany().HasForeignKey(x => new { x.TenantId, x.SkuId, x.PackId }).HasPrincipalKey(x => new { x.TenantId, x.SkuId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.TenantId, x.OrderId, x.LineNo }).IsUnique();
            // One line per item, so a delivery in any pack counts towards exactly one line.
            b.HasIndex(x => new { x.TenantId, x.OrderId, x.SkuId }).IsUnique().HasFilter("NOT removed").HasDatabaseName("one_order_line_per_item");
        });
        model.Entity<ReorderRule>(b =>
        {
            Owned(b, "reorder_rules");
            b.ToTable(t => t.HasCheckConstraint("limits_range", "minimum >= 0 AND target >= minimum AND target > 0"));
            b.Property(x => x.Minimum).HasPrecision(20, 6);
            b.Property(x => x.Target).HasPrecision(20, 6);
            b.HasOne(x => x.Sku).WithMany().HasForeignKey(x => new { x.TenantId, x.SkuId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Site).WithMany().HasForeignKey(x => new { x.TenantId, x.SiteId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Pack).WithMany().HasForeignKey(x => new { x.TenantId, x.SkuId, x.PackId }).HasPrincipalKey(x => new { x.TenantId, x.SkuId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Supplier).WithMany().HasForeignKey(x => new { x.TenantId, x.SupplierId }).OnDelete(DeleteBehavior.Restrict);
            // Keyed by site, not by shelf, so three shelves never lead to three purchases.
            b.HasIndex(x => new { x.TenantId, x.SkuId, x.SiteId }).IsUnique().HasDatabaseName("one_rule_per_site");
        });
        model.Entity<StockAlert>(b =>
        {
            Owned(b, "stock_alerts");
            b.Property(x => x.Projected).HasPrecision(20, 6);
            b.Property(x => x.Reason).HasMaxLength(300);
            b.Property(x => x.Decision).HasConversion(v => v == null ? null : SnakeCase.Of(v.Value.ToString()), v => v == null ? null : Enum.Parse<AlertDecision>(v, true)).HasMaxLength(20);
            b.HasOne<Sku>().WithMany().HasForeignKey(x => new { x.TenantId, x.SkuId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Site>().WithMany().HasForeignKey(x => new { x.TenantId, x.SiteId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<PurchaseOrder>().WithMany().HasForeignKey(x => new { x.TenantId, x.OrderId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Document>().WithMany().HasForeignKey(x => new { x.TenantId, x.TransferId }).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Membership>().WithMany().HasForeignKey(x => new { x.TenantId, x.DecidedById }).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.TenantId, x.SkuId, x.SiteId }).IsUnique().HasFilter("cleared_at IS NULL").HasDatabaseName("one_open_alert");
        });
    }

    private static void Named<TEnum>(Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder<TEnum> property) where TEnum : struct, Enum =>
        property.HasConversion(v => SnakeCase.Of(v.ToString()), v => Enum.Parse<TEnum>(v.Replace("_", ""), true)).HasMaxLength(20);

    private static void Json(Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder<Dictionary<string, string>> property) =>
        property.HasColumnType("jsonb").HasConversion(
            v => JsonSerializer.Serialize(v, JsonSerializerOptions.Default),
            v => JsonSerializer.Deserialize<Dictionary<string, string>>(v, JsonSerializerOptions.Default)!,
            new ValueComparer<Dictionary<string, string>>((a, c) => ReferenceEquals(a, c), v => v.Count, v => v));

    private static void Owned<T>(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<T> entity, string table) where T : TenantRow
    {
        entity.ToTable(table);
        entity.HasKey("TenantId", "Id");
        entity.Property<Guid>("Id").ValueGeneratedNever();
        entity.HasOne<Business>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}
