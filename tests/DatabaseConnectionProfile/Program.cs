using CodeBadger.Models;

foreach (var authentication in Enum.GetValues<AzureSqlAuthentication>())
{
    var source = new DatabaseConnectionProfile
    {
        Id = Guid.NewGuid(), Name = "Azure", Engine = DatabaseEngine.AzureSql,
        Endpoint = "example.database.windows.net", Database = "master", UserName = "user@example.com",
        UseIntegratedSecurity = false, AzureAuthentication = authentication,
        Scope = DatabaseConnectionScope.Group, GroupId = Guid.NewGuid(), Folder = "Production"
    };
    var scoped = source.ForDatabase("target");
    if (scoped.Id != source.Id || scoped.Name != source.Name || scoped.Engine != source.Engine ||
        scoped.Endpoint != source.Endpoint || scoped.Database != "target" || scoped.UserName != source.UserName ||
        scoped.UseIntegratedSecurity != source.UseIntegratedSecurity || scoped.AzureAuthentication != authentication ||
        scoped.Scope != source.Scope || scoped.GroupId != source.GroupId || scoped.Folder != source.Folder ||
        source.Database != "master")
        throw new InvalidOperationException($"Database profile lost connection settings for {authentication}.");
}

Console.WriteLine("Database profile scoping preserves all authentication settings.");

using var table = new System.Data.DataTable();
for (var column = 0; column < 105; column++) table.Columns.Add($"Column{column}", typeof(string));
var longValue = new string('x', 12_000);
for (var row = 0; row < 750; row++)
{
    var values = new object[105];
    for (var column = 0; column < values.Length; column++) values[column] = $"{row}:{column}";
    if (row == 749) values[104] = longValue;
    table.Rows.Add(values);
}
using var reader = table.CreateDataReader();
var result = await DatabaseResultReader.ReadAsync(reader);
if (result.Rows.Count != 750 || result.Columns.Count != 105 || result.Rows[749][104] != longValue)
    throw new InvalidOperationException("Query results were truncated.");
Console.WriteLine("Query results retain all rows, columns and cell contents.");
