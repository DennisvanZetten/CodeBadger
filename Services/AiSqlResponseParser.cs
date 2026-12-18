using System.Text;
using System.Text.Json;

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
        if (!text.StartsWith('{'))
            return new AiSqlDataPlan(text, string.Empty, [], [], []);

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
        return plan;
    }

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
