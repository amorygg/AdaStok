namespace AdaStok.Infrastructure.Tenancy;

public abstract class TenantRow
{
    public Guid TenantId { get; set; }
}

/// <summary>Paused is the owner's own choice and only stops changes. Suspended and Closed are set by the person who runs the server and stop everything.</summary>
public enum BusinessStatus { Setup, Active, Paused, Suspended, Closed }

public sealed class Business : TenantRow
{
    public required string DisplayName { get; set; }
    public BusinessStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class Membership : TenantRow
{
    public Guid Id { get; set; }
    /// <summary>Empty only for the app itself.</summary>
    public Guid? IdentityUserId { get; set; }
    public required string DisplayName { get; set; }
    public required string Email { get; set; }
    public bool Active { get; set; } = true;
    /// <summary>The app itself, for work that runs on time without a person. It can never sign in.</summary>
    public bool Automatic { get; set; }
    public DateTimeOffset JoinedAt { get; set; }
}

public sealed class Site : TenantRow
{
    public Guid Id { get; set; }
    public required string Code { get; set; }
    public required string Name { get; set; }
    public bool Active { get; set; } = true;
}

public sealed class Role : TenantRow
{
    public Guid Id { get; set; }
    public required string Key { get; set; }
    public List<RolePermission> Permissions { get; set; } = [];
}

public sealed class RolePermission : TenantRow
{
    public Guid RoleId { get; set; }
    public required string Permission { get; set; }
}

public sealed class Assignment : TenantRow
{
    public Guid Id { get; set; }
    public Guid MemberId { get; set; }
    public Guid RoleId { get; set; }
    /// <summary>Null is a deliberate grant for the whole business.</summary>
    public Guid? SiteId { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset? EndsAt { get; set; }
    public Membership Member { get; set; } = null!;
    public Role Role { get; set; } = null!;
}

public sealed class Invitation : TenantRow
{
    public Guid Id { get; set; }
    public required string NormalizedEmail { get; set; }
    public Guid RoleId { get; set; }
    public Guid? SiteId { get; set; }
    public required byte[] SecretHash { get; set; }
    public Guid InvitedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? AcceptedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public Role Role { get; set; } = null!;
}

public sealed class SettingsVersion : TenantRow
{
    public int Revision { get; set; }
    public required string Template { get; set; }
    public int TemplateVersion { get; set; }
    public required string Currency { get; set; }
    public required string TimeZone { get; set; }
    public required string Locale { get; set; }
    public required string[] Modules { get; set; }
    public bool SeparateReviewer { get; set; }
    public int? RestoredFrom { get; set; }
    public Guid ActorId { get; set; }
    public DateTimeOffset EffectiveAt { get; set; }
    public Membership Actor { get; set; } = null!;
}

public sealed class AuditEvent : TenantRow
{
    public long Id { get; set; }
    public Guid ActorId { get; set; }
    public required string Action { get; set; }
    public required string Subject { get; set; }
    public Dictionary<string, string> Details { get; set; } = [];
    public Guid RequestId { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
    public Membership Actor { get; set; } = null!;
}
