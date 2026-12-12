namespace CodeBadger.Models;

public static class RepositoryBuildCommandCategories
{
    public const string Build = "Build";
    public const string Run = "Run";
    public const string UnitTests = "UnitTests";
    public const string TestPrograms = "TestPrograms";
    public const string Tests = "Tests";
    public const string Custom = "Custom";

    public static readonly string[] All = [Build, Run, UnitTests, TestPrograms, Tests, Custom];

    public static string Resolve(RepositoryBuildCommand command)
    {
        var category = All.FirstOrDefault(value => string.Equals(value, command.Category, StringComparison.OrdinalIgnoreCase));
        if (category is not null)
            return category;

        // Older settings did not store a category. The generated action names are
        // stable English identifiers even when the surrounding UI is translated.
        var name = command.Name?.TrimStart() ?? string.Empty;
        if (name.StartsWith("Unit tests (", StringComparison.OrdinalIgnoreCase)) return UnitTests;
        if (name.StartsWith("Test program (", StringComparison.OrdinalIgnoreCase)) return TestPrograms;
        if (name.StartsWith("Build ", StringComparison.OrdinalIgnoreCase)) return Build;
        if (name.StartsWith("Test ", StringComparison.OrdinalIgnoreCase)) return Tests;
        return Custom;
    }
}
