using System.IO.Compression;
using System.Text;
using System.Xml;

namespace CodeBadger.Services;

/// <summary>Writes query results as a minimal Office Open XML workbook.</summary>
public static class DatabaseExcelExport
{
    private const string SpreadsheetNamespace = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string RelationshipNamespace = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    public static void Write(Stream output, IReadOnlyList<string> columns, IReadOnlyList<IReadOnlyList<string?>> rows)
    {
        if (columns.Count > 16_384 || rows.Count > 1_048_575)
            throw new InvalidOperationException("Results exceed Excel's worksheet limits (16,384 columns and 1,048,576 rows including the header).");

        using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        WriteXml(archive, "[Content_Types].xml", writer =>
        {
            writer.WriteStartElement("Types", "http://schemas.openxmlformats.org/package/2006/content-types");
            WriteContentType(writer, "Default", "Extension", "rels", "application/vnd.openxmlformats-package.relationships+xml");
            WriteContentType(writer, "Default", "Extension", "xml", "application/xml");
            WriteContentType(writer, "Override", "PartName", "/xl/workbook.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml");
            WriteContentType(writer, "Override", "PartName", "/xl/worksheets/sheet1.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml");
            writer.WriteEndElement();
        });
        WriteXml(archive, "_rels/.rels", writer =>
            WriteRelationship(writer, "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument", "xl/workbook.xml"));
        WriteXml(archive, "xl/workbook.xml", writer =>
        {
            writer.WriteStartElement("workbook", SpreadsheetNamespace);
            writer.WriteStartElement("sheets", SpreadsheetNamespace);
            writer.WriteStartElement("sheet", SpreadsheetNamespace);
            writer.WriteAttributeString("name", "Results");
            writer.WriteAttributeString("sheetId", "1");
            writer.WriteAttributeString("r", "id", RelationshipNamespace, "rId1");
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();
        });
        WriteXml(archive, "xl/_rels/workbook.xml.rels", writer =>
            WriteRelationship(writer, "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet", "worksheets/sheet1.xml"));
        WriteXml(archive, "xl/worksheets/sheet1.xml", writer =>
        {
            writer.WriteStartElement("worksheet", SpreadsheetNamespace);
            writer.WriteStartElement("sheetData", SpreadsheetNamespace);
            WriteRow(writer, columns);
            foreach (var row in rows) WriteRow(writer, row);
            writer.WriteEndElement();
            writer.WriteEndElement();
        });
    }

    private static void WriteXml(ZipArchive archive, string path, Action<XmlWriter> write)
    {
        using var stream = archive.CreateEntry(path, CompressionLevel.Optimal).Open();
        using var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false), CloseOutput = false });
        writer.WriteStartDocument();
        write(writer);
        writer.WriteEndDocument();
    }

    private static void WriteContentType(XmlWriter writer, string element, string key, string value, string contentType)
    {
        writer.WriteStartElement(element, "http://schemas.openxmlformats.org/package/2006/content-types");
        writer.WriteAttributeString(key, value);
        writer.WriteAttributeString("ContentType", contentType);
        writer.WriteEndElement();
    }

    private static void WriteRelationship(XmlWriter writer, string type, string target)
    {
        const string ns = "http://schemas.openxmlformats.org/package/2006/relationships";
        writer.WriteStartElement("Relationships", ns);
        writer.WriteStartElement("Relationship", ns);
        writer.WriteAttributeString("Id", "rId1");
        writer.WriteAttributeString("Type", type);
        writer.WriteAttributeString("Target", target);
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static void WriteRow(XmlWriter writer, IReadOnlyList<string?> values)
    {
        writer.WriteStartElement("row", SpreadsheetNamespace);
        foreach (var value in values)
        {
            if (value is null)
            {
                writer.WriteStartElement("c", SpreadsheetNamespace);
                writer.WriteEndElement();
                continue;
            }
            if (value.Length > 32_767)
                throw new InvalidOperationException("A result value exceeds Excel's limit of 32,767 characters per cell.");
            writer.WriteStartElement("c", SpreadsheetNamespace);
            writer.WriteAttributeString("t", "inlineStr");
            writer.WriteStartElement("is", SpreadsheetNamespace);
            writer.WriteStartElement("t", SpreadsheetNamespace);
            writer.WriteAttributeString("xml", "space", "http://www.w3.org/XML/1998/namespace", "preserve");
            writer.WriteString(value);
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();
        }
        writer.WriteEndElement();
    }
}
