namespace CodeBadger.Services;

internal static class SqlAiComparisonRequestValidator
{
    // Keep exactly the schema-validated, explicitly requested fields. Comparison pairs
    // cannot expand the data scope; all fields are shown in the approval UI.
    internal static SqlAiPendingDataRequest Validate(SqlAiPendingDataRequest request, AiSqlComparisonPlan comparison)
    {
        if (comparison.Left is null || comparison.Right is null || comparison.Left.Keys is null || comparison.Right.Keys is null ||
            comparison.Left.Keys.Count == 0 || comparison.Left.Keys.Count != comparison.Right.Keys.Count || request.Selections.Count != 2)
            throw new InvalidOperationException("Invalid local comparison plan.");
        if (comparison.Left.SourceId == comparison.Right.SourceId && comparison.Left.ObjectName == comparison.Right.ObjectName)
            throw new InvalidOperationException("The comparison must use two different objects.");

        var selections = new List<SqlAiValidatedObjectRequest>();
        foreach (var side in new[] { comparison.Left, comparison.Right })
        {
            if (side.Keys.Any(string.IsNullOrWhiteSpace) || side.Keys.Distinct(StringComparer.Ordinal).Count() != side.Keys.Count)
                throw new InvalidOperationException("Invalid local comparison keys.");
            var selection = request.Selections.SingleOrDefault(item => item.Source.Id == side.SourceId && item.ObjectName == side.ObjectName);
            if (selection is null || side.Keys.Any(key => !selection.Columns.Contains(key, StringComparer.Ordinal)))
                throw new InvalidOperationException("The comparison keys must be included in the requested fields for each source.");
            selections.Add(selection with { Columns = side.Keys.Concat(selection.Columns.Except(side.Keys, StringComparer.Ordinal)).ToList() });
        }
        var pairs = comparison.CompareColumns ?? [];
        if (pairs.Any(pair => pair is null || string.IsNullOrWhiteSpace(pair.Left) || string.IsNullOrWhiteSpace(pair.Right) ||
                !selections[0].Columns.Contains(pair.Left, StringComparer.Ordinal) || !selections[1].Columns.Contains(pair.Right, StringComparer.Ordinal)) ||
            pairs.Select(pair => pair.Left).Distinct(StringComparer.Ordinal).Count() != pairs.Count ||
            pairs.Select(pair => pair.Right).Distinct(StringComparer.Ordinal).Count() != pairs.Count)
            throw new InvalidOperationException("Compared fields must be included in the requested fields and mapped once.");
        return request with { Selections = selections, Comparison = comparison };
    }
}
