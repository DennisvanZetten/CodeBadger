using CodeBadger.Services;
using MongoDB.Bson;

var literalNewline = "{\"message\":\"I will explain\nthis query\",\"query\":\"SELECT *\nFROM dbo.Test\",\"questions\":[],\"dataRequests\":[]}";
var parsed = AiSqlResponseParser.Parse(literalNewline);
if (parsed.Message != "I will explain\nthis query" || parsed.Query != "SELECT *\nFROM dbo.Test")
    throw new Exception("Literal newlines in model JSON strings were not preserved.");

var valid = AiSqlResponseParser.Parse("{\"message\":\"A \\\"quote\\\"\",\"query\":\"SELECT\\n1\",\"dataRequests\":[{\"objectName\":\"dbo.Test\",\"columns\":[\"Id\"],\"reason\":\"inspect\"}]}");
if (valid.Message != "A \"quote\"" || valid.Query != "SELECT\n1" || valid.DataRequests?.Single().Columns.Single() != "Id")
    throw new Exception("Valid JSON or data requests changed.");

var plain = AiSqlResponseParser.Parse("Please specify the desired period.");
if (plain.Message != "Please specify the desired period.") throw new Exception("Plain text response was not retained.");

var embeddedScripts = "Drie lijsten.\n\n### Verwijderen\n```sql\nBEGIN TRANSACTION;\nDELETE FROM dbo.Test WHERE Id = 1;\nCOMMIT;\n```\n\n### Aanmaken\n```tsql\nINSERT INTO dbo.Test (Id) VALUES (2);\n```\n\nControleer eerst.";
var separate = AiSqlResponseParser.Parse(System.Text.Json.JsonSerializer.Serialize(new { message = embeddedScripts, query = "" }));
if (separate.Message!.Contains("DELETE FROM") || separate.Message.Contains("```") || !separate.Message.Contains("Controleer eerst.") ||
    separate.Query != "BEGIN TRANSACTION;\nDELETE FROM dbo.Test WHERE Id = 1;\nCOMMIT;\n\nINSERT INTO dbo.Test (Id) VALUES (2);")
    throw new Exception("Embedded scripts were not separated into the copyable query field in order.");
var plainScripts = AiSqlResponseParser.Parse(embeddedScripts);
if (plainScripts.Query != separate.Query) throw new Exception("Plain Markdown query response was not normalized.");
var duplicateScript = AiSqlResponseParser.Parse("{\"message\":\"```sql\\nSELECT 1;\\n```\",\"query\":\"SELECT 1;\"}");
if (duplicateScript.Query != "SELECT 1;") throw new Exception("The same script was duplicated.");
var wrappedJson = AiSqlResponseParser.Parse("```json\n{\"message\":\"Uitleg\",\"query\":\"```sql\\nSELECT 1;\\n```\"}\n```");
if (wrappedJson.Message != "Uitleg" || wrappedJson.Query != "SELECT 1;") throw new Exception("Provider presentation fences were not removed.");
var rawSql = AiSqlResponseParser.Parse("-- Controle\nSELECT * FROM dbo.Test;");
if (rawSql.Message != "" || rawSql.Query != "-- Controle\nSELECT * FROM dbo.Test;") throw new Exception("Raw SQL was left in the explanation.");
var otherCode = AiSqlResponseParser.Parse("Voorbeeld:\n```python\nprint('hello')\n```");
if (otherCode.Query != "" || !otherCode.Message!.Contains("print")) throw new Exception("Non-query code was incorrectly made executable.");
var mongoCode = AiSqlResponseParser.Parse("Zo lees je:\n```javascript\ndb.items.find({});\n```");
if (mongoCode.Query != "db.items.find({});") throw new Exception("MongoDB commands were not separated.");
foreach (var explanation in new[] { "Begin met controleren.", "With these fields we can compare records.", "Select the database first.", "Update your selection first." })
    if (AiSqlResponseParser.Parse(explanation).Query != "") throw new Exception("Ordinary explanation was mistaken for a query.");

var correctionScript = "-- DELETE en UPDATE\nSET XACT_ABORT ON;\nBEGIN TRY\nBEGIN TRANSACTION;\nDELETE FROM dbo.OrderActors WHERE ServicePointCode = N'SP00000001' AND Name = N'O''Brien {voorbeeld}' AND LNumberStibat IS NULL;\nUPDATE dbo.OrderActors SET LNumberStibat = N'L050017' WHERE ServicePointCode = N'SP00057918' AND LNumberStibat IS NULL;\nCOMMIT TRANSACTION;\nEND TRY\nBEGIN CATCH\nIF XACT_STATE() <> 0 ROLLBACK TRANSACTION;\nTHROW;\nEND CATCH;";
var correctionEnvelope = System.Text.Json.JsonSerializer.Serialize(new {
    message = "83 overbodige OrderActors en 3 afwijkende waarden. Controleer vóór uitvoering.",
    query = correctionScript, questions = Array.Empty<string>(), schemaRequests = Array.Empty<string>(),
    dataRequests = Array.Empty<object>(), comparison = (object?)null });
foreach (var mixed in new[] {
    "De vorige reactie behandelde alleen de INSERTs.\n\n" + correctionEnvelope,
    "De vorige reactie behandelde alleen de INSERTs.\n\n```json\n" + correctionEnvelope + "\n```",
    "Uitleg met een { losse accolade }.\n" + correctionEnvelope })
{
    var correction = AiSqlResponseParser.Parse(mixed);
    if (correction.Query != correctionScript || correction.Message!.Contains("\"query\"") ||
        !correction.Message.StartsWith("83 overbodige") || correction.DataRequests!.Count != 0)
        throw new Exception("Prose followed by a JSON response did not produce a separate exact correction script.");
}
var embeddedAction = AiSqlResponseParser.Parse("Ik vraag metadata op.\n{\"message\":\"\",\"schemaRequests\":[\"source-id\"]}");
if (embeddedAction.SchemaRequests!.Single() != "source-id" || embeddedAction.Message != "Ik vraag metadata op.")
    throw new Exception("Embedded response actions or fallback explanation were lost.");
var unrelatedJson = "Dit is een gegevensvoorbeeld:\n{\"name\":\"Example\",\"value\":123}";
if (AiSqlResponseParser.Parse(unrelatedJson).Message != unrelatedJson)
    throw new Exception("Unrelated JSON was mistaken for a response envelope.");
try
{
    AiSqlResponseParser.Parse("Uitleg\n{\"message\":\"Correcties\",\"query\":\"DELETE FROM dbo.Test;\"");
    throw new Exception("Truncated embedded JSON should fail rather than appear as query text.");
}
catch (InvalidOperationException) { }

try
{
    AiSqlResponseParser.Parse("{\"message\":\"hi\",\"dataRequests\":[{\"objectName\":\"dbo.Test\",\"columns\":[\"Id\"]}");
    throw new Exception("Malformed data request was accepted.");
}
catch (InvalidOperationException) { }

var store = new RepositorySqlAiSessionStore();
var activitySession = new RepositorySqlAiSession();
using (activitySession.BeginActivity(SqlAiActivity.RequestingAi))
{
    using (activitySession.BeginActivity(SqlAiActivity.ReadingData))
        if (!activitySession.Generating || activitySession.Activity != SqlAiActivity.ReadingData)
            throw new Exception("Nested AI activity did not stay visible.");
    try { activitySession.BeginActivity(SqlAiActivity.RequestingAi, root: true); throw new Exception("Concurrent AI turns must be rejected."); }
    catch (InvalidOperationException exception) when (exception.Message.Contains("already in progress")) { }
    if (!activitySession.Generating || activitySession.Activity == SqlAiActivity.None)
        throw new Exception("Finishing a nested operation incorrectly ended the outer AI turn.");
}
if (activitySession.Generating || activitySession.Activity != SqlAiActivity.None)
    throw new Exception("AI activity remained active after the turn finished.");
activitySession.ShowComparisonDetailsApproval = true;
if (!activitySession.ShowComparisonDetailsApproval) throw new Exception("Comparison approval state was lost.");
var repository = Guid.NewGuid();
var firstTab = Guid.NewGuid();
var secondTab = Guid.NewGuid();
var profile = Guid.NewGuid();
var session = store.Get(repository, firstTab, profile, "db");
session.Conversation.Add(new SqlAiConversationMessage(true, "Find customers"));
session.Conversation.Add(new SqlAiConversationMessage(false, "Here is the query", "SELECT 1"));
var source = new SqlAiSourceKey(profile, "db");
var otherSource = new SqlAiSourceKey(Guid.NewGuid(), "db");
var comparisonPlan = new AiSqlComparisonPlan(new(source.Id, "dbo.OrderActors", ["ServicePointCode"]),
    new(otherSource.Id, "dbo.ServicePoints", ["Code"]));
var broadRequest = new SqlAiPendingDataRequest([
    new(source, "left", "dbo.OrderActors", ["LNumberStibat", "ServicePointCode"], "compare"),
    new(otherSource, "right", "dbo.ServicePoints", ["Code", "Name", "LNumberStibat"], "compare")], "provider");
var narrowedRequest = SqlAiComparisonRequestValidator.Validate(broadRequest, comparisonPlan);
if (!narrowedRequest.Selections[0].Columns.SequenceEqual(["ServicePointCode", "LNumberStibat"]) ||
    !narrowedRequest.Selections[1].Columns.SequenceEqual(["Code", "Name", "LNumberStibat"]) || broadRequest.Selections[1].Columns.Count != 3)
    throw new Exception("Comparison must retain requested correction values with keys first, without mutating the original.");
var valuePlan = comparisonPlan with { CompareColumns = [new("LNumberStibat", "LNumberStibat")] };
SqlAiComparisonRequestValidator.Validate(broadRequest, valuePlan);
try
{
    SqlAiComparisonRequestValidator.Validate(broadRequest, valuePlan with { CompareColumns = [new("Name", "Name")] });
    throw new Exception("Unrequested comparison fields were approved.");
}
catch (InvalidOperationException exception) when (exception.Message.Contains("Compared fields")) { }
try
{
    var badPlan = comparisonPlan with { Right = comparisonPlan.Right with { Keys = ["Missing"] } };
    SqlAiComparisonRequestValidator.Validate(broadRequest, badPlan);
    throw new Exception("An unrequested key was accepted.");
}
catch (InvalidOperationException exception) when (exception.Message.Contains("must be included")) { }
session.SelectedSources.Add(otherSource);
session.AutomaticDataSources[otherSource] = "connection identity";
session.ApprovedDataScope[(source, "dbo.Customer")] = ["Id"];
session.ApprovedDataContext = "secret row value";
if (!ReferenceEquals(session, store.Get(repository, firstTab, profile, "db")))
    throw new Exception("Reopening a query did not restore its in-memory session.");
if (store.Get(repository, secondTab, profile, "db").Conversation.Count != 0 ||
    store.Get(repository, firstTab, profile, "other").ApprovedDataScope.Count != 0)
    throw new Exception("Conversation or consent leaked across query tabs or databases.");
var snapshot = store.Snapshot(repository, firstTab);
var json = System.Text.Json.JsonSerializer.Serialize(snapshot);
if (json.Contains("secret row value") || json.Contains("ApprovedDataScope") || json.Contains("connection identity"))
    throw new Exception("Data or consent was persisted with the conversation.");
var restoredStore = new RepositorySqlAiSessionStore();
restoredStore.Restore(repository, firstTab, System.Text.Json.JsonSerializer.Deserialize<List<RepositorySqlAiConversationSnapshot>>(json)!);
var restored = restoredStore.Get(repository, firstTab, profile, "db");
if (restored.Conversation.Count != 2 || restored.Conversation[1].Query != "SELECT 1" || restored.ApprovedDataScope.Count != 0 || restored.AutomaticDataSources.Count != 0 || !restored.SelectedSources.Contains(otherSource))
    throw new Exception("Conversation history was not restored correctly.");
if (session.ApprovedDataScope.ContainsKey((otherSource, "dbo.Customer")))
    throw new Exception("Data consent leaked across sources.");
var multiSource = AiSqlResponseParser.Parse("{\"message\":\"Compare\",\"dataRequests\":[{\"sourceId\":\"" + otherSource.Id + "\",\"objectName\":\"dbo.Customer\",\"columns\":[\"Id\"],\"reason\":\"compare\"}]}");
if (multiSource.DataRequests!.Single().SourceId != otherSource.Id)
    throw new Exception("Data request source was not parsed.");
var sources = new[]
{
    new AiSqlPromptSource(source.Id, "Primary", "db", "SqlServer", true, "FIRST_SCHEMA " + new string('a', 16000)),
    new AiSqlPromptSource(otherSource.Id, "Second", "db", "SqlServer", false, "SECOND_SCHEMA " + new string('b', 16000))
};
var catalog = new[] { new AiSqlCatalogConnection("Primary", "SqlServer", true, [new AiSqlCatalogDatabase(source.Id, "db", true), new AiSqlCatalogDatabase(otherSource.Id, "other-db", false)]), new AiSqlCatalogConnection("Offline", "AzureSql", false, []) };
var prompt = AiSqlPromptBuilder.Build(2048, sources, catalog, "Compare these databases", new string('c', 25000), "APPROVED_ROWS", "", "", "", "Follow-up instructions");
if (prompt.Length > 8192 || !prompt.Contains(source.Id) || !prompt.Contains(otherSource.Id) ||
    !prompt.Contains("FIRST_SCHEMA") || !prompt.Contains("SECOND_SCHEMA") || !prompt.Contains("APPROVED_ROWS") ||
    !prompt.Contains("Compare these databases") || !prompt.Contains("Follow-up instructions") || !prompt.Contains("other-db") || !prompt.Contains("Offline"))
    throw new Exception("SQL prompt lost required context or fair per-source schema under the input limit.");
try
{
    AiSqlPromptBuilder.Build(2048, sources, catalog, "Compare", "", new string('x', 10000), "", "", "", "");
    throw new Exception("Oversized approved rows were silently truncated.");
}
catch (InvalidOperationException) { }
var schemaPlan = AiSqlResponseParser.Parse("{\"message\":\"\",\"schemaRequests\":[\"" + otherSource.Id + "\"]}");
if (schemaPlan.SchemaRequests!.Single() != otherSource.Id || schemaPlan.DataRequests!.Count != 0)
    throw new Exception("Schema exploration request was not parsed independently of data requests.");
var limitedContext = new AiSqlDataContextLimit(12);
limitedContext.AppendLine("first");
try { limitedContext.AppendLine("this is too large"); throw new Exception("Oversized raw data was accepted."); }
catch (AiSqlDataTooLargeException) { }
if (limitedContext.ToString().Contains("this is too large")) throw new Exception("Oversized row was partially retained.");
var temp = Path.Combine(Path.GetTempPath(), "codebadger-comparison-test-" + Guid.NewGuid().ToString("N"));
try
{
    static async IAsyncEnumerable<object?[]> Rows(IEnumerable<object?> values)
    {
        foreach (var value in values) { yield return [value]; await Task.Yield(); }
    }
    static async IAsyncEnumerable<object?[]> Records(params object?[][] rows)
    {
        foreach (var row in rows) { yield return row; await Task.Yield(); }
    }
    var valueFields = new SqlAiLocalComparison.Fields(1, 1, 3, 3, [(2, 2)]);
    var valuesResult = await SqlAiLocalComparison.CompareAsync(temp,
        Records(["delete", "Old", null], ["same", "A", "123"], ["null-empty", "B", null], ["spaces", "C", " "], [null, "No key", "x"]),
        Records(["insert", "O'Brien", "9"], ["same", "Other name", "123"], ["null-empty", "B", ""], ["spaces", "C", ""]), fields: valueFields);
    if (valuesResult.ChangedRows != 2 || valuesResult.Records is not { } differences || differences.LeftOnly.Count != 1 ||
        differences.RightOnly.Count != 1 || differences.Changed.Count != 2 || differences.RightOnly[0][1] != "s:O'Brien" ||
        valuesResult.LeftNullKeys != 1 || differences.Changed.All(row => row.Left[2] is not null))
        throw new Exception("Complete missing and changed record values or exact NULL/empty/space semantics were lost.");
    var valuesJson = System.Text.Json.JsonSerializer.Serialize(valuesResult);
    if (valuesJson.Contains("O'Brien") || valuesJson.Contains("Records") || !valuesJson.Contains("ChangedRows"))
        throw new Exception("Record values leaked into aggregate counts.");
    var duplicateValues = await SqlAiLocalComparison.CompareAsync(temp,
        Records(["a", "A", "1"], ["a", "B", "2"]), Records(["a", "A", "3"]), fields: valueFields);
    if (duplicateValues.Records is not null || duplicateValues.LeftDuplicateKeys != 1)
        throw new Exception("Ambiguous duplicate records must not produce correction details.");
    var largeDifferences = await SqlAiLocalComparison.CompareAsync(temp,
        Records(["a", new string('x', 1000001), "1"]), Records(), fields: valueFields);
    if (largeDifferences.Records is not null || largeDifferences.LeftUnmatched != 1)
        throw new Exception("Oversized details were silently truncated.");
    static async IAsyncEnumerable<object?[]> ProductionSizeRows(int start, int count, bool right)
    {
        foreach (var index in Enumerable.Range(start, count))
        {
            yield return [index, "Name " + index, right && index == 100 ? "corrected" : "value"];
            if (index % 1000 == 0) await Task.Yield();
        }
    }
    var productionSize = await SqlAiLocalComparison.CompareAsync(temp,
        ProductionSizeRows(0, 32245, false), ProductionSizeRows(83, 32194, true), fields: valueFields);
    if (productionSize.LeftMatched != 32162 || productionSize.LeftUnmatched != 83 || productionSize.RightUnmatched != 32 ||
        productionSize.ChangedRows != 1 || productionSize.Records?.LeftOnly.Count != 83 ||
        productionSize.Records.RightOnly.Count != 32 || productionSize.Records.Changed.Count != 1)
        throw new Exception("Production-sized comparison failed to retain all 83 deletions, 32 inserts and value updates.");
    try
    {
        await SqlAiLocalComparison.CompareAsync(temp, Records(["a", new string('x', 16000001), "1"]), Records(), fields: valueFields);
        throw new Exception("Oversized local values must fail rather than use partial data.");
    }
    catch (InvalidOperationException exception) when (exception.Message.Contains("memory limit")) { }
    if (Directory.EnumerateFileSystemEntries(temp).Any()) throw new Exception("Temporary data remained after local memory overflow.");
    var left = Enumerable.Range(0, 1000).Select(x => (object?)x).Concat([2, null]);
    var right = Enumerable.Range(500, 1000).Select(x => (object?)(long)x).Concat([500L, null]);
    var result = await SqlAiLocalComparison.CompareAsync(temp, Rows(left), Rows(right));
    if (result.LeftRows != 1002 || result.RightRows != 1002 || result.LeftMatched != 500 || result.RightMatched != 501 ||
        result.LeftUnmatched != 502 || result.RightUnmatched != 501 || result.LeftNullKeys != 1 || result.RightNullKeys != 1 ||
        result.LeftDuplicateKeys != 1 || result.RightDuplicateKeys != 1)
        throw new Exception("Local comparison did not correctly process all rows, nulls and duplicates.");
    if (result.LeftOnlyKeys is null || result.RightOnlyKeys is null || result.LeftOnlyKeys.Count != 501 || result.RightOnlyKeys.Count != 500 ||
        !SqlAiLocalComparison.DescribeKeys(result.LeftOnlyKeys).Contains("n:2"))
        throw new Exception("Complete unmatched non-null keys were not preserved with duplicates and types.");
    if (System.Text.Json.JsonSerializer.Serialize(result).Contains("LeftOnlyKeys"))
        throw new Exception("Comparison key values must not be included in aggregate serialization.");
    if (Directory.EnumerateFileSystemEntries(temp).Any()) throw new Exception("Temporary data was not removed.");
    var stages = new List<SqlAiLocalComparison.Progress>();
    await SqlAiLocalComparison.CompareAsync(temp, Rows([1, 2]), Rows([2, 3]), progress: stages.Add);
    if (!stages.Any(item => item.Stage == SqlAiLocalComparison.Stage.ReadingLeft && item.LeftRows == 2) ||
        !stages.Any(item => item.Stage == SqlAiLocalComparison.Stage.ReadingRight && item.RightRows == 2) ||
        !stages.Any(item => item.Stage == SqlAiLocalComparison.Stage.Indexing) ||
        !stages.Any(item => item.Stage == SqlAiLocalComparison.Stage.Comparing))
        throw new Exception("Comparison progress did not report all stages and row counts.");
    using (var cancelAtIndex = new CancellationTokenSource())
    {
        try
        {
            await SqlAiLocalComparison.CompareAsync(temp, Rows([1]), Rows([1]), cancelAtIndex.Token,
                progress => { if (progress.Stage == SqlAiLocalComparison.Stage.Indexing) cancelAtIndex.Cancel(); });
            throw new Exception("Cancellation during indexing was ignored.");
        }
        catch (OperationCanceledException) { }
        if (Directory.EnumerateFileSystemEntries(temp).Any()) throw new Exception("Temporary data remained after cancellation during indexing.");
    }
    using (var cancelDuringRead = new CancellationTokenSource())
    {
        static async IAsyncEnumerable<object?[]> CancelRows(CancellationTokenSource cancellation)
        {
            yield return [1];
            cancellation.Cancel();
            await Task.Yield();
            yield return [2];
        }
        try
        {
            await SqlAiLocalComparison.CompareAsync(temp, CancelRows(cancelDuringRead), Rows([1]), cancelDuringRead.Token);
            throw new Exception("Cancellation during reading was ignored.");
        }
        catch (OperationCanceledException) { }
        if (Directory.EnumerateFileSystemEntries(temp).Any()) throw new Exception("Temporary data remained after cancellation during reading.");
    }
    try
    {
        await SqlAiLocalComparison.CompareAsync(temp, Rows([1]), Rows(["1"]));
        throw new Exception("Incompatible key types were compared.");
    }
    catch (InvalidOperationException exception) when (exception.Message.Contains("types differ")) { }
    if (Directory.EnumerateFileSystemEntries(temp).Any()) throw new Exception("Temporary data was not removed after failure.");
    var textResult = await SqlAiLocalComparison.CompareAsync(temp, Rows(["Abc", "abc", null]), Rows(["abc"]));
    if (textResult.LeftMatched != 1 || textResult.LeftUnmatched != 2 || textResult.LeftNullKeys != 1)
        throw new Exception("Comparison must be case-sensitive and not match null keys.");
    static async IAsyncEnumerable<object?[]> MongoRows(IEnumerable<BsonDocument> documents)
    {
        foreach (var document in documents) { yield return SqlAiMongoComparisonKeys.Extract(document, ["key"]); await Task.Yield(); }
    }
    var mongo = Enumerable.Range(500, 1000).Select(i => new BsonDocument("key", new BsonInt64(i)))
        .Concat([new BsonDocument(), new BsonDocument("key", BsonNull.Value), new BsonDocument("key", 500)]);
    var mixed = await SqlAiLocalComparison.CompareAsync(temp, Rows(Enumerable.Range(0, 1000).Select(i => (object?)i)), MongoRows(mongo));
    if (mixed.LeftMatched != 500 || mixed.LeftUnmatched != 500 || mixed.RightRows != 1003 ||
        mixed.RightMatched != 501 || mixed.RightNullKeys != 2 || mixed.RightDuplicateKeys != 1)
        throw new Exception("SQL/Mongo comparison must process every document, including missing fields and duplicates.");
    var oid = ObjectId.GenerateNewId();
    var mongoOid = SqlAiMongoComparisonKeys.Extract(new BsonDocument("key", oid), ["key"]);
    if (SqlAiLocalComparison.EncodeKey(mongoOid) == SqlAiLocalComparison.EncodeKey([oid.ToString()]))
        throw new Exception("Mongo ObjectId was incorrectly equated with a string.");
    try { SqlAiMongoComparisonKeys.Extract(new BsonDocument("key", new BsonArray { 1 }), ["key"]); throw new Exception("Mongo arrays must not be compared as scalar keys."); }
    catch (InvalidOperationException) { }
    if (SqlAiMongoComparisonKeys.IsValidField("a.b") || SqlAiMongoComparisonKeys.IsValidField("$where"))
        throw new Exception("Unsafe or nested Mongo fields must be rejected.");
    try
    {
        await SqlAiLocalComparison.CompareAsync(temp, Rows(["1"]), MongoRows([new BsonDocument("key", "1"), new BsonDocument("key", 1)]));
        throw new Exception("Mixed MongoDB key types must not be silently compared.");
    }
    catch (InvalidOperationException exception) when (exception.Message.Contains("mixed types")) { }
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    try { await SqlAiLocalComparison.CompareAsync(temp, Rows([1]), Rows([1]), cancelled.Token); throw new Exception("Cancellation was ignored."); }
    catch (OperationCanceledException) { }
    if (Directory.EnumerateFileSystemEntries(temp).Any()) throw new Exception("Temporary data was not removed after cancellation.");
}
finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
restored.Conversation.Add(new SqlAiConversationMessage(true, "newer"));
restoredStore.Restore(repository, firstTab, snapshot);
if (restored.Conversation.Count != 3) throw new Exception("Reload replaced newer in-memory history.");
store.RemoveTab(repository, firstTab);
if (store.Get(repository, firstTab, profile, "db").Conversation.Count != 0 ||
    store.Get(repository, firstTab, profile, "other").ApprovedDataScope.Count != 0)
    throw new Exception("Closing a tab did not remove its sessions.");

Console.WriteLine("AI SQL response parser tests passed.");
