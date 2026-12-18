using CodeBadger.Services;

var literalNewline = "{\"message\":\"I will explain\nthis query\",\"query\":\"SELECT *\nFROM dbo.Test\",\"questions\":[],\"dataRequests\":[]}";
var parsed = AiSqlResponseParser.Parse(literalNewline);
if (parsed.Message != "I will explain\nthis query" || parsed.Query != "SELECT *\nFROM dbo.Test")
    throw new Exception("Literal newlines in model JSON strings were not preserved.");

var valid = AiSqlResponseParser.Parse("{\"message\":\"A \\\"quote\\\"\",\"query\":\"SELECT\\n1\",\"dataRequests\":[{\"objectName\":\"dbo.Test\",\"columns\":[\"Id\"],\"reason\":\"inspect\"}]}");
if (valid.Message != "A \"quote\"" || valid.Query != "SELECT\n1" || valid.DataRequests?.Single().Columns.Single() != "Id")
    throw new Exception("Valid JSON or data requests changed.");

var plain = AiSqlResponseParser.Parse("Please specify the desired period.");
if (plain.Message != "Please specify the desired period.") throw new Exception("Plain text response was not retained.");

try
{
    AiSqlResponseParser.Parse("{\"message\":\"hi\",\"dataRequests\":[{\"objectName\":\"dbo.Test\",\"columns\":[\"Id\"]}");
    throw new Exception("Malformed data request was accepted.");
}
catch (InvalidOperationException) { }

Console.WriteLine("AI SQL response parser tests passed.");
