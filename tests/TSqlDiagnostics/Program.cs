using CodeBadger.Services;

static void ExpectErrors(string query, string name)
{
    var diagnostics = TSqlDiagnostics.Analyze(query);
    if (diagnostics.Count == 0) throw new InvalidOperationException($"Expected syntax errors for {name}.");
    Console.WriteLine($"PASS detects {name}: {diagnostics[0].Message}");
}

static void ExpectValid(string query, string name)
{
    var diagnostics = TSqlDiagnostics.Analyze(query);
    if (diagnostics.Count != 0) throw new InvalidOperationException($"Unexpected syntax errors for {name}: {diagnostics[0].Message}");
    Console.WriteLine($"PASS accepts {name}");
}

ExpectValid("SELECT [key] FROM dbo.Items", "bracket-quoted reserved identifier");
ExpectValid("SELECT Name FROM dbo.Items WHERE Id = 1", "valid query");
ExpectValid("SELECT * FROM", "incomplete query while typing");
ExpectErrors("SELECT key FROM dbo.Items", "unquoted reserved identifier");
ExpectErrors("SELECT Name FROM dbo.Items WHERE = 1", "invalid predicate");
