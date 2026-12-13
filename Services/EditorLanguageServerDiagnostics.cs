using System.Text.Json;

namespace CodeBadger.Services;

public sealed record EditorLanguageServerDiagnostic(int Start, int End, int Line, int Column, string Message, string Severity);

public static class EditorLanguageServerDiagnostics
{
    // LSP positions and .NET strings both use UTF-16 code units by default. Reject
    // out-of-range positions instead of navigating to an unrelated character.
    public static IReadOnlyList<EditorLanguageServerDiagnostic> Convert(string source, JsonElement diagnostics)
    {
        if (diagnostics.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Expected a diagnostic array.");
        var starts = new List<int> { 0 };
        for (var i = 0; i < source.Length; i++)
            if (source[i] == '\n') starts.Add(i + 1);

        int? Offset(JsonElement position)
        {
            if (!position.TryGetProperty("line", out var lineValue) || lineValue.ValueKind != JsonValueKind.Number || !lineValue.TryGetInt32(out var line) ||
                !position.TryGetProperty("character", out var columnValue) || columnValue.ValueKind != JsonValueKind.Number || !columnValue.TryGetInt32(out var column) ||
                line < 0 || line >= starts.Count || column < 0) return null;
            var end = line + 1 < starts.Count ? starts[line + 1] - 1 : source.Length;
            if (end > starts[line] && source[end - 1] == '\r') end--;
            return column <= end - starts[line] ? starts[line] + column : null;
        }

        var result = new List<EditorLanguageServerDiagnostic>();
        foreach (var item in diagnostics.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("range", out var range) || range.ValueKind != JsonValueKind.Object ||
                !range.TryGetProperty("start", out var startPosition) || startPosition.ValueKind != JsonValueKind.Object ||
                !range.TryGetProperty("end", out var endPosition) || endPosition.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.String) continue;
            var start = Offset(startPosition);
            var end = Offset(endPosition);
            if (start is null || end is null || end < start) continue;
            var severity = item.TryGetProperty("severity", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : 1;
            if (severity is not (1 or 2)) continue;
            var line = startPosition.GetProperty("line").GetInt32();
            var column = startPosition.GetProperty("character").GetInt32();
            result.Add(new EditorLanguageServerDiagnostic(start.Value, end.Value, line + 1, column + 1,
                message.GetString() ?? string.Empty, severity == 2 ? "warning" : "error"));
        }
        return result;
    }
}
