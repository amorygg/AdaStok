using System.Globalization;
using System.IO.Compression;
using System.Text;
using AdaStok.Core;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace AdaStok.Infrastructure.Imports;

public sealed record SheetRow(int RowNo, string[] Cells, string Kinds);
public sealed record Sheet(string? Name, IReadOnlyList<string> Ignored, string[] Headers, IReadOnlyList<SheetRow> Rows);

/// <summary>Reads one CSV or XLSX sheet as text. It keeps codes as written, runs nothing and follows no links.</summary>
public static class SheetReader
{
    public const int MostBytes = 5 * 1024 * 1024;
    public const int MostRows = 10_000;
    public const int MostColumns = 40;
    private const int MostText = 500;
    private const int WidestRow = 1000;
    /// <summary>A small archive can unpack to gigabytes, so the unpacked size is checked first.</summary>
    private const long MostUnpacked = 80L * 1024 * 1024;

    public static Outcome<Sheet> Read(byte[] file, string fileName)
    {
        if (file.Length == 0) return Error.Invalid("file_empty", "File");
        if (file.Length > MostBytes) return Error.Invalid("file_large", "File");
        try
        {
            // Trust the content over the name. Old .xls files and renamed files are refused.
            var zip = file is [(byte)'P', (byte)'K', 3, 4, ..];
            return (zip, Path.GetExtension(fileName).ToLowerInvariant()) switch
            {
                (true, ".xlsx") => ReadWorkbook(file),
                (false, ".csv" or ".txt") when !file.Take(8000).Contains((byte)0) => ReadCsv(file),
                _ => Error.Invalid("file_type", "File"),
            };
        }
        catch (Exception e) when (e is InvalidDataException or OpenXmlPackageException or FileFormatException or System.Xml.XmlException or FormatException or IOException)
        {
            return Error.Invalid("file_unreadable", "File");
        }
    }

    private static Outcome<Sheet> ReadCsv(byte[] file)
    {
        string text;
        try { text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(file); }
        catch (DecoderFallbackException) { text = Encoding.Latin1.GetString(file); }
        text = text.TrimStart('\uFEFF');
        var firstLine = text.AsSpan(0, text.IndexOfAny(['\r', '\n']) is >= 0 and var end ? end : text.Length).ToString();
        // Indonesian Excel separates with semicolons, because the comma is its decimal sign.
        var delimiter = new[] { ";", "\t", "," }.MaxBy(d => firstLine.Split(d).Length)!;
        var rows = new List<SheetRow>();
        foreach (var (line, cells) in Split(text, delimiter[0]))
        {
            if (rows.Count > MostRows) return Error.Invalid("file_rows", "File");
            rows.Add(new(line, cells, new string([.. cells.Select(c => c.StartsWith('=') ? 'f' : 't')])));
        }
        return Finish(null, [], rows);
    }

    /// <summary>RFC 4180 records with the line each one starts on. Quoted fields may hold separators, quotes and line breaks.</summary>
    private static IEnumerable<(int Line, string[] Cells)> Split(string text, char separator)
    {
        var (line, start, quoted) = (1, 1, false);
        var cells = new List<string>();
        var cell = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\n' || c == '\r' && (i + 1 == text.Length || text[i + 1] != '\n')) line++;
            if (quoted)
            {
                if (c != '"') cell.Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == '"' && cell.Length == 0) quoted = true;
            else if (c == separator) { cells.Add(cell.ToString()); cell.Clear(); }
            else if (c is '\n' or '\r')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') continue;
                cells.Add(cell.ToString());
                yield return (start, [.. cells]);
                start = line;
                cells.Clear();
                cell.Clear();
            }
            else cell.Append(c);
        }
        if (quoted) throw new FormatException("A quoted field is never closed.");
        if (cell.Length > 0 || cells.Count > 0) { cells.Add(cell.ToString()); yield return (start, [.. cells]); }
    }

    private static Outcome<Sheet> ReadWorkbook(byte[] file)
    {
        using (var archive = new ZipArchive(new MemoryStream(file), ZipArchiveMode.Read))
        {
            if (archive.Entries.Sum(e => e.Length) > MostUnpacked) return Error.Invalid("file_large", "File");
            if (archive.Entries.Any(e => e.FullName.EndsWith("vbaProject.bin", StringComparison.OrdinalIgnoreCase))) return Error.Invalid("file_macros", "File");
        }
        using var document = SpreadsheetDocument.Open(new MemoryStream(file), false);
        var book = document.WorkbookPart!;
        var visible = book.Workbook!.Descendants<DocumentFormat.OpenXml.Spreadsheet.Sheet>().Where(s => s.State is null || s.State.Value == SheetStateValues.Visible).ToList();
        if (visible.Count == 0) return Error.Invalid("file_empty", "File");
        if (SharedText(book) is not { } shared) return Error.Invalid("file_large", "File");
        var rows = new List<SheetRow>();
        using var reader = OpenXmlReader.Create((WorksheetPart)book.GetPartById(visible[0].Id!));
        var (cells, kinds, number, seen) = (new List<string>(), new StringBuilder(), 0, 0);
        void Close() { if (number > 0) rows.Add(new(number, [.. cells], kinds.ToString())); cells.Clear(); kinds.Clear(); }
        while (reader.Read())
        {
            if (!reader.IsStartElement) continue;
            if (reader.ElementType == typeof(Row))
            {
                Close();
                seen = 0;
                if (rows.Count > MostRows) return Error.Invalid("file_rows", "File");
                number = int.TryParse(reader.Attributes.FirstOrDefault(a => a.LocalName == "r").Value, out var given) && given > 0 ? given : rows.Count + 1;
            }
            // One cell at a time. A small file can hold a row of millions of cells, which would fill the memory as a whole.
            else if (reader.ElementType == typeof(Cell) && number > 0)
            {
                if (++seen > WidestRow) return Error.Invalid("file_columns", "File");
                var cell = (Cell)reader.LoadCurrentElement()!;
                var column = ColumnIndex(cell.CellReference?.Value) ?? cells.Count;
                if (column >= MostColumns && string.IsNullOrEmpty(cell.CellValue?.Text)) continue;
                if (column > WidestRow) return Error.Invalid("file_columns", "File");
                while (cells.Count < column) { cells.Add(""); kinds.Append('t'); }
                var (text, kind) = Value(cell, shared);
                cells.Add(text);
                kinds.Append(kind);
            }
        }
        Close();
        return Finish(visible[0].Name?.Value, [.. visible.Skip(1).Select(s => s.Name?.Value ?? "")], rows);
    }

    private static (string, char) Value(Cell cell, List<string> shared)
    {
        if (cell.CellFormula is not null) return (cell.CellValue?.Text ?? "", 'f');
        var type = cell.DataType?.Value;
        if (type == CellValues.SharedString) return (int.TryParse(cell.CellValue?.Text, out var i) && i >= 0 && i < shared.Count ? shared[i] : "", 't');
        if (type == CellValues.InlineString) return (cell.InlineString?.InnerText ?? "", 't');
        if (type is not null && type != CellValues.Number || cell.CellValue is null) return (cell.CellValue?.Text ?? "", 't');
        // Excel stores 0.3 as 0.30000000000000004. Fifteen digits are what it shows and what the person typed.
        return double.TryParse(cell.CellValue.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && Math.Abs(number) < 1e15
            ? (((decimal)number).ToString("0.#############", CultureInfo.InvariantCulture), 'n') : (cell.CellValue.Text, 't');
    }

    private static List<string>? SharedText(WorkbookPart book)
    {
        var texts = new List<string>();
        if (book.SharedStringTablePart is not { } part) return texts;
        using var reader = OpenXmlReader.Create(part);
        while (reader.Read())
            if (reader.ElementType == typeof(SharedStringItem) && reader.IsStartElement)
            {
                if (texts.Count > (MostRows + 1) * MostColumns) return null;
                texts.Add(((SharedStringItem)reader.LoadCurrentElement()!).InnerText);
            }
        return texts;
    }

    private static int? ColumnIndex(string? reference)
    {
        if (reference is null) return null;
        var index = 0;
        foreach (var c in reference.TakeWhile(char.IsAsciiLetterUpper)) index = index * 26 + (c - 'A' + 1);
        return index - 1;
    }

    private static Outcome<Sheet> Finish(string? name, IReadOnlyList<string> ignored, List<SheetRow> rows)
    {
        rows.RemoveAll(r => r.Cells.All(string.IsNullOrWhiteSpace));
        if (rows.Count < 2) return Error.Invalid("file_empty", "File");
        var width = rows.Max(r => r.Cells.Select((c, i) => string.IsNullOrWhiteSpace(c) ? 0 : i + 1).Max());
        if (width > MostColumns) return Error.Invalid("file_columns", "File");
        if (rows.Any(r => r.Cells.Any(c => c.Length > MostText))) return Error.Invalid("file_text", "File");
        // PostgreSQL text cannot hold a NUL, and other control characters never belong in a stock list.
        string[] Shape(SheetRow row) => [.. Enumerable.Range(0, width).Select(i => i < row.Cells.Length ? new string([.. row.Cells[i].Where(c => !char.IsControl(c))]) : "")];
        var headers = Shape(rows[0]);
        return new Sheet(name, ignored, headers, [.. rows.Skip(1).Select(r => new SheetRow(r.RowNo, Shape(r), r.Kinds.PadRight(width, 't')[..width]))]);
    }
}
