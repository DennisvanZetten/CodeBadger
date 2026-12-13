using System.IO.Compression;
using System.Xml.Linq;
using CodeBadger.Services;

using var output = new MemoryStream();
DatabaseExcelExport.Write(output, ["Name", "Value", "Empty"],
    [new string?[] { "A&B <tag>", "=1+1", null }, new string?[] { " spaces ", "é\nline", "" }]);
output.Position = 0;
using var zip = new ZipArchive(output, ZipArchiveMode.Read);
string[] required = ["[Content_Types].xml", "_rels/.rels", "xl/workbook.xml", "xl/_rels/workbook.xml.rels", "xl/worksheets/sheet1.xml"];
foreach (var path in required)
    if (zip.GetEntry(path) is null) throw new Exception($"Missing {path}");
using var sheetStream = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
var document = XDocument.Load(sheetStream);
XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
var sheetRows = document.Descendants(ns + "row").ToArray();
if (sheetRows.Length != 3) throw new Exception("Unexpected row count");
var cells = sheetRows[1].Elements(ns + "c").ToArray();
if ((string?)cells[0].Element(ns + "is")?.Element(ns + "t") != "A&B <tag>" ||
    (string?)cells[1].Element(ns + "is")?.Element(ns + "t") != "=1+1" ||
    cells[1].Attribute("t")?.Value != "inlineStr" || cells[2].Element(ns + "is") is not null)
    throw new Exception("Cell values or text types did not round-trip");
if ((string?)sheetRows[2].Elements(ns + "c").First().Element(ns + "is")?.Element(ns + "t") != " spaces ")
    throw new Exception("Whitespace was not preserved");
Console.WriteLine("XLSX export checks passed.");
