using AdaStok.Core;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Purchasing;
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
        DocumentKind.Return => "returns",
        DocumentKind.Move or DocumentKind.Transfer or DocumentKind.Arrival => "moves",
        _ => "issue",
    };

    public static string Draft(DocumentKind kind) => kind switch
    {
        DocumentKind.Receipt => L("What arrived?", "Apa yang datang?"),
        DocumentKind.Hold => L("What should be kept?", "Apa yang dipesan?"),
        DocumentKind.Return => L("What came back?", "Apa yang kembali?"),
        DocumentKind.Transfer => L("What are you sending?", "Apa yang dikirim?"),
        DocumentKind.Arrival => L("What arrived?", "Apa yang tiba?"),
        DocumentKind.Move => L("What are you moving?", "Apa yang dipindah?"),
        _ => L("What is leaving?", "Apa yang keluar?"),
    };

    public static string Review(DocumentKind kind) => kind switch
    {
        DocumentKind.Receipt => L("Review the delivery", "Tinjau kiriman"),
        DocumentKind.Hold => L("Review the reservation", "Tinjau pesanan"),
        DocumentKind.Return => L("Review the return", "Tinjau retur"),
        DocumentKind.Transfer => L("Review the transfer", "Tinjau pengiriman"),
        DocumentKind.Arrival => L("Review what arrived", "Tinjau barang tiba"),
        DocumentKind.Move => L("Review the move", "Tinjau pemindahan"),
        _ => L("Review goods out", "Tinjau barang keluar"),
    };

    public static string Confirm(DocumentKind kind, string total) => kind switch
    {
        DocumentKind.Receipt => L($"Receive {total}", $"Terima {total}"),
        DocumentKind.Hold => L($"Reserve {total}", $"Pesan {total}"),
        DocumentKind.Return => L($"Take back {total}", $"Terima kembali {total}"),
        DocumentKind.Transfer => L($"Send {total}", $"Kirim {total}"),
        DocumentKind.Arrival => L($"Receive {total}", $"Terima {total}"),
        DocumentKind.Move => L($"Move {total}", $"Pindahkan {total}"),
        _ => L($"Take out {total}", $"Keluarkan {total}"),
    };

    /// <summary>What saving does to one line, with its unit.</summary>
    public static string Effect(DraftView view, DraftLine line, string locale)
    {
        var (amount, unit) = (line.Quantity!.Value, line.Item.BaseUnit);
        var text = Quantity(amount, unit, locale);
        return (view.Kind, line.Condition) switch
        {
            (DocumentKind.Return, _) => L($"{text} set aside to be checked", $"{text} disisihkan untuk diperiksa"),
            (_, Condition.Damaged) => L($"{text} set aside", $"{text} disisihkan"),
            (_, Condition.Refused) => L($"{text} refused, not received", $"{text} ditolak, tidak diterima"),
            (DocumentKind.Receipt or DocumentKind.Arrival, _) => $"{Signed(amount, locale)} {Unit(unit, amount)}",
            (DocumentKind.Hold, _) => L($"{text} reserved", $"{text} dipesan"),
            (DocumentKind.Transfer, _) => L($"{text} on the way to {view.ToSite!.Name}", $"{text} dalam perjalanan ke {view.ToSite!.Name}"),
            (DocumentKind.Move, _) => L($"{text} to {Place(view.To!)}", $"{text} ke {Place(view.To!)}"),
            _ => $"{Signed(-amount, locale)} {Unit(unit, amount)}",
        };
    }

    /// <summary>Names the place when the site has several, because the numbers belong to that place only.</summary>
    public static string Watched(DraftView view) => (view.Kind == DocumentKind.Arrival ? view.To! : view.Place) is var place && (view.ManyPlaces || view.Kind == DocumentKind.Move)
        ? L($"Available at {Place(place)} before and after", $"Siap jual di {Place(place)} sebelum dan sesudah") : L("Available before and after", "Siap jual sebelum dan sesudah");

    public static string HowMany(DraftLine line) => line.Condition switch
    {
        Condition.Damaged => L($"How many {Packs(line)} are damaged?", $"Berapa {Packs(line)} yang rusak?"),
        Condition.Refused => L($"How many {Packs(line)} did you refuse?", $"Berapa {Packs(line)} yang ditolak?"),
        _ => L($"How many {Packs(line)}?", $"Berapa {Packs(line)}?"),
    };

    private static string Packs(DraftLine line) => line.Pack.IsBase ? Unit(line.Item.BaseUnit) : line.Pack.Label;

    /// <summary>Names the limit when a draft continues another document.</summary>
    public static string Left(DraftView view, DraftLine line, string locale)
    {
        var left = Quantity(line.Left!.Value, line.Item.BaseUnit, locale);
        return view.Kind switch
        {
            DocumentKind.Receipt when line.Left == 0 => L("Not expected on this order. Ask the buyer to change the order, or remove the line.", "Tidak ditunggu pada pembelian ini. Minta bagian pembelian mengubahnya, atau hapus barisnya."),
            DocumentKind.Receipt => L($"{left} still due on the order", $"{left} masih ditunggu"),
            DocumentKind.Return => L($"{left} of this sale can come back", $"{left} dari penjualan ini bisa diretur"),
            DocumentKind.Arrival => L($"{left} still on the way", $"{left} masih di perjalanan"),
            DocumentKind.Move => L($"{left} of this delivery can be set aside", $"{left} dari kiriman ini bisa disisihkan"),
            _ => L($"{left} left on the reservation", $"sisa pesanan {left}"),
        };
    }

    /// <summary>Shown under the available amount when the shelf holds more than may be sold.</summary>
    public static string? Shelf(Figures stock, string unit, string locale)
    {
        if (stock is { Reserved: 0, SetAside: 0, Stopped: 0 }) return null;
        var parts = new List<string> { L($"{Quantity(stock.OnHand, unit, locale)} on the shelf", $"{Quantity(stock.OnHand, unit, locale)} di rak") };
        if (stock.Reserved != 0) parts.Add(L($"{Numbers.Format(stock.Reserved, locale)} reserved", $"{Numbers.Format(stock.Reserved, locale)} dipesan"));
        if (stock.SetAside != 0) parts.Add(L($"{Numbers.Format(stock.SetAside, locale)} set aside", $"{Numbers.Format(stock.SetAside, locale)} disisihkan"));
        if (stock.Stopped != 0) parts.Add(L($"sales of {Numbers.Format(stock.Stopped, locale)} stopped by a count", $"penjualan {Numbers.Format(stock.Stopped, locale)} dihentikan hitungan"));
        return string.Join(", ", parts);
    }

    public static string? Reason(DocumentKind kind, string? reason) => (kind, reason) switch
    {
        (DocumentKind.Issue, _) => IssueReason(reason),
        (DocumentKind.Unhold, Reservations.Expired) => L("The last day passed", "Hari terakhirnya lewat"),
        _ => reason,
    };

    public static string Order(OrderState state, bool complete) => state switch
    {
        OrderState.Draft => L("Draft", "Draf"),
        OrderState.Waiting => L("Waiting for approval", "Menunggu persetujuan"),
        OrderState.Approved => L("Approved, not sent yet", "Disetujui, belum dikirim"),
        OrderState.Cancelled => L("Cancelled", "Dibatalkan"),
        _ => complete ? L("Complete", "Lengkap") : L("Waiting for delivery", "Menunggu kiriman"),
    };

    public static string Money(decimal amount, string currency, string locale) => $"{currency} {Numbers.Format(amount, locale)}";

    public static string Entry(decimal entered, PackView pack, decimal factor, ItemRow item, string locale) => pack.IsBase ? Quantity(entered, item.BaseUnit, locale)
        : $"{Numbers.Format(entered, locale)} {pack.Label} × {Numbers.Format(factor, locale)}";
}
