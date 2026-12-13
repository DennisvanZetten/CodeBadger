// Run from the repository root with JavaScriptCore's jsc:
// jsc tests/RepositoryEditor/diagnostics.js
var window = {};
load("wwwroot/repository-editor.js");

function assert(condition, message) {
    if (!condition) throw new Error(message);
}

// The web worker receives a serialized copy of the function, without closures.
const workerDiagnostics = eval(`(${findBasicDiagnostics.toString()})`);
for (const analyze of [findBasicDiagnostics, workerDiagnostics]) {
    const html = `<div title="1 > 0"><span>OK</span><input><img /></div>`;
    assert(analyze(html, "index.html").length === 0, "Balanced HTML must not report errors");
    assert(analyze(`<script>if (a <b) { x = "<fake>"; }</script><style>.a > .b {}</style>`, "index.html").length === 0,
        "Script and style content must not be parsed as markup");
    assert(analyze(`<!-- <div> --><div title="x =;">OK</div>`, "index.htm").length === 0,
        "Comments and attribute text must not produce errors");
    const unclosed = analyze("\n<div><span></div>", "index.html");
    assert(unclosed.some(item => item.Message === "Unclosed tag '<span>'." && item.Line === 2 && item.Column === 6),
        "Unclosed HTML tags must be reported at their original position");
    assert(unclosed.some(item => item.Message === "Unexpected closing tag '</div>'."), "Mismatched closing tag must be reported");
    assert(analyze("</div>", "index.html").some(item => item.Message.startsWith("Unexpected closing tag")),
        "Unexpected closing tags must be reported");
    assert(analyze("<div title=\"unfinished", "index.html").some(item => item.Message === "Unterminated HTML tag."),
        "Unterminated HTML tags must be reported");
    const razor = `@inject ILogger<MyPage> Logger\n@if (items.Count > 0) {\n<MudButton OnClick="@(() => Run())">Go</MudButton>\n}\n@code { List<string> items = []; }`;
    assert(analyze(razor, "MyPage.razor").length === 0, "Razor must not be analyzed as HTML or C#");
    assert(analyze("<div>", "MyPage.RAZOR").length === 0, "Razor analysis is intentionally unavailable, even for broken markup");
    assert(analyze("const value = ;", "file.js").some(item => item.Message.includes("Expected an expression")),
        "JavaScript diagnostics must still work");
}
print("Repository editor diagnostic tests passed.");
