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

static void ExpectMongoErrors(string query, string name)
{
    var diagnostics = MongoQueryDiagnostics.Analyze(query);
    if (diagnostics.Count == 0) throw new InvalidOperationException($"Expected Mongo diagnostics for {name}.");
    Console.WriteLine($"PASS diagnoses Mongo {name}: {diagnostics[0].Message}");
}

static void ExpectMongoValid(string query, string name)
{
    var diagnostics = MongoQueryDiagnostics.Analyze(query);
    if (diagnostics.Count != 0) throw new InvalidOperationException($"Unexpected Mongo diagnostics for {name}: {diagnostics[0].Message}");
    Console.WriteLine($"PASS accepts Mongo {name}");
}

ExpectMongoValid("db.orders.find({ status: 'open' })", "find filter");
ExpectMongoValid("db.BatchedAlerts.find({}).limit(1000)", "empty filter with limit");
ExpectMongoValid("db.orders.findOne({ status: 'open' }, { _id: 0 }).limit(10)", "findOne projection and limit");
ExpectMongoValid("db.orders.find({ $or: [{ status: 'open' }, { meta: { code: 2 } }] })", "nested filter documents");
var parsedMongo = MongoQueryDiagnostics.ParseSupportedQuery("db.orders.find({ $or: [{ status: 'open' }, { meta: { code: 2 } }] })");
if (parsedMongo.Collection != "orders" || !parsedMongo.Filter.Contains("$or"))
    throw new InvalidOperationException("Mongo parser did not produce the nested filter for execution.");
Console.WriteLine("PASS Mongo nested filter produces execution BSON");
ExpectMongoValid("db.orders.find({", "incomplete query while typing");
ExpectMongoErrors("db.orders.find({ status: })", "invalid filter expression");
ExpectMongoErrors("db.orders.aggregate([])", "unsupported editor command");
ExpectMongoValid("db.orders.find({ status: 'open' }", "incomplete parenthesized expression while typing");
