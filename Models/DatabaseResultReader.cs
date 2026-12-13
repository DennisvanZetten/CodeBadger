using System.Data.Common;
using System.Globalization;

namespace CodeBadger.Models;

public static class DatabaseResultReader
{
    public static async Task<DatabaseQueryResult> ReadAsync(DbDataReader reader, CancellationToken cancellationToken = default)
    {
        var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
        var rows = new List<IReadOnlyList<string?>>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new string?[columns.Length];
            for (var index = 0; index < columns.Length; index++)
                row[index] = await reader.IsDBNullAsync(index, cancellationToken)
                    ? null : Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture);
            rows.Add(row);
        }
        return new DatabaseQueryResult { Columns = columns, Rows = rows, Message = $"{rows.Count} row(s)." };
    }
}
