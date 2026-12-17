using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SplitLifecycle;

var editorSource = File.ReadAllText(Path.Combine("Components", "Pages", "RepositoryEditorPage.razor"));
if (!editorSource.Contains("@key=\"PrimaryEditorKey(_selectedPath)\"", StringComparison.Ordinal) ||
    !editorSource.Contains("@key=\"SplitEditorKey(splitTab.Path)\"", StringComparison.Ordinal) ||
    !editorSource.Contains("PrimaryEditorKey(string? path) => (\"primary\", path)", StringComparison.Ordinal) ||
    !editorSource.Contains("SplitEditorKey(string path) => (\"split\", path)", StringComparison.Ordinal))
    throw new Exception("The real editor must assign distinct pane-specific keys.");

var services = new ServiceCollection().AddLogging().BuildServiceProvider();
await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
await renderer.Dispatcher.InvokeAsync(async () =>
{
    var state = new SplitState();
    var root = await renderer.RenderComponentAsync<SplitFixture>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["State"] = state }));
    var before = root.ToHtmlString();
    if (!before.Contains("primary:left") || !before.Contains("split:right"))
        throw new Exception("Both panes must be present before closing the left tab.");
    state.ClosePrimary();
    var after = root.ToHtmlString();
    if (!after.Contains("primary:right") || after.Contains("split:right") || after.Contains("primary:left"))
        throw new Exception("The remaining file must render as a new primary editor.");
});
Console.WriteLine("Split pane keyed render test passed.");

public sealed class SplitState
{
    public string Selected { get; private set; } = "left";
    public string? Split { get; private set; } = "right";
    public event Action? Changed;
    public void ClosePrimary() { Selected = Split!; Split = null; Changed?.Invoke(); }
}
