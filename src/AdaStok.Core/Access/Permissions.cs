using System.Collections.Frozen;

namespace AdaStok.Core.Access;

public static class Permissions
{
    public const string ManageMembers = "member.manage";
    public const string ManageSites = "site.manage";
    public const string PublishSettings = "settings.publish";
    public const string ReadAudit = "audit.read";
    public const string ManageCatalog = "catalog.manage";
    public const string ReadStock = "stock.read";
    public const string Receive = "stock.receive";
    public const string Issue = "stock.issue";
    public const string Reserve = "stock.reserve";
    public const string Move = "stock.move";
    public const string StartReturn = "return.start";
    public const string SubmitCount = "count.submit";
    public const string ApproveAdjustment = "adjust.approve";
    public const string PrintLabels = "label.print";
    public const string ManagePurchasing = "purchase.manage";
    public const string ReadCost = "cost.read";
    public const string RunExport = "export.run";

    public static readonly FrozenSet<string> All = FrozenSet.Create(
        ManageMembers, ManageSites, PublishSettings, ReadAudit, ManageCatalog, ReadStock, Receive, Issue, Reserve, Move,
        StartReturn, SubmitCount, ApproveAdjustment, PrintLabels, ManagePurchasing, ReadCost, RunExport);

    /// <summary>These need a session that passed two-step sign-in, whatever role grants them.</summary>
    public static readonly FrozenSet<string> Privileged = FrozenSet.Create(
        ManageMembers, ManageSites, PublishSettings, ApproveAdjustment, RunExport);
}
