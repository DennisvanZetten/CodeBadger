using System.Text.RegularExpressions;
using MongoDB.Bson;
using Esprima;

namespace CodeBadger.Services;

public sealed record MongoQueryDiagnostic(int Start, int End, string Message);

public static class MongoQueryDiagnostics
{
    private static readonly Regex SupportedCommand = new(
        @"^\s*(?:db\.)?[A-Za-z_][\w.-]*\.(?:find|findOne)\s*\(\s*(?<filter>\{(?:[^{}]|\{[^{}]*\})*\})?\s*(?:,\s*(?<projection>\{(?:[^{}]|\{[^{}]*\})*\})\s*)?\)(?:\s*\.\s*limit\s*\(\s*\d+\s*\))?\s*;?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static IReadOnlyList<MongoQueryDiagnostic> Analyze(string? source)
    {
        if (string.IsNullOrWhiteSpace(source) || source.Length > 100_000 || HasIncompleteTail(source))
            return [];

        try
        {
            _ = new JavaScriptParser(new ParserOptions { Tolerant = false }).ParseScript(source);
        }
        catch (ParserException exception)
        {
            var position = Math.Clamp(exception.Index, 0, source.Length);
            return [new MongoQueryDiagnostic(position, GetTokenEnd(source, position), exception.Message)];
        }

        if (SupportedCommand.IsMatch(source))
        {
            try
            {
                var command = SupportedCommand.Match(source);
                ValidateJsonDocument(command.Groups["filter"].Value);
                if (command.Groups["projection"].Success)
                    ValidateJsonDocument(command.Groups["projection"].Value);
                return [];
            }
            catch (FormatException exception)
            {
                var start = FindCommandStart(source);
                return [new MongoQueryDiagnostic(start, GetTokenEnd(source, start), exception.Message)];
            }
        }
        var unsupportedStart = FindCommandStart(source);
        var end = Math.Max(unsupportedStart + 1, Math.Min(source.Length, unsupportedStart + 2));
        return [new MongoQueryDiagnostic(unsupportedStart, end,
            "Use a supported MongoDB query such as db.collection.find({ filter }) or db.collection.findOne({ filter }).")];
    }

    private static void ValidateJsonDocument(string document)
    {
        if (string.IsNullOrWhiteSpace(document)) return;
        _ = BsonDocument.Parse(document);
    }

    private static int GetTokenEnd(string source, int start)
    {
        var end = start;
        while (end < source.Length && !char.IsWhiteSpace(source[end]) && !char.IsPunctuation(source[end])) end++;
        return end > start ? end : Math.Min(source.Length, start + 1);
    }

    private static int FindCommandStart(string source)
    {
        var start = 0;
        while (start < source.Length && char.IsWhiteSpace(source[start])) start++;
        return start;
    }

    private static bool HasIncompleteTail(string source)
    {
        var trimmed = source.TrimEnd();
        if (trimmed.Length == 0 || trimmed.EndsWith('.') || trimmed.EndsWith(',') ||
            trimmed.EndsWith('=') || trimmed.EndsWith(':') || trimmed.EndsWith('(')) return true;

        var quote = '\0';
        var braces = 0;
        var brackets = 0;
        var parentheses = 0;
        var lineComment = false;
        var blockComment = false;
        for (var index = 0; index < trimmed.Length; index++)
        {
            var current = trimmed[index];
            var next = index + 1 < trimmed.Length ? trimmed[index + 1] : '\0';
            if (lineComment)
            {
                if (current is '\r' or '\n') lineComment = false;
                continue;
            }
            if (blockComment)
            {
                if (current == '*' && next == '/') { blockComment = false; index++; }
                continue;
            }
            if (quote != '\0')
            {
                if (current == '\\') { index++; continue; }
                if (current == quote) quote = '\0';
                continue;
            }
            if (current == '/' && next == '/') { lineComment = true; index++; }
            else if (current == '/' && next == '*') { blockComment = true; index++; }
            else if (current is '\'' or '"' or '`') quote = current;
            else if (current == '{') braces++;
            else if (current == '}' && braces > 0) braces--;
            else if (current == '[') brackets++;
            else if (current == ']' && brackets > 0) brackets--;
            else if (current == '(') parentheses++;
            else if (current == ')' && parentheses > 0) parentheses--;
        }
        return quote != '\0' || blockComment || braces > 0 || brackets > 0 || parentheses > 0;
    }
}
