using CodeBadger.Models;

foreach (var authentication in Enum.GetValues<AzureSqlAuthentication>())
{
    var source = new DatabaseConnectionProfile
    {
        Id = Guid.NewGuid(), Name = "Azure", Engine = DatabaseEngine.AzureSql,
        Endpoint = "example.database.windows.net", Database = "master", UserName = "user@example.com",
        UseIntegratedSecurity = false, AzureAuthentication = authentication
    };
    var scoped = source.ForDatabase("target");
    if (scoped.Id != source.Id || scoped.Name != source.Name || scoped.Engine != source.Engine ||
        scoped.Endpoint != source.Endpoint || scoped.Database != "target" || scoped.UserName != source.UserName ||
        scoped.UseIntegratedSecurity != source.UseIntegratedSecurity || scoped.AzureAuthentication != authentication ||
        source.Database != "master")
        throw new InvalidOperationException($"Database profile lost connection settings for {authentication}.");
}

Console.WriteLine("Database profile scoping preserves all authentication settings.");
