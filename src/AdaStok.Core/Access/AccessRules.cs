namespace AdaStok.Core.Access;

/// <summary>One active role grant of one active member. A null site covers the whole business.</summary>
public sealed record Grant(Guid MemberId, string MemberName, string RoleKey, Guid? SiteId, IReadOnlyCollection<string> Permissions);

/// <summary>Conditions that must still hold after any change to people, roles or the review policy.</summary>
public static class AccessRules
{
    public static Error? Check(IReadOnlyCollection<Grant> grants, bool separateReviewer)
    {
        if (!grants.Any(g => g.RoleKey == Roles.Owner))
            return Error.Conflict("last_owner");
        if (!separateReviewer)
            return null;

        var reviewers = grants.Where(g => g.Permissions.Contains(Permissions.ApproveAdjustment)).Select(g => g.MemberId).Distinct().Count();
        if (reviewers < 2)
            return Error.Conflict("reviewers_needed");

        // Owners hold every permission. Posting still rejects an owner who reviews their own request.
        var conflicted = grants.GroupBy(g => (g.MemberId, g.MemberName))
            .Where(m => m.All(g => g.RoleKey != Roles.Owner))
            .Where(m => m.Any(g => g.Permissions.Contains(Permissions.SubmitCount)) && m.Any(g => g.Permissions.Contains(Permissions.ApproveAdjustment)))
            .Select(m => m.Key.MemberName).Order().ToList();
        return conflicted.Count > 0 ? Error.Conflict("incompatible_duties", names: conflicted) : null;
    }
}
