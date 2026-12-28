using System.Security.Cryptography;
using AdaStok.Core;
using AdaStok.Core.Access;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Tenancy;

public sealed record RoleView(Guid Id, string Key, bool WholeBusinessOnly);
public sealed record AssignmentView(Guid Id, string RoleKey, SiteView? Site);
public sealed record PersonView(Guid Id, string Name, string Email, bool Active, IReadOnlyList<AssignmentView> Assignments);
public sealed record InvitationView(Guid Id, string Email, string RoleKey, SiteView? Site, DateTimeOffset ExpiresAt, bool Expired);
public sealed record PeopleView(IReadOnlyList<PersonView> People, IReadOnlyList<InvitationView> Invitations, IReadOnlyList<RoleView> Roles, IReadOnlyList<SiteView> Sites);
public sealed record InvitationOffer(string BusinessName, string RoleKey, string? SiteName, string Email);

public sealed class People(TenantGate gate, TimeProvider clock)
{
    private static readonly TimeSpan InvitationLife = TimeSpan.FromDays(7);
    /// <summary>More than a shop ever needs. Without it anyone could use a business to send mail to strangers.</summary>
    private const int InvitationsPerDay = 50;

    public Task<Visit<PeopleView>> ListAsync(Caller caller, Guid tenantId, CancellationToken cancel = default) =>
        gate.RunAsync<PeopleView>(caller, tenantId, Needs.BusinessWide(Permissions.ManageMembers), async scope =>
        {
            var db = scope.Db;
            var sites = await db.Sites.AsNoTracking().OrderBy(s => s.Code).Select(s => new SiteView(s.Id, s.Code, s.Name, s.Active)).ToListAsync(cancel);
            SiteView? Site(Guid? id) => sites.FirstOrDefault(s => s.Id == id);
            var members = await db.Memberships.AsNoTracking().Where(m => !m.Automatic).OrderByDescending(m => m.Active).ThenBy(m => m.DisplayName).ToListAsync(cancel);
            var assignments = await db.Assignments.AsNoTracking().Include(a => a.Role).Where(a => a.EndsAt == null).OrderBy(a => a.StartsAt).ToListAsync(cancel);
            var invitations = await db.Invitations.AsNoTracking().Include(i => i.Role)
                .Where(i => i.AcceptedAt == null && i.RevokedAt == null).OrderBy(i => i.CreatedAt).ToListAsync(cancel);
            var roles = await db.Roles.AsNoTracking().ToListAsync(cancel);
            return new PeopleView(
                [.. members.Select(m => new PersonView(m.Id, m.DisplayName, m.Email, m.Active,
                    [.. assignments.Where(a => a.MemberId == m.Id).Select(a => new AssignmentView(a.Id, a.Role.Key, Site(a.SiteId)))]))],
                [.. invitations.Select(i => new InvitationView(i.Id, i.NormalizedEmail.ToLowerInvariant(), i.Role.Key, Site(i.SiteId), i.ExpiresAt, i.ExpiresAt <= scope.Now))],
                [.. Roles.Defaults.Join(roles, d => d.Key, r => r.Key, (d, r) => new RoleView(r.Id, d.Key, d.WholeBusinessOnly))],
                [.. sites.Where(s => s.Active)]);
        }, cancel);

    /// <summary>Returns the secret part of the link. Only its hash is stored, so it cannot be shown again.</summary>
    public Task<Visit<string>> InviteAsync(Caller caller, Guid tenantId, string? email, Guid roleId, Guid? siteId, CancellationToken cancel = default) =>
        gate.RunAsync<string>(caller, tenantId, Needs.ToChange(Permissions.ManageMembers), async scope =>
        {
            var normalized = Normalize(email);
            if (normalized.Length is < 3 or > 256 || !System.Net.Mail.MailAddress.TryCreate(normalized, out _)) return Error.Invalid("email_invalid", "Email");
            var (role, error) = await TargetAsync(scope, roleId, siteId, cancel);
            if (error is not null) return error;
            if (await scope.Db.Assignments.AnyAsync(a => a.EndsAt == null && a.RoleId == roleId && a.SiteId == siteId && a.Member.Email.ToUpper() == normalized, cancel))
                return Error.Conflict("already_has_role", "Email");

            var yesterday = scope.Now.AddDays(-1);
            if (await scope.Db.Invitations.CountAsync(i => i.CreatedAt > yesterday, cancel) >= InvitationsPerDay) return Error.Conflict("invite_many", "Email");

            foreach (var open in await scope.Db.Invitations
                .Where(i => i.NormalizedEmail == normalized && i.RoleId == roleId && i.SiteId == siteId && i.AcceptedAt == null && i.RevokedAt == null).ToListAsync(cancel))
                open.RevokedAt = scope.Now;
            await scope.Db.SaveChangesAsync(cancel);

            var secret = RandomNumberGenerator.GetBytes(32);
            scope.Db.Invitations.Add(new Invitation
            {
                TenantId = tenantId, Id = Guid.CreateVersion7(), NormalizedEmail = normalized, RoleId = roleId, SiteId = siteId,
                SecretHash = SHA256.HashData(secret), InvitedBy = scope.Member.Id, CreatedAt = scope.Now, ExpiresAt = scope.Now + InvitationLife,
            });
            scope.Audit("person.invited", normalized.ToLowerInvariant(), ("role", role!.Key), ("site", await SiteCodeAsync(scope.Db, siteId, cancel)));
            return $"{tenantId:N}.{WebEncoders.Base64UrlEncode(secret)}";
        }, cancel);

    public Task<Outcome<InvitationOffer>> OpenAsync(string? token, CancellationToken cancel = default) =>
        WithInvitationAsync<InvitationOffer>(token, false, async (db, business, invitation) =>
        {
            var site = await db.Sites.AsNoTracking().Where(s => s.Id == invitation.SiteId).Select(s => s.Name).SingleOrDefaultAsync(cancel);
            return new InvitationOffer(business.DisplayName, invitation.Role.Key, site, invitation.NormalizedEmail.ToLowerInvariant());
        }, cancel);

    /// <summary>The account must own the invited address. The caller passes a confirmed email only.</summary>
    public Task<Outcome<Guid>> AcceptAsync(string? token, Guid userId, string memberName, string confirmedEmail, CancellationToken cancel = default) =>
        WithInvitationAsync<Guid>(token, true, async (db, business, invitation) =>
        {
            if (Normalize(confirmedEmail) != invitation.NormalizedEmail)
                return new Error(ErrorKind.Forbidden, "invitation_other_email");
            var now = clock.GetUtcNow();
            var member = await db.Memberships.SingleOrDefaultAsync(m => m.IdentityUserId == userId, cancel);
            if (member is { Active: false })
                return new Error(ErrorKind.Forbidden, "membership_suspended");
            if (member is null)
            {
                member = new Membership { TenantId = business.TenantId, Id = Guid.CreateVersion7(), IdentityUserId = userId, DisplayName = memberName, Email = confirmedEmail, JoinedAt = now };
                db.Memberships.Add(member);
            }
            if (!await db.Assignments.AnyAsync(a => a.MemberId == member.Id && a.RoleId == invitation.RoleId && a.SiteId == invitation.SiteId && a.EndsAt == null, cancel))
                db.Assignments.Add(new Assignment { TenantId = business.TenantId, Id = Guid.CreateVersion7(), MemberId = member.Id, RoleId = invitation.RoleId, SiteId = invitation.SiteId, StartsAt = now });
            invitation.AcceptedAt = now;
            db.AuditEvents.Add(new AuditEvent
            {
                TenantId = business.TenantId, ActorId = member.Id, Action = "person.joined", Subject = memberName, RequestId = Guid.NewGuid(),
                Details = new() { ["role"] = invitation.Role.Key, ["site"] = await SiteCodeAsync(db, invitation.SiteId, cancel) },
            });
            await db.SaveChangesAsync(cancel);
            return await TenantGate.CheckAccessAsync(db, now, cancel) is { } broken ? broken : business.TenantId;
        }, cancel);

    public Task<Visit<bool>> RevokeInvitationAsync(Caller caller, Guid tenantId, Guid invitationId, CancellationToken cancel = default) =>
        gate.RunAsync<bool>(caller, tenantId, Needs.ToChange(Permissions.ManageMembers), async scope =>
        {
            var invitation = await scope.Db.Invitations.SingleOrDefaultAsync(i => i.Id == invitationId && i.AcceptedAt == null, cancel);
            if (invitation is null) return Error.NotFound;
            if (invitation.RevokedAt is not null) return true;
            invitation.RevokedAt = scope.Now;
            scope.Audit("invitation.revoked", invitation.NormalizedEmail.ToLowerInvariant());
            return true;
        }, cancel);

    public Task<Visit<bool>> SetActiveAsync(Caller caller, Guid tenantId, Guid memberId, bool active, CancellationToken cancel = default) =>
        gate.RunAsync<bool>(caller, tenantId, Needs.ToChange(Permissions.ManageMembers), async scope =>
        {
            var member = await scope.Db.Memberships.SingleOrDefaultAsync(m => m.Id == memberId && !m.Automatic, cancel);
            if (member is null) return Error.NotFound;
            if (member.Active == active) return true;
            member.Active = active;
            scope.Audit(active ? "person.reactivated" : "person.suspended", member.DisplayName);
            return true;
        }, cancel);

    public Task<Visit<bool>> AssignAsync(Caller caller, Guid tenantId, Guid memberId, Guid roleId, Guid? siteId, CancellationToken cancel = default) =>
        gate.RunAsync<bool>(caller, tenantId, Needs.ToChange(Permissions.ManageMembers), async scope =>
        {
            var member = await scope.Db.Memberships.SingleOrDefaultAsync(m => m.Id == memberId && !m.Automatic, cancel);
            if (member is null) return Error.NotFound;
            var (role, error) = await TargetAsync(scope, roleId, siteId, cancel);
            if (error is not null) return error;
            if (await scope.Db.Assignments.AnyAsync(a => a.MemberId == memberId && a.RoleId == roleId && a.SiteId == siteId && a.EndsAt == null, cancel)) return true;
            scope.Db.Assignments.Add(new Assignment { TenantId = tenantId, Id = Guid.CreateVersion7(), MemberId = memberId, RoleId = roleId, SiteId = siteId, StartsAt = scope.Now });
            scope.Audit("role.granted", member.DisplayName, ("role", role!.Key), ("site", await SiteCodeAsync(scope.Db, siteId, cancel)));
            return true;
        }, cancel);

    public Task<Visit<bool>> EndAssignmentAsync(Caller caller, Guid tenantId, Guid assignmentId, CancellationToken cancel = default) =>
        gate.RunAsync<bool>(caller, tenantId, Needs.ToChange(Permissions.ManageMembers), async scope =>
        {
            var assignment = await scope.Db.Assignments.Include(a => a.Member).Include(a => a.Role).SingleOrDefaultAsync(a => a.Id == assignmentId, cancel);
            if (assignment is null) return Error.NotFound;
            if (assignment.EndsAt is not null) return true;
            assignment.EndsAt = scope.Now;
            scope.Audit("role.ended", assignment.Member.DisplayName, ("role", assignment.Role.Key), ("site", await SiteCodeAsync(scope.Db, assignment.SiteId, cancel)));
            return true;
        }, cancel);

    private static string Normalize(string? email) => (email ?? "").Trim().ToUpperInvariant();

    private static async Task<string> SiteCodeAsync(TenantDb db, Guid? siteId, CancellationToken cancel) =>
        siteId is null ? "*" : await db.Sites.Where(s => s.Id == siteId).Select(s => s.Code).SingleAsync(cancel);

    private static async Task<(Role? Role, Error? Error)> TargetAsync(TenantScope scope, Guid roleId, Guid? siteId, CancellationToken cancel)
    {
        var role = await scope.Db.Roles.AsNoTracking().SingleOrDefaultAsync(r => r.Id == roleId, cancel);
        if (role is null) return (null, Error.Invalid("role_required", "Role"));
        if (siteId is not null && Roles.Find(role.Key) is { WholeBusinessOnly: true }) return (null, Error.Invalid("role_needs_all_sites", "Site"));
        if (siteId is not null && !await scope.Db.Sites.AnyAsync(s => s.Id == siteId && s.Active, cancel)) return (null, Error.Invalid("site_required", "Site"));
        return (role, null);
    }

    private async Task<Outcome<T>> WithInvitationAsync<T>(string? token, bool change, Func<TenantDb, Business, Invitation, Task<Outcome<T>>> work, CancellationToken cancel)
    {
        var gone = new Error(ErrorKind.NotFound, "invitation_gone");
        if (token?.Split('.') is not [var tenantPart, var secretPart] || !Guid.TryParseExact(tenantPart, "N", out var tenantId))
            return gone;
        byte[] hash;
        try { hash = SHA256.HashData(WebEncoders.Base64UrlDecode(secretPart)); }
        catch (FormatException) { return gone; }

        var result = await gate.InBusinessAsync<T>(tenantId, change, async (db, business) =>
        {
            var now = clock.GetUtcNow();
            var invitation = await db.Invitations.Include(i => i.Role)
                .SingleOrDefaultAsync(i => i.SecretHash == hash && i.AcceptedAt == null && i.RevokedAt == null && i.ExpiresAt > now, cancel);
            if (invitation is null || business.Status is BusinessStatus.Suspended or BusinessStatus.Closed) return gone;
            return change && business.Status == BusinessStatus.Paused ? new Error(ErrorKind.Forbidden, "business_paused") : await work(db, business, invitation);
        }, cancel);
        return result.Error is { Code: "not_found" } ? gone : result;
    }
}
