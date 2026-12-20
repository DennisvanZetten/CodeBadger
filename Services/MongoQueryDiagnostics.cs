using System.Text.RegularExpressions;
using MongoDB.Bson;
using Esprima;

namespace CodeBadger.Services;

public sealed record MongoQueryDiagnostic(int Start, int End, string Message);
public sealed record ParsedMongoQuery(string Collection, BsonDocument Filter, BsonDocument? Projection, bool FindOne, int Limit);

public static class MongoQueryDiagnostics
{
    private static readonly Regex CommandStart = new(
        @"^\s*(?:db\.)?(?<collection>[A-Za-z_][\w.-]*)\.(?<method>find|findOne)\s*\(",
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

        try
        {
            _ = ParseSupportedQuery(source);
            return [];
        }
        catch (FormatException exception)
        {
            var start = FindCommandStart(source);
            return [new MongoQueryDiagnostic(start, GetTokenEnd(source, start), exception.Message)];
        }
        catch (Exception exception) when (exception is BsonException or ArgumentException)
        {
            var start = FindCommandStart(source);
            return [new MongoQueryDiagnostic(start, GetTokenEnd(source, start), exception.Message)];
        }
    }

    public static ParsedMongoQuery ParseSupportedQuery(string source)
    {
        var match = CommandStart.Match(source);
        if (!match.Success) throw new FormatException("Use db.collection.find({ filter }) or db.collection.findOne({ filter }).");
        var cursor = match.Index + match.Length;
        SkipWhitespace(source, ref cursor);
        var filterText = ReadOptionalDocument(source, ref cursor);
        SkipWhitespace(source, ref cursor);
        string? projectionText = null;
        if (cursor < source.Length && source[cursor] == ',')
        {
            cursor++;
            SkipWhitespace(source, ref cursor);
            projectionText = ReadOptionalDocument(source, ref cursor);
            if (projectionText is null) throw new FormatException("The projection must be a document, for example { _id: 0 }.");
        }
        SkipWhitespace(source, ref cursor);
        if (cursor >= source.Length || source[cursor++] != ')')
            throw new FormatException("The MongoDB query needs a closing parenthesis.");
        SkipWhitespace(source, ref cursor);

        var limit = 0;
        if (cursor < source.Length && source[cursor] == '.')
        {
            var limitMatch = Regex.Match(source[cursor..], @"^\.\s*limit\s*\(\s*(?<limit>\d+)\s*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!limitMatch.Success) throw new FormatException("Only a .limit(number) modifier is supported after find().");
            limit = int.TryParse(limitMatch.Groups["limit"].Value, out var parsedLimit) ? Math.Clamp(parsedLimit, 1, 10_000) : 0;
            cursor += limitMatch.Length;
            SkipWhitespace(source, ref cursor);
        }
        if (cursor < source.Length && source[cursor] == ';') cursor++;
        SkipWhitespace(source, ref cursor);
        if (cursor != source.Length) throw new FormatException("Unexpected text after the MongoDB query.");

        var filter = string.IsNullOrWhiteSpace(filterText) ? new BsonDocument() : ParseShellDocument(filterText);
        var projection = string.IsNullOrWhiteSpace(projectionText) ? null : ParseShellDocument(projectionText);
        return new ParsedMongoQuery(match.Groups["collection"].Value, filter, projection,
            match.Groups["method"].Value.Equals("findOne", StringComparison.OrdinalIgnoreCase), limit);
    }

    private static BsonDocument ParseShellDocument(string source)
    {
        var jsonLike = Regex.Replace(source,
            @"(?<prefix>^|\{|,)\s*(?<key>[A-Za-z_$][\w$]*)\s*:", match =>
                $"{match.Groups["prefix"].Value} \"{match.Groups["key"].Value}\":",
            RegexOptions.CultureInvariant);
        jsonLike = Regex.Replace(jsonLike, @"'([^'\\]*(?:\\.[^'\\]*)*)'", match =>
            System.Text.Json.JsonSerializer.Serialize(match.Groups[1].Value), RegexOptions.CultureInvariant);
        return BsonDocument.Parse(jsonLike);
    }

    private static string? ReadOptionalDocument(string source, ref int cursor)
    {
        if (cursor >= source.Length || source[cursor] != '{') return null;
        var start = cursor;
        var depth = 0;
        var quote = '\0';
        var escaped = false;
        while (cursor < source.Length)
        {
            var character = source[cursor++];
            if (quote != '\0')
            {
                if (escaped) escaped = false;
                else if (character == '\\') escaped = true;
                else if (character == quote) quote = '\0';
                continue;
            }
            if (character is '\'' or '"') quote = character;
            else if (character == '{') depth++;
            else if (character == '}' && --depth == 0) return source[start..cursor];
        }
        throw new FormatException("The MongoDB filter or projection has an unclosed document.");
    }

    private static void SkipWhitespace(string source, ref int cursor)
    {
        while (cursor < source.Length && char.IsWhiteSpace(source[cursor])) cursor++;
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
