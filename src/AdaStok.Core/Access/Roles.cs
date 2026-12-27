namespace AdaStok.Core.Access;

public sealed record RoleDefinition(string Key, bool WholeBusinessOnly, IReadOnlyCollection<string> Permissions);

/// <summary>The starting roles copied into every new business.</summary>
public static class Roles
{
    public const string Owner = "owner";
    public const string Manager = "manager";
    public const string Clerk = "clerk";
    public const string Counter = "counter";
    public const string Buyer = "buyer";
    public const string Auditor = "auditor";

    public static readonly IReadOnlyList<RoleDefinition> Defaults =
    [
        new(Owner, true, Permissions.All),
        new(Manager, false, [Permissions.ReadStock, Permissions.Move, Permissions.ApproveAdjustment]),
        new(Clerk, false, [Permissions.ReadStock, Permissions.Receive, Permissions.Move, Permissions.SubmitCount, Permissions.PrintLabels]),
        new(Counter, false, [Permissions.ReadStock, Permissions.Reserve, Permissions.Issue, Permissions.StartReturn]),
        new(Buyer, false, [Permissions.ReadStock, Permissions.ManagePurchasing, Permissions.ReadCost]),
        new(Auditor, true, [Permissions.ReadStock, Permissions.ReadAudit]),
    ];

    public static RoleDefinition? Find(string key) => Defaults.FirstOrDefault(r => r.Key == key);
}
