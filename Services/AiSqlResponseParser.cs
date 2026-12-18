using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodeBadger.Services;

internal sealed record AiSqlDataPlan(string? Message, string? Query, List<AiSqlObjectDataRequest>? DataRequests, List<string>? Questions, List<string>? SchemaRequests = null, AiSqlComparisonPlan? Comparison = null);
internal sealed record AiSqlObjectDataRequest(string ObjectName, List<string> Columns, string Reason, string? SourceId = null);
internal sealed record AiSqlComparisonSide(string SourceId, string ObjectName, List<string> Keys);
internal sealed record AiSqlComparisonColumn(string Left, string Right);
internal sealed record AiSqlComparisonPlan(AiSqlComparisonSide Left, AiSqlComparisonSide Right, List<AiSqlComparisonColumn>? CompareColumns = null);

internal static class AiSqlResponseParser
{
    public static AiSqlDataPlan Parse(string response)
    {
        var text = response.Trim();
        // Providers sometimes wrap the entire structured response in a Markdown fence.
        var wrapper = Regex.Match(text, @"\A```(?:json)?\s*\r?\n(?<body>[\s\S]*?)\r?\n```\z", RegexOptions.IgnoreCase);
        if (wrapper.Success && wrapper.Groups["body"].Value.TrimStart().StartsWith('{'))
            text = wrapper.Groups["body"].Value.Trim();
        if (!text.StartsWith('{'))
        {
            // A provider can emit prose followed by its actual response envelope.
            // Accept only one complete trailing envelope, never a nested object or
            // an arbitrary JSON example. Parse it normally so actions still undergo validation.
            var envelopes = Regex.Matches(text,
                @"(?m)^[ \t]*\{\s*""(?:message|query|questions|schemaRequests|dataRequests|comparison)""\s*:", RegexOptions.IgnoreCase);
            if (envelopes.Count == 1)
            {
                var candidate = text[envelopes[0].Index..].Trim();
                var prefix = text[..envelopes[0].Index].Trim();
                var fenced = Regex.IsMatch(prefix, @"(?:\A|\n)```(?:json)?[ \t]*\z", RegexOptions.IgnoreCase);
                if (fenced)
                {
                    prefix = Regex.Replace(prefix, @"(?:\A|\n)```(?:json)?[ \t]*\z", "", RegexOptions.IgnoreCase).Trim();
                    if (candidate.EndsWith("\n```", StringComparison.Ordinal)) candidate = candidate[..^4].TrimEnd();
                }
                try
                {
                    using var document = JsonDocument.Parse(EscapeStringControlCharacters(candidate));
                    var properties = document.RootElement.EnumerateObject().ToList();
                    // Require a response payload, not just prose labelled 'message'.
                    if (properties.Any(property => new[] { "query", "questions", "schemaRequests", "dataRequests", "comparison" }
                        .Contains(property.Name, StringComparer.OrdinalIgnoreCase)))
                    {
                        var embedded = Parse(candidate);
                        return string.IsNullOrWhiteSpace(embedded.Message) ? embedded with { Message = prefix } : embedded;
                    }
                }
                catch (JsonException exception)
                {
                    throw new InvalidOperationException("The AI returned an invalid response. Please retry or rephrase your request.", exception);
                }
            }
            return SeparateQueries(new AiSqlDataPlan(text, string.Empty, [], [], []));
        }

        AiSqlDataPlan? plan;
        try
        {
            // Some models emit literal newlines in JSON strings, especially in SQL.
            // Escape control characters only within strings; never repair structure or permissions.
            plan = JsonSerializer.Deserialize<AiSqlDataPlan>(EscapeStringControlCharacters(text),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("The AI returned an invalid response. Please retry or rephrase your request.", exception);
        }

        if (plan is null)
            throw new InvalidOperationException("The AI returned an invalid response. Please retry or rephrase your request.");
        plan = plan with { Query = plan.Query ?? string.Empty, DataRequests = plan.DataRequests ?? [], Questions = plan.Questions ?? [], SchemaRequests = plan.SchemaRequests ?? [] };
        if (plan.DataRequests.Count == 0 && plan.Questions.Count == 0 && plan.SchemaRequests.Count == 0 && plan.Comparison is null && string.IsNullOrWhiteSpace(plan.Query) && string.IsNullOrWhiteSpace(plan.Message))
            throw new InvalidOperationException("The AI returned an empty response.");
        return SeparateQueries(plan);
    }

    private static AiSqlDataPlan SeparateQueries(AiSqlDataPlan plan)
    {
        var queries = new List<string>();
        var explanation = Regex.Replace(plan.Message ?? string.Empty,
            @"(?m)^[ \t]*```(?<language>[^\r\n`]*)\r?\n(?<body>[\s\S]*?)^[ \t]*```[ \t]*$", match =>
            {
                var language = match.Groups["language"].Value.Trim();
                var body = match.Groups["body"].Value.Trim();
                var isQuery = language.Equals("sql", StringComparison.OrdinalIgnoreCase) ||
                    language.Equals("tsql", StringComparison.OrdinalIgnoreCase) ||
                    language.Equals("t-sql", StringComparison.OrdinalIgnoreCase) ||
                    language.Equals("mongodb", StringComparison.OrdinalIgnoreCase) ||
                    ((language.Length == 0 || language.Equals("javascript", StringComparison.OrdinalIgnoreCase) ||
                        language.Equals("js", StringComparison.OrdinalIgnoreCase)) && LooksLikeQuery(body));
                if (!isQuery) return match.Value; // Never turn arbitrary example code into an executable proposal.
                if (body.Length > 0) queries.Add(body);
                return string.Empty;
            });
        if (queries.Count == 0 && LooksLikeQuery(explanation.Trim()))
        {
            queries.Add(explanation.Trim());
            explanation = string.Empty;
        }
        var query = (plan.Query ?? string.Empty).Trim();
        // Strip presentation fences from the designated query field, without changing SQL.
        var queryFence = Regex.Match(query, @"\A```[^\r\n`]*\r?\n(?<body>[\s\S]*?)\r?\n```\z");
        if (queryFence.Success) query = queryFence.Groups["body"].Value.Trim();
        if (query.Length > 0 && !queries.Contains(query, StringComparer.Ordinal)) queries.Insert(0, query);
        return plan with { Message = explanation.Trim(), Query = string.Join("\n\n", queries.Distinct(StringComparer.Ordinal)) };
    }

    private static bool LooksLikeQuery(string text) => Regex.IsMatch(text,
        @"\A(?:(?:--[^\r\n]*(?:\r?\n|$)|/\*[\s\S]*?\*/|\s)+)*(?:(?:SELECT\s+(?:\*|\d|N?'|\[)|SELECT\b[\s\S]*?\bFROM\s+|INSERT\s+INTO\b|UPDATE\b[\s\S]*?\bSET\s+|DELETE\s+FROM\b|WITH\s+\S+\s+AS\s*\(|MERGE\s+(?:INTO\s+)?\S+\s+USING\b|(?:CREATE|ALTER|DROP)\s+(?:TABLE|VIEW|INDEX|PROCEDURE|FUNCTION|DATABASE)\b|TRUNCATE\s+TABLE\b|DECLARE\s+@|SET\s+(?:@|XACT_ABORT\b|NOCOUNT\b)|BEGIN\s+(?:TRAN(?:SACTION)?|TRY)\b|EXEC(?:UTE)?\s+\S+)|db\.(?:getCollection\s*\(|[\w]+\.))",
        RegexOptions.IgnoreCase);

    private static string EscapeStringControlCharacters(string text)
    {
        var result = new StringBuilder(text.Length);
        var inString = false;
        var escaped = false;
        foreach (var character in text)
        {
            if (!inString)
            {
                result.Append(character);
                if (character == '"') inString = true;
                continue;
            }
            if (character < ' ')
            {
                // A backslash before a literal control character is itself malformed.
                if (escaped) throw new InvalidOperationException("The AI returned an invalid response. Please retry or rephrase your request.");
                result.Append("\\u").Append(((int)character).ToString("x4"));
                continue;
            }
            result.Append(character);
            if (escaped) escaped = false;
            else if (character == '\\') escaped = true;
            else if (character == '"') inString = false;
        }
        return result.ToString();
    }
}
