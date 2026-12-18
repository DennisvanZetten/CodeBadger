using MongoDB.Bson;

namespace CodeBadger.Services;

internal static class SqlAiMongoComparisonKeys
{
    // Only literal top-level fields are supported; dotted paths would change projection semantics.
    internal static bool IsValidField(string? name) => !string.IsNullOrEmpty(name)
        && !name.Contains('.') && !name.StartsWith('$') && !name.Contains('\0');

    internal static object?[] Extract(BsonDocument document, IReadOnlyList<string> columns)
    {
        var result = new object?[columns.Count];
        for (var i = 0; i < columns.Count; i++)
        {
            if (!IsValidField(columns[i])) throw new InvalidOperationException("Only top-level MongoDB fields can be compared.");
            if (!document.TryGetValue(columns[i], out var value) || value.IsBsonNull) continue;
            result[i] = ConvertValue(value);
        }
        return result;
    }

    private static object ConvertValue(BsonValue value) => value.BsonType switch
    {
        BsonType.String => value.AsString,
        BsonType.Int32 => value.AsInt32,
        BsonType.Int64 => value.AsInt64,
        BsonType.Decimal128 => ConvertDecimal(value.AsDecimal128),
        BsonType.Boolean => value.AsBoolean,
        BsonType.ObjectId => value.AsObjectId,
        // Binary subtypes (including UUID) and complex values require explicit conversion semantics.
        _ => throw new InvalidOperationException($"Unsupported MongoDB comparison key type: {value.BsonType}. No comparison was performed.")
    };

    private static decimal ConvertDecimal(Decimal128 value)
    {
        try
        {
            var converted = Decimal128.ToDecimal(value);
            if (!new Decimal128(converted).Equals(value))
                throw new InvalidOperationException("MongoDB Decimal128 key cannot be represented exactly. No comparison was performed.");
            return converted;
        }
        catch (Exception exception) when (exception is OverflowException or FormatException)
        {
            throw new InvalidOperationException("MongoDB Decimal128 key cannot be represented exactly. No comparison was performed.", exception);
        }
    }
}
