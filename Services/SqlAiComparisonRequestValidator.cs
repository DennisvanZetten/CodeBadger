namespace CodeBadger.Services;

internal static class SqlAiComparisonRequestValidator
{
    // A comparison can read only its matching keys. Extra columns proposed by the model
    // are not silently approved, read, or treated as compared values.
    internal static SqlAiPendingDataRequest Validate(SqlAiPendingDataRequest request, AiSqlComparisonPlan comparison)
    {
        if (comparison.Left is null || comparison.Right is null || comparison.Left.Keys is null || comparison.Right.Keys is null ||
            comparison.Left.Keys.Count == 0 || comparison.Left.Keys.Count != comparison.Right.Keys.Count || request.Selections.Count != 2)
            throw new InvalidOperationException("Invalid local comparison plan.");
        if (comparison.Left.SourceId == comparison.Right.SourceId && comparison.Left.ObjectName == comparison.Right.ObjectName)
            throw new InvalidOperationException("The comparison must use two different objects.");

        var keysOnly = new List<SqlAiValidatedObjectRequest>();
        foreach (var side in new[] { comparison.Left, comparison.Right })
        {
            if (side.Keys.Any(string.IsNullOrWhiteSpace) || side.Keys.Distinct(StringComparer.Ordinal).Count() != side.Keys.Count)
                throw new InvalidOperationException("Invalid local comparison keys.");
            var selection = request.Selections.SingleOrDefault(item => item.Source.Id == side.SourceId && item.ObjectName == side.ObjectName);
            if (selection is null || side.Keys.Any(key => !selection.Columns.Contains(key, StringComparer.Ordinal)))
                throw new InvalidOperationException("The comparison keys must be included in the requested fields for each source.");
            keysOnly.Add(selection with { Columns = side.Keys.ToList() });
        }
        return request with { Selections = keysOnly, Comparison = comparison };
    }
}
