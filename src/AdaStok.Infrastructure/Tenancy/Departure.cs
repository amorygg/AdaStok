using System.IO.Compression;
using System.Text;
using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Imports;
using AdaStok.Infrastructure.Purchasing;
using AdaStok.Infrastructure.Reports;
using AdaStok.Infrastructure.Stock;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace AdaStok.Infrastructure.Tenancy;

public sealed record DepartureView(bool Paused, bool MayDownload);

/// <summary>What the files say about themselves, in the reader's language. Meaning gets the name of a table.</summary>
public sealed record TakeAlongText(string ReadMe, string FileHeader, string RowsHeader, string MeaningHeader, Func<string, string> Meaning);

/// <summary>
/// Pausing a business and taking everything along. The files are for another system or an accountant: every table, the
/// links between them and a check that all stock still agrees with its history.
/// </summary>
public sealed class Departure(TenantGate gate)
{
    private static readonly Needs ToPause = Needs.ToChange(Permissions.PublishSettings) with { WhilePaused = true };

    /// <summary>In the order somebody would read them. A test fails when a new table is neither here nor left out on purpose.</summary>
    internal static readonly IReadOnlyList<Type> Exported =
    [
        typeof(Business), typeof(SettingsVersion), typeof(Site), typeof(Location), typeof(Membership), typeof(Role), typeof(RolePermission), typeof(Assignment), typeof(Invitation),
        typeof(FieldDefinition), typeof(Product), typeof(Sku), typeof(Pack), typeof(ItemCode), typeof(Supplier),
        typeof(ImportJob), typeof(ImportRow), typeof(OpeningPosition), typeof(PurchaseOrder), typeof(PurchaseLine),
        typeof(Document), typeof(DocumentLine), typeof(Posting), typeof(Movement), typeof(Balance), typeof(Hold), typeof(Exchange), typeof(SlipClaim),
        typeof(StockCount), typeof(CountLine), typeof(CountAttempt), typeof(Freeze), typeof(ReorderRule), typeof(StockAlert), typeof(AuditEvent),
    ];

    /// <summary>Form keys and nightly checks mean nothing outside this app.</summary>
    internal static readonly IReadOnlyList<Type> LeftOut = [typeof(CommandReceipt), typeof(LedgerCheckup)];

    /// <summary>Not the client's data: the account behind a person belongs to that person, and the hash opens an invitation.</summary>
    internal static readonly IReadOnlyList<(Type Row, string Property)> Private = [(typeof(Membership), nameof(Membership.IdentityUserId)), (typeof(Invitation), nameof(Invitation.SecretHash))];

    public Task<Visit<DepartureView>> GetAsync(Caller caller, Guid tenantId, CancellationToken cancel = default) =>
        gate.RunAsync<DepartureView>(caller, tenantId, Needs.BusinessWide(Permissions.PublishSettings), scope =>
            Task.FromResult<Outcome<DepartureView>>(new DepartureView(scope.Business.Status == BusinessStatus.Paused, scope.Can(Permissions.RunExport, null))), cancel);

    /// <summary>While a business is paused everybody can look and nobody can change anything. It ends the same way it began.</summary>
    public Task<Visit<bool>> PauseAsync(Caller caller, Guid tenantId, bool pause, CancellationToken cancel = default) =>
        gate.RunAsync<bool>(caller, tenantId, ToPause, async scope =>
        {
            if (scope.Business.Status == BusinessStatus.Paused == pause) return true;
            await scope.Db.Businesses.Where(b => b.TenantId == tenantId).ExecuteUpdateAsync(u => u.SetProperty(b => b.Status, pause ? BusinessStatus.Paused : BusinessStatus.Active), cancel);
            scope.Audit(pause ? "business.paused" : "business.resumed", scope.Business.DisplayName);
            return true;
        }, cancel);

    /// <summary>One archive with every table as CSV, read as of one moment and written to disk as it is read.</summary>
    public async Task<Visit<Stream>> TakeAlongAsync(Caller caller, Guid tenantId, TakeAlongText text, CancellationToken cancel = default)
    {
        FileStream? file = null;
        using var turn = await HeavyWork.TakeTurnAsync(cancel);
        try
        {
            var visit = await gate.RunAsync<Stream>(caller, tenantId, Needs.BusinessWide(Permissions.RunExport) with { Snapshot = true, WhilePaused = true }, async scope =>
            {
                file?.Dispose();
                file = TemporaryFile.Create();
                var connection = (NpgsqlConnection)scope.Db.Database.GetDbConnection();
                using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var (contents, columns, total) = (new StringBuilder(), new StringBuilder("file,column,type,may_be_empty,refers_to\n"), 0L);
                    contents.AppendLine($"{Csv(text.FileHeader)},{Csv(text.RowsHeader)},{Csv(text.MeaningHeader)}");
                    foreach (var type in Exported)
                    {
                        var entity = scope.Db.Model.FindEntityType(type)!;
                        var table = entity.GetTableName()!;
                        var shown = Columns(entity);
                        var key = string.Join(", ", entity.FindPrimaryKey()!.Properties.Select(p => $"\"{p.GetColumnName()}\""));
                        var rows = await CopyAsync(connection, zip, $"{table}.csv", $"SELECT {string.Join(", ", shown.Select(c => $"\"{c.GetColumnName()}\""))} FROM adastok.\"{table}\" ORDER BY {key}", cancel);
                        total += rows;
                        contents.AppendLine($"{table}.csv,{rows},{Csv(text.Meaning(table))}");
                        foreach (var column in shown)
                            columns.AppendLine($"{table}.csv,{column.GetColumnName()},{Csv(column.GetColumnType())},{(column.IsNullable ? "yes" : "no")},{Csv(string.Join(" ", entity.GetForeignKeys().Where(f => f.Properties[^1] == column && f.PrincipalEntityType.ClrType != typeof(Business)).Select(f => $"{f.PrincipalEntityType.GetTableName()}.{f.PrincipalKey.Properties[^1].GetColumnName()}").Distinct()))}");
                    }
                    var positions = await CopyAsync(connection, zip, "check.csv", """
                        SELECT s.code AS item, s.base_unit AS unit, b.code AS site, l.code AS place, l.kind AS place_kind, p.on_hand, p.reserved, coalesce(m.moved, 0) AS sum_of_changes, coalesce(m.held, 0) AS sum_of_reservations,
                               p.on_hand = coalesce(m.moved, 0) AND p.reserved = coalesce(m.held, 0) AS agrees
                        FROM adastok.balances p JOIN adastok.skus s ON s.tenant_id = p.tenant_id AND s.id = p.sku_id JOIN adastok.locations l ON l.tenant_id = p.tenant_id AND l.id = p.location_id JOIN adastok.branches b ON b.tenant_id = l.tenant_id AND b.id = l.site_id
                        LEFT JOIN (SELECT sku_id, location_id, sum(delta) AS moved, sum(reserved_delta) AS held FROM adastok.movements GROUP BY sku_id, location_id) m ON m.sku_id = p.sku_id AND m.location_id = p.location_id
                        ORDER BY s.code_key, b.code, l.code
                        """, cancel);
                    contents.AppendLine($"check.csv,{positions},{Csv(text.Meaning("check"))}");
                    Write(zip, "contents.csv", contents.ToString());
                    Write(zip, "columns.csv", columns.ToString());
                    Write(zip, "README.txt", text.ReadMe);
                    scope.Audit("business.taken_along", scope.Business.DisplayName, ("rows", $"{total}"));
                }
                file.Position = 0;
                return Outcome.Of<Stream>(file);
            }, cancel);
            if (visit.Result.Ok) file = null;
            return visit;
        }
        finally { file?.Dispose(); }
    }

    /// <summary>
    /// Closes a business for good, for the person who runs the server. Nobody can open it any more, and its data stays
    /// until the agreed day of deletion.
    /// </summary>
    public Task<Outcome<string>> CloseAsync(Guid tenantId, CancellationToken cancel = default) =>
        gate.InBusinessAsync<string>(tenantId, true, async (db, business) =>
        {
            await db.Businesses.Where(b => b.TenantId == tenantId).ExecuteUpdateAsync(u => u.SetProperty(b => b.Status, BusinessStatus.Closed), cancel);
            return business.DisplayName;
        }, cancel);

    internal static IReadOnlyList<IProperty> Columns(IEntityType entity) =>
        [.. entity.GetProperties().Where(p => p.Name != nameof(TenantRow.TenantId) && !Private.Contains((entity.ClrType, p.Name)))];

    /// <summary>The database writes the CSV itself and applies the same row policy as everywhere else.</summary>
    private static async Task<long> CopyAsync(NpgsqlConnection connection, ZipArchive zip, string name, string query, CancellationToken cancel)
    {
        await using var part = new StreamWriter(zip.CreateEntry(name, CompressionLevel.Fastest).Open(), new UTF8Encoding(true));
        using var rows = await connection.BeginTextExportAsync($"COPY ({query}) TO STDOUT (FORMAT csv, HEADER)", cancel);
        var (buffer, lines, quoted) = (new char[32 * 1024], -1L, false);
        for (int read; (read = await rows.ReadAsync(buffer, cancel)) > 0;)
        {
            // A line break inside quotes belongs to a value and does not end a row.
            foreach (var c in buffer.AsSpan(0, read)) { if (c == '"') quoted = !quoted; else if (c == '\n' && !quoted) lines++; }
            await part.WriteAsync(buffer.AsMemory(0, read), cancel);
        }
        return lines;
    }

    private static void Write(ZipArchive zip, string name, string text)
    {
        using var part = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(true));
        part.Write(text);
    }

    private static string Csv(string text) => $"\"{text.Replace("\"", "\"\"")}\"";
}
