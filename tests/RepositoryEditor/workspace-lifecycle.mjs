// Run from the repository root: node tests/RepositoryEditor/workspace-lifecycle.mjs
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";

const source = readFileSync("Components/Shared/RepositoryWorkspace.razor", "utf8");
const conversation = source.slice(source.indexOf('<div class="repository-codebadger-session-content">'),
    source.indexOf('<div class="repository-codebadger-input-row">'));
assert(conversation.includes('_terminalSessions.Where(session => IsWorkspaceActive && (_activeTool is "CodeBadger" or "Git") && session.Id == _selectedTerminalSessionId)'),
    'Only the visible terminal conversation should render its message components');
assert(!conversation.includes('<MudTooltip Text="@L.T("Copy message")">'),
    'Message copy buttons must not register hundreds of JavaScript tooltip handlers');
const afterRender = source.slice(source.indexOf("protected override async Task OnAfterRenderAsync"));
const firstAttach = afterRender.indexOf('if (!_splitterAttached)');
const settingsGuard = afterRender.indexOf('if (!_workspaceSettingsLoaded)\n            return;');
const elementGuard = afterRender.indexOf('if (_terminalStack.Id is null)\n            return;');
assert(settingsGuard >= 0 && firstAttach > settingsGuard,
    "Terminal handlers must wait until workspace settings have loaded");
assert(elementGuard >= 0 && firstAttach > elementGuard,
    "Terminal handlers must wait for the rendered terminal element");

const workspaceTag = source.match(/<div class="@\(\$"repository-tool-workspace[\s\S]*?>/)[0];
assert(workspaceTag.includes('--repository-git-height:') && workspaceTag.includes('--repository-agent-height:'),
    "Git panel dimensions must be on the workspace that the splitter resizes");

// Verify the splitter reads the existing panel ratio rather than snapping to zero.
const splitterSource = readFileSync("wwwroot/repository-workspace-git-splitter.js", "utf8");
const { attach, detach } = await import(`data:text/javascript,${encodeURIComponent(splitterSource)}`);
const listeners = new Map();
const calls = [];
const workspace = {
    classList: { contains: () => false },
    style: { getPropertyValue: () => '0.5fr' }
};
const splitter = {
    closest: () => workspace,
    addEventListener: (name, handler) => listeners.set(name, handler),
    removeEventListener: name => listeners.delete(name)
};
attach(splitter, { invokeMethodAsync: (...args) => calls.push(args) });
listeners.get('keydown')({ key: 'ArrowUp', preventDefault() {} });
assert.deepEqual(calls, [['SetGitPanelSize', 56]]);
detach(splitter);
assert.equal(listeners.size, 0);
console.log('Repository workspace lifecycle tests passed.');
