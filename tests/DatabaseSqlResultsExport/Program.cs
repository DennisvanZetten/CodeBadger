using CodeBadger.Models;
using CodeBadger.Services;

var repository = Path.Combine(Path.GetTempPath(), "codebadger-sql-export-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(Path.Combine(repository, ".git", "info"));
try
{
    var columns = Enumerable.Range(1, 24).Select(index => $"Column{index}").ToArray();
    var rows = Enumerable.Range(1, 101)
        .Select(row => (IReadOnlyList<string?>)columns.Select(column => $"{column}-row-{row}").ToArray())
        .ToArray();
    var result = new DatabaseQueryResult { Columns = columns, Rows = rows };
    var exporter = new RepositorySqlResultsExportService();

    var json = await exporter.ExportAsync(repository, result, "json");
    var jsonText = await File.ReadAllTextAsync(json.FullPath);
    if (!jsonText.Contains("Column24-row-101", StringComparison.Ordinal) || json.RowCount != 101 || json.ColumnCount != 24)
        throw new Exception("JSON export did not preserve the complete result set.");

    var csv = await exporter.ExportAsync(repository, result, "csv");
    var csvLines = await File.ReadAllLinesAsync(csv.FullPath);
    if (csvLines.Length != 102 || !csvLines[^1].Contains("Column24-row-101", StringComparison.Ordinal))
        throw new Exception("CSV export did not preserve every result row and column.");

    var mongo = await exporter.ExportAsync(repository,
        new DatabaseQueryResult { MongoDocuments = ["{ \"_id\": 1 }", "{ \"_id\": 2 }"] }, "json");
    var mongoText = await File.ReadAllTextAsync(mongo.FullPath);
    using var mongoJson = System.Text.Json.JsonDocument.Parse(mongoText);
    if (!mongoJson.RootElement.GetProperty("documents")[1].GetString()!.Contains("\"_id\": 2", StringComparison.Ordinal) || mongo.RowCount != 2)
        throw new Exception("MongoDB document export did not preserve the complete result set.");

    var exclude = await File.ReadAllTextAsync(Path.Combine(repository, ".git", "info", "exclude"));
    if (!exclude.Contains("/.codebadger-temp/database-shares/", StringComparison.Ordinal))
        throw new Exception("Database share exports were not added to the repository's local Git exclude.");
    Console.WriteLine("Complete database results CSV/JSON export checks passed.");
}
finally
{
    Directory.Delete(repository, recursive: true);
}
