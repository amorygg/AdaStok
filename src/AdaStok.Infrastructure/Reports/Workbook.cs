using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace AdaStok.Infrastructure.Reports;

/// <summary>
/// Writes an .xlsx file row by row to a temporary file, so its size never decides how much memory the server needs.
/// Text cells are marked as text. A code keeps its leading zeros, and a name that starts with = is never a formula.
/// </summary>
public sealed class Workbook : IDisposable
{
    private const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Links = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string Package = "http://schemas.openxmlformats.org/package/2006/";
    private static readonly XmlWriterSettings Settings = new() { Encoding = new UTF8Encoding(false), CloseOutput = true };

    private readonly FileStream _file = TemporaryFile.Create();
    private readonly ZipArchive _zip;
    private readonly List<string> _sheets = [];
    private readonly TimeZoneInfo _zone;
    private XmlWriter? _sheet;
    private int _row;
    private int _columns;

    public Workbook(TimeZoneInfo zone) => (_zone, _zip) = (zone, new ZipArchive(_file, ZipArchiveMode.Create, leaveOpen: true));

    public void Begin(string name, IReadOnlyList<(string Title, int Width)> columns)
    {
        End();
        // Excel refuses these characters and more than 31 of any kind.
        name = new string([.. name.Where(c => !"[]:*?/\\'".Contains(c))]);
        _sheets.Add(name.Length > 31 ? name[..31] : name);
        (_row, _columns) = (0, columns.Count);
        _sheet = Open($"xl/worksheets/sheet{_sheets.Count}.xml");
        _sheet.WriteStartElement("worksheet", Main);
        _sheet.WriteRaw("<sheetViews><sheetView workbookViewId=\"0\"><pane ySplit=\"1\" topLeftCell=\"A2\" activePane=\"bottomLeft\" state=\"frozen\"/></sheetView></sheetViews><cols>");
        for (var i = 0; i < columns.Count; i++) _sheet.WriteRaw($"<col min=\"{i + 1}\" max=\"{i + 1}\" width=\"{columns[i].Width}\" customWidth=\"1\"/>");
        _sheet.WriteRaw("</cols>");
        _sheet.WriteStartElement("sheetData");
        Write(columns.Select(c => (object?)c.Title), header: true);
    }

    public void Row(IEnumerable<object?> cells) => Write(cells, header: false);

    /// <summary>Finishes the file and hands it over, ready to be read. Closing it deletes it.</summary>
    public Stream Finish()
    {
        End();
        WritePart("xl/styles.xml", w =>
        {
            w.WriteStartElement("styleSheet", Main);
            w.WriteRaw("""
                <numFmts count="2"><numFmt numFmtId="164" formatCode="d\ mmm\ yyyy"/><numFmt numFmtId="165" formatCode="d\ mmm\ yyyy\ hh:mm"/></numFmts>
                <fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><name val="Calibri"/></font></fonts>
                <fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills>
                <borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders>
                <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
                <cellXfs count="5"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="49" fontId="1" fillId="0" borderId="0" xfId="0" applyNumberFormat="1" applyFont="1"/><xf numFmtId="49" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/><xf numFmtId="164" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/><xf numFmtId="165" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/></cellXfs>
                """);
            w.WriteEndElement();
        });
        WritePart("xl/workbook.xml", w =>
        {
            w.WriteStartElement("workbook", Main);
            w.WriteStartElement("sheets");
            for (var i = 0; i < _sheets.Count; i++)
            {
                w.WriteStartElement("sheet");
                w.WriteAttributeString("name", _sheets[i]);
                w.WriteAttributeString("sheetId", $"{i + 1}");
                w.WriteAttributeString("id", Links, $"rId{i + 1}");
                w.WriteEndElement();
            }
            w.WriteEndElement();
            w.WriteEndElement();
        });
        WritePart("xl/_rels/workbook.xml.rels", w => Relations(w, [.. _sheets.Select((_, i) => ($"rId{i + 1}", "worksheet", $"worksheets/sheet{i + 1}.xml")), ("rIdS", "styles", "styles.xml")]));
        WritePart("_rels/.rels", w => Relations(w, [("rId1", "officeDocument", "xl/workbook.xml")]));
        WritePart("[Content_Types].xml", w =>
        {
            const string sheetMl = "application/vnd.openxmlformats-officedocument.spreadsheetml.";
            w.WriteStartElement("Types", Package + "content-types");
            w.WriteRaw("<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/>");
            w.WriteRaw($"<Override PartName=\"/xl/workbook.xml\" ContentType=\"{sheetMl}sheet.main+xml\"/><Override PartName=\"/xl/styles.xml\" ContentType=\"{sheetMl}styles+xml\"/>");
            for (var i = 1; i <= _sheets.Count; i++) w.WriteRaw($"<Override PartName=\"/xl/worksheets/sheet{i}.xml\" ContentType=\"{sheetMl}worksheet+xml\"/>");
            w.WriteEndElement();
        });
        _zip.Dispose();
        _file.Position = 0;
        return _file;
    }

    /// <summary>After <see cref="Finish"/> the file belongs to its reader. This removes one that was never finished.</summary>
    public void Dispose()
    {
        try { _sheet?.Dispose(); _zip.Dispose(); }
        finally { _file.Dispose(); }
    }

    private void End()
    {
        if (_sheet is null) return;
        _sheet.WriteEndElement();
        if (_row > 1) _sheet.WriteRaw($"<autoFilter ref=\"A1:{Letters(_columns)}{_row}\"/>");
        _sheet.WriteEndElement();
        _sheet.Dispose();
        _sheet = null;
    }

    private void Write(IEnumerable<object?> cells, bool header)
    {
        var sheet = _sheet ?? throw new InvalidOperationException("Begin a sheet first.");
        sheet.WriteStartElement("row");
        sheet.WriteAttributeString("r", $"{++_row}");
        var column = 0;
        foreach (var cell in cells)
        {
            column++;
            var (type, style, value) = cell switch
            {
                null or "" => (null, 0, null),
                // Excel keeps 15 digits. A longer number stays exact as text.
                decimal n when n.ToString("0.######", CultureInfo.InvariantCulture) is var exact => exact.Count(char.IsAsciiDigit) > 15 ? ("inlineStr", 2, exact) : ("n", 0, exact),
                int n => ("n", 0, n.ToString(CultureInfo.InvariantCulture)),
                DateOnly d => ("n", 3, d.ToDateTime(TimeOnly.MinValue).ToOADate().ToString(CultureInfo.InvariantCulture)),
                DateTimeOffset t => ("n", 4, TimeZoneInfo.ConvertTime(t, _zone).DateTime.ToOADate().ToString(CultureInfo.InvariantCulture)),
                _ => ("inlineStr", header ? 1 : 2, new string([.. cell.ToString()!.Where(c => XmlConvert.IsXmlChar(c) || char.IsSurrogate(c))])),
            };
            if (type is null) continue;
            sheet.WriteStartElement("c");
            sheet.WriteAttributeString("r", $"{Letters(column)}{_row}");
            if (style > 0) sheet.WriteAttributeString("s", $"{style}");
            sheet.WriteAttributeString("t", type);
            if (type == "n") sheet.WriteElementString("v", value);
            else
            {
                sheet.WriteStartElement("is");
                sheet.WriteStartElement("t");
                sheet.WriteAttributeString("xml", "space", null, "preserve");
                sheet.WriteString(value);
                sheet.WriteEndElement();
                sheet.WriteEndElement();
            }
            sheet.WriteEndElement();
        }
        sheet.WriteEndElement();
    }

    private static string Letters(int column) => column <= 26 ? $"{(char)('A' + column - 1)}" : $"{Letters((column - 1) / 26)}{(char)('A' + (column - 1) % 26)}";

    private XmlWriter Open(string part) => XmlWriter.Create(_zip.CreateEntry(part, CompressionLevel.Fastest).Open(), Settings);

    private void WritePart(string part, Action<XmlWriter> write)
    {
        using var writer = Open(part);
        write(writer);
    }

    private static void Relations(XmlWriter writer, IEnumerable<(string Id, string Type, string Target)> links)
    {
        writer.WriteStartElement("Relationships", Package + "relationships");
        foreach (var (id, type, target) in links) writer.WriteRaw($"<Relationship Id=\"{id}\" Type=\"{Links}/{type}\" Target=\"{target}\"/>");
        writer.WriteEndElement();
    }
}

/// <summary>Business data waits on disk only while it is being sent. The system deletes the file when it is closed, also after a crash.</summary>
internal static class TemporaryFile
{
    public static FileStream Create() => new(Path.Combine(Path.GetTempPath(), $"adastok-{Guid.NewGuid():N}.tmp"), new FileStreamOptions
    {
        Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None, BufferSize = 64 * 1024, Options = FileOptions.DeleteOnClose | FileOptions.SequentialScan,
    });
}
