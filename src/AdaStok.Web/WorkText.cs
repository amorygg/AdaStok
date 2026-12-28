using AdaStok.Core;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Stock;
using AdaStok.Web.Pages;
using static AdaStok.Web.Lang;

namespace AdaStok.Web;

/// <summary>The words each kind of stock work uses on the shared draft and review pages.</summary>
internal static class WorkText
{
    /// <summary>The page where this kind of work starts, below the business address.</summary>
    public static string Path(DocumentKind kind) => kind switch
    {
        DocumentKind.Receipt => "receive",
        DocumentKind.Hold => "reservations",
        _ => "issue",
    };

    public static string Draft(DocumentKind kind) => kind switch
    {
        DocumentKind.Receipt => L("What arrived?", "Apa yang datang?"),
        DocumentKind.Hold => L("What should be kept?", "Apa yang dipesan?"),
        _ => L("What is leaving?", "Apa yang keluar?"),
    };

    public static string Review(DocumentKind kind) => kind switch
    {
        DocumentKind.Receipt => L("Review the delivery", "Tinjau kiriman"),
        DocumentKind.Hold => L("Review the reservation", "Tinjau pesanan"),
        _ => L("Review goods out", "Tinjau barang keluar"),
    };

    public static string Confirm(DocumentKind kind, string total) => kind switch
    {
        DocumentKind.Receipt => L($"Receive {total}", $"Terima {total}"),
        DocumentKind.Hold => L($"Reserve {total}", $"Pesan {total}"),
        _ => L($"Take out {total}", $"Keluarkan {total}"),
    };

    /// <summary>What saving does to one line, with its unit.</summary>
    public static string Effect(DocumentKind kind, decimal amount, string unit, string locale) => kind switch
    {
        DocumentKind.Receipt => $"{Signed(amount, locale)} {Unit(unit, amount)}",
        DocumentKind.Hold => L($"{Quantity(amount, unit, locale)} reserved", $"{Quantity(amount, unit, locale)} dipesan"),
        _ => $"{Signed(-amount, locale)} {Unit(unit, amount)}",
    };

    /// <summary>Names the limit when a draft continues another document.</summary>
    public static string Left(DraftLine line, string locale) => L($"{Quantity(line.Left!.Value, line.Item.BaseUnit, locale)} left on the reservation", $"sisa pesanan {Quantity(line.Left!.Value, line.Item.BaseUnit, locale)}");

    /// <summary>Shown under the available amount when the shelf holds more than may be sold.</summary>
    public static string? Shelf(Figures stock, string unit, string locale) => stock.Reserved == 0 ? null
        : L($"{Quantity(stock.OnHand, unit, locale)} on the shelf, {Numbers.Format(stock.Reserved, locale)} reserved", $"{Quantity(stock.OnHand, unit, locale)} di rak, {Numbers.Format(stock.Reserved, locale)} dipesan");

    public static string? Reason(DocumentKind kind, string? reason) => (kind, reason) switch
    {
        (DocumentKind.Issue, _) => IssueReason(reason),
        (DocumentKind.Unhold, Reservations.Expired) => L("The last day passed", "Hari terakhirnya lewat"),
        _ => reason,
    };

    public static string Entry(decimal entered, PackView pack, decimal factor, ItemRow item, string locale) => pack.IsBase ? Quantity(entered, item.BaseUnit, locale)
        : $"{Numbers.Format(entered, locale)} {pack.Label} × {Numbers.Format(factor, locale)}";
}
