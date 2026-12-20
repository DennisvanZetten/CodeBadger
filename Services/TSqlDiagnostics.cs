using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace CodeBadger.Services;

public sealed record TSqlDiagnostic(int Start, int End, string Message, string Severity = "error");

public static class TSqlDiagnostics
{
    private static readonly Regex IncompleteTail = new(
        @"(?:\b(?:select|from|where|join|inner|left|right|full|outer|cross|on|and|or|not|by|as|into|values|set|group|order|having|when|then|else|case|union|distinct|top|with|over|offset|fetch)\s*|[,.(=<>!+*/-])$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static IReadOnlyList<TSqlDiagnostic> Analyze(string? source)
    {
        if (string.IsNullOrWhiteSpace(source) || source.Length > 200_000 || HasIncompleteTail(source))
            return [];

        var parser = TSqlParser.CreateParser(SqlVersion.Sql160, initialQuotedIdentifiers: true);
        using var reader = new StringReader(source);
        _ = parser.Parse(reader, out var errors);
        if (errors.Count == 0) return [];

        return errors.Select(error => ToDiagnostic(source, error)).ToArray();
    }

    private static TSqlDiagnostic ToDiagnostic(string source, ParseError error)
    {
        var start = Math.Clamp(error.Offset, 0, source.Length);
        while (start < source.Length && char.IsWhiteSpace(source[start])) start++;
        var end = start;
        if (end < source.Length && source[end] == '[')
        {
            var close = source.IndexOf(']', end + 1);
            if (close >= 0) end = close + 1;
        }
        else
        {
        while (end < source.Length && !char.IsWhiteSpace(source[end]) && !char.IsPunctuation(source[end])) end++;
        }
        if (end == start && end < source.Length) end++;
        return new TSqlDiagnostic(start, Math.Max(start + 1, end), error.Message);
    }

    private static bool HasIncompleteTail(string source)
    {
        var text = source.TrimEnd();
        if (text.Length == 0) return true;
        if (IncompleteTail.IsMatch(text)) return true;

        var quote = '\0';
        var bracketDepth = 0;
        var parenthesisDepth = 0;
        for (var index = 0; index < text.Length; index++)
        {
            var current = text[index];
            if (quote != '\0')
            {
                if (current != quote) continue;
                if (quote == '\'' && index + 1 < text.Length && text[index + 1] == '\'') { index++; continue; }
                quote = '\0';
                continue;
            }

            if (current == '-' && index + 1 < text.Length && text[index + 1] == '-')
            {
                var newline = text.IndexOf('\n', index + 2);
                if (newline < 0) return true;
                index = newline;
            }
            else if (current == '/' && index + 1 < text.Length && text[index + 1] == '*')
            {
                var close = text.IndexOf("*/", index + 2, StringComparison.Ordinal);
                if (close < 0) return true;
                index = close + 1;
            }
            else if (current is '\'' or '"') quote = current;
            else if (current == '[') bracketDepth++;
            else if (current == ']' && bracketDepth > 0) bracketDepth--;
            else if (current == '(') parenthesisDepth++;
            else if (current == ')' && parenthesisDepth > 0) parenthesisDepth--;
        }

        return quote != '\0' || bracketDepth > 0 || parenthesisDepth > 0;
    }
}
