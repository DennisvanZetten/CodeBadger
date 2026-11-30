# Native macOS VM helper — boot milestone

## IDE backend availability diagnostics

Sandbox feature compile symbols are now set during project evaluation so IDE
and incremental/Razor builds see them, not only as CoreCompile target side effects.
`dotnet msbuild ... -getProperty:DefineConstants` shows XPC/local-session symbols
for the machine-local Debug opt-in. Backend availability reads the exact worker
Info.plist instead of NSBundle's identity cache (local probe bundles share IDs).
Settings → Sandbox displays compile status, worker presence/general-runner flag
and actual app bundle path to distinguish stale processes or omitted backends.
Normal Debug build and local-binding test pass after this change. A running app
still needs to restart; rebuilding cannot replace already loaded code.

## Machine-local Debug build configuration

`CodeBadger.csproj` optionally imports `CodeBadger.MacSandbox.local.props` before
project evaluation. That file is git-ignored and contains only explicit local
bundle paths, build opt-ins and certificate thumbprint (not a key). On the test
machine it enables the selected general owned-supervisor-exit bundle for Debug
Catalyst builds, so normal IDE/build commands no longer silently omit the XPC
backend. Other platforms/configurations/machines remain unchanged. Missing bundles
or certificate fail the opt-in build instead of falling back. Disable explicitly
with `-p:MacSandboxTestUi=false -p:MacSandboxLocalSessions=false` (also clear the
bundle property), or remove this specific local configuration intentionally.

The current paths are in approved temporary storage and the certificate expires:
this fixes repeatable local builds, not durable installer/distribution readiness.
Normal Debug build and local-binding test pass without commandline sandbox flags.
No real credentials/model request was used. Existing running apps must be stopped
and restarted with the newly built Debug bundle to see the changed availability.

## Explicit local provider/repository UI binding

`MacSandboxSessionService` binds the normal repository sandbox pane to the
host-owned general XPC session, shared Mac lifetime, existing provider resolver,
network broker and approvals. Local startup is manual and asks consent before
resolving a configured key; prompts then require normal origin approvals. No
endpoint/key is copied to the VM. Settings choose supported configured models
and explicit relative files (no Windows directory-expansion/direct-access path).
Stop saves validated completed review; applying existing modifications uses Mac
no-follow/hash/backup logic. Abort/intrekking gives no review. Windows UI/service
behavior is unchanged. The separate orchestration composer is refused on a
Mac sandboxed repository so it cannot silently run outside the requested sandbox.

Only the explicit local build flag `MacSandboxLocalSessions=true`, together with
`MacSandboxTestUi=true` and a signed general XPC bundle, allows the Mac toggle.
Normal builds still disable it and present a fail-closed pane if the setting was
already enabled. No automatic startup or CLI/repository fallback is added.

```sh
dotnet build CodeBadger.csproj -f net11.0-maccatalyst -c Debug --no-restore \
  -p:RuntimeIdentifier=maccatalyst-arm64 -p:MacSandboxTestUi=true \
  -p:MacSandboxLocalSessions=true \
  -p:MacSandboxXpcProbeBundle=/absolute/general-xpc-owned-supervisor-exit-bundle \
  -p:MacSandboxXpcProbeIdentity=<local-certificate-identity>
```

Actual Debug native local-binding fixture passes through the same service's
prompt/stop/review methods using a key-free full completion response, source
unchanged. Actual configured provider credentials/model costs have **not** been
tested by the agent. Manual real-provider UI, approval/revocation races and apply
must be validated by the user. This is a limited personal-use local experiment,
not security/release approval: one session, short ~60s worker deadline, configured
workspace quotas up to 512 MiB per file/2048 MiB total plus bounded framing,
3 GiB kernel file ceiling (not an aggregate VM filesystem quota), temporary local signing certificate and external runtime provenance
limitations remain. Do not silently ship this flag to other machines or export
the local private signing key. Developer ID/notarization/App Store are not used.

## Supervisor kernel socket identity/exit — owned-session integration validated

The supervisor creates a fresh anonymous Unix socketpair and transfers one fd
through certificate-authenticated XPC. Public Catalyst `getsockopt(SOL_LOCAL,
LOCAL_PEERPID)` retrieves its kernel peer PID after handoff. The host validates
the bootstrap shape and PID agreement, registers NOTE_EXIT before workerstart,
and never signals a reported PID. Socketpair creation needs no host pathname,
listener or network entitlement. The dedicated socket identity/exit test passes.

Owned-session native mode 18 now acquires the supervisor service gate during this
bootstrap; work runs on the same XPC connection with correlated sequence 2. After
kernel-confirmed workerexit (normal result 0 or canceled result 55), the host sends
sequence 3 supervisor-exit and waits for kernel NOTE_EXIT of the bootstrapped
supervisor. Success/cancellation is returned to Mac lifetime only after that
observation; mismatched identities, missing exit or errors remain fenced. The
supervisor will not accept another work operation while owned/fenced. No new
helper layers/private APIs are added.

Actual Release tests passed for normal owned-session SDK edit/review and post-edit
broker revocation with both worker and supervisor exits preceding permission
publication. This replaces the earlier unresolved still-running supervisor for
owned-session mode; legacy diagnostics retain their distinct behavior. Still
needed before ordinary UI enablement: repeated negative/race testing, real
provider wiring and credentials consent, repository security scope/selection,
aggregate storage analysis and durable local runtime/install configuration.
The local signing certificate is for testing, not Developer ID/notarization.

```sh
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --supervisor-socket
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --session-revoke
```

## Explicit Debug synthetic UI build — startup/chat/stop validated

`MacSandboxTestUi=true` now compiles/packages the certificate-signed general XPC
backend in a normal Debug UI build, without the auto-exiting Release diagnostic
entrypoint. It requires ARM64, explicit `MacSandboxXpcProbeBundle` and
`MacSandboxXpcProbeIdentity`; no runtime download or ad-hoc fallback. Debug parent
entitlements remain unchanged (unsandboxed development host), while both native
XPC components retain their exact isolated profiles. This is not Release proof.

Settings → Sandbox distinguishes VM diagnostics from synthetic test readiness,
and offers repository selection plus **Open synthetic sandbox test** when the
backend is bundled. A passed VM connection check alone never enables sessions.
Normal repository sandbox/startup guards remain unchanged. Synthetic test UI
never loads provider keys, modifies approvals or applies review to the repository.

The Debug startup blocker was the standard macOS parent ACL `everyone deny
delete` on Library/Caches and Application Support. Storage-parent checks now
permit deny-only ACL entries (which grant no access), while refusing any allow
entry; child snapshot/review directories/files still refuse all ACLs. No host
ACLs are removed or edited. Host tests cover deny-only acceptance and allow-entry
refusal. The actual Debug UI service startup/chat/interrupt/stop test passes:

```sh
dotnet build CodeBadger.csproj -f net11.0-maccatalyst -c Debug --no-restore \
  -p:RuntimeIdentifier=maccatalyst-arm64 -p:MacSandboxTestUi=true \
  -p:MacSandboxXpcProbeBundle=/absolute/general-xpc-probe \
  -p:MacSandboxXpcProbeIdentity=<local-test-certificate-identity>
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Debug/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app \
  --ui-service --debug-ui-parent
```

Launching this build normally stays in the UI; no special commandline flag is
needed. Building without `MacSandboxTestUi` excludes the session backend again.
Manual repository selection/click-through still requires user validation.

## Explicit synthetic test UI — available in signed diagnostic builds

Repository settings → Sandbox → **Mac sandbox UI test** now opens selection,
per-file/total limits, prompt/reply conversation, interrupt, stop-and-review and
abort. It uses the host-owned general XPC session via a dedicated singleton test
service. The provider returns clearly synthetic replies only: no keys/config
providers are loaded, no HTTP/model requests occur, no tool edits are requested,
and no approvals or permission revocation are performed. Selected copies still
pass through the real isolated VM/SDK. Empty review is expected with this provider.
Review uses the existing Windows review component in **read-only** mode, with
no apply button. Discard affects only in-memory test review. Selection/limits are
not saved to repository settings. Only one test session can run at a time;
unconfirmed cleanup fences the test service. Closing/disposal aborts active tests.

The normal Mac repository sandbox toggle and startup guard are unchanged. Builds
without the signed general XPC bundle show a disabled start with an explanation;
Debug builds do not acquire the new Release exception. To keep an opt-in Release
diagnostic app open for UI use rather than auto-running a CLI diagnostic, launch:

```sh
bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app/Contents/MacOS/CodeBadger \
  --mac-sandbox-test-ui
```

Use existing opt-in Release signing/build arguments with a **general runner**
XPC bundle. The local certificate must still be valid/trusted. This is a short-
deadline diagnostic build (current worker/IPC bounds), not long-running chat or
a distributable app. Repository access remains constrained by Catalyst security
scope: denied paths refuse startup, never direct fallback. Review/stop explicitly
warns that supervisor termination and revocation are not confirmed. No success
of durable revocation is claimed by this interface.

Debug and opt-in Release builds compile. `--ui-service` exercises the exact UI
service with a private `selection.txt` fixture: startup, synthetic chat, interrupt,
stop, empty review, unchanged original and no fence; it passes from real Release
Catalyst. Actual manual UI click-through and real repository security-scope
selection have not been validated here.

```sh
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --ui-service
```

## NSXPC anonymous endpoint bootstrap — plain archive handoff blocked

Public Catalyst APIs compile for `NSXPCConnection.initWithListenerEndpoint` and
`processIdentifier`, unlike the service-name constructor. A fixed native
supervisor listener is now tested as an identity bootstrap. It requires the host
certificate/identifier. However, secure `NSKeyedArchiver` archival of its endpoint
does not produce transferable bytes for a plain C-XPC data message (result 75).
The probe catches archival failure and refuses instead of crashing or using
insecure decoding/private API. No supervisor exit is requested. An NSXPC endpoint
typically requires an existing supported NSXPC transport, which this Catalyst
service bootstrap does not yet establish.

```sh
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app \
  --expect-endpoint-blocked
```

This is a negative architectural test; it does not solve the remaining supervisor
helperexit contract. The kernelwatch/normal session paths are untouched and
normal Mac startup stays fail-closed. No weaker reported-PID or disconnect proof
is substituted. Production needs a supported OS-bound process identity handoff
or a redesigned host/worker lifecycle, not more helper layers without a barrier.

## Supervisor self-watch capability handoff — blocked locally

An experimental fixed `watch-supervisor` request registers native kqueue
`EVFILT_PROC/NOTE_EXIT` on the supervisor's own process and attempts to pass that
descriptor over certificate-authenticated XPC. On this machine the watch is
created but `xpc_dictionary_dup_fd` on the host yields no usable descriptor
(result 62). Supervisor exit is not requested; no permissions are committed and
the existing session start guard stays disabled. A kqueue is not established as
a transferable lifetime capability by this experiment. No private peer-PID API,
process enumeration or reported-PID signal fallback is used.

```sh
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app \
  --expect-supervisor-watch-blocked
```

The test PASS is a known-negative refusal only. The still-running supervisor
remains the unresolved hard helper-exit condition. Even a transferable watch
would require OS-bound peer identity, event-registration and early-exit/replay
validation before production use; an authenticated helper's claim about an
arbitrary watch/PID must not replace that binding.

## General owned-session post-edit broker revocation — validated

`--session-revoke` now exercises the reusable `MacSandboxXpcSession`, general
guest runner, host model bootstrap and read-only anonymous snapshot descriptor.
Its first prompt receives synthetic host edit-tool output; the next completion
request must contain the exact successful tool result. The real host broker then
holds a different origin in private approval. Revoking the fixture approval
cancels that pending approval and the session lifetime, closes provider/control
capabilities, and waits for native kernel workerexit before permission publication.
The Mac permission writer full-flushes/renames/directory-fsyncs and reload shows
revocation. Review access and same-lifetime restart are refused; source unchanged.

```sh
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --session-revoke
```

This advances the actual reusable session path, not just fixed protocol flags.
No HTTP connection, credentials or model charges are used. However the native
supervisor is still alive: the full hard helper-termination contract is **not**
met for production. Per-file worker growth limits are not aggregate disk quota,
physical power-loss tests are absent, and general user repository security scope,
selection/UI plus authenticated runtime distribution remain gates. Normal Mac
startup stays disabled until those are resolved; do not label this sandbox ready.

## Read-only snapshot capability and worker file-growth limit — validated

Host snapshot serialization now reopens the new private record read-only via the
pinned parent, validates its identity/metadata, unlinks its pathname and hands
only that read-only descriptor through XPC. No writable snapshot descriptor is
passed. The worker explicitly requires `F_GETFL & O_ACCMODE == O_RDONLY`, anonymous
regular-file storage and configured transfer bounds. Host tests verify native write
returns EBADF and there is no remaining transfer pathname. This improves snapshot
integrity but does not protect against malicious same-user host processes.

At worker startup, `XpcWorkerLimits.c` applies hard/soft `RLIMIT_FSIZE=3 GiB` and
disables core dumps, before handling any session. Native separate-process tests
verify a file exactly at that bound cannot grow another byte (EFBIG), without
changing host process limits. The actual Release owned-session test passes with
these restrictions, including SDK edit and review after confirmed workerexit.

This is a **per-file bound**, not aggregate worker-container disk quota. A
malicious worker creating many files or using other storage allocations is not
contained by RLIMIT_FSIZE alone. Untrusted worker access to the writable review
descriptor is bounded per file but still requires aggregate storage/IPC quota
analysis before production use. Production UI remains disabled; supervisor
lifetime/authority and runtime distribution are still unsolved gates.

```sh
CODEBADGER_TEST_TEMP=/absolute/approved/temp python3 -B tests/MacSandboxWorkerLimits.py
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --session
```

## Host-owned XPC session component — Release startup/stop/cancel validated

`Platforms/MacCatalyst/MacSandboxXpcSession.cs` now owns one opt-in session's
selected-only snapshot, anonymous transfer/review descriptors, separate provider
and control socketpair capabilities, host model bootstrap, general control
controller and repository lifetime registration. It exposes prompts, interrupt,
stop-and-review, completion and abort. It requires an explicitly marked general
runner; no sdk-smoke fallback. Failed channels abort; all cancellation paths wait
for native workerexit or remain fenced. Output is decoded only after VZ stop and
kernel workerexit; abort clears review and rejects subsequent prompts/review.

Actual Release-Catalyst tests pass: `--session` with two host prompts/interrupt/
normal stop, manifest-validated edit review save/reload; `--session-cancel` with a
pending host provider callback, Mac lifetime cancellation, kernel workerexit,
no review and unchanged source. Shutdown/dispose does not swallow unconfirmed
termination as successful cleanup. Native result 55 distinguishes confirmed
workerexit after failed/canceled control/provider flow from unconfirmed exit.

```sh
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --session
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --session-cancel
```

This component is compiled only for the explicit diagnostic build and is not
registered in production UI or normal repository start. It does not resolve the
still-running supervisor's authority/lifetime, read-only descriptor capability
hardening/output disk quota, production supported model configuration, OS file
selection/security scope, runtime provenance/licensing/update packaging or
distribution. Snapshot remnants stay private for inspection rather than deleting
unknown work. No user repository/provider keys/model costs were used. Windows
and the fail-closed Mac startup guard remain unchanged.

## General guest runner and host model bootstrap — integrated Release validated

The optional XPC builder `--general-control` packages a separately compiled
ARM64 guest parent (`-DCODEBADGER_GENERAL_RUNNER`) and immutable general-session
init. It starts `sdk-runner.mjs` instead of `sdk-smoke.mjs`, imports the selected
copy, runs the provider proxy, joins the SDK control parent, stops the proxy and
captures manifest-order review. The host sends one <=16 KiB model-only bootstrap
frame before prompts. `session-config.mjs` validates strict UTF-8, canonical
single-field JSON, model length and control characters; duplicate keys, authority
fields and credentials are refused. No configuration path from host/guest is
accepted. Guest endpoints remain fixed to the broker-only transport.

The actual sandboxed Release-Catalyst `--general-control` run now uses this runner
and model `host-selected-model`, not the smoke fixture model, with three arbitrary
host prompts, interrupt/stop, actual SDK edit, VZ stop, kernel workerexit and host
review save/reload. Provider replies remain a key-free synthetic host adapter.
The standard bundles and Windows runner are unchanged. The general bundle is
explicitly marked and is not suitable for legacy control tests without bootstrap.

```sh
zig cc -target aarch64-linux-musl -static -Os -Wall -Wextra -Werror \
  -DCODEBADGER_GENERAL_RUNNER \
  Platforms/MacCatalyst/SandboxHelper/guest/control-check.c \
  -o /absolute/approved/general-control
# Add --general-control /absolute/approved/general-control to the XPC builder.
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --general-control
node tests/MacSandboxSessionConfig.mjs
```

The separate negative JavaScript config tests are added but were not run on the
host in this unit: Node is not on PATH. Positive general bootstrap ran inside the
Linux VM; standalone C# host control tests pass. Normal user-session startup/UI,
general repository selection, supervisor authority/exit contract, runtime
provenance/license/update packaging and full negative integration remain gates.
No real credentials/model requests/token costs were used. Mac startup stays
fail-closed until those gates pass.

## General host control session — integrated Release test validated

`Services/MacSandboxControlSession.cs` adds a reusable duplex host controller:
arbitrary bounded UTF-8 prompts/replies, one active turn, correlated increasing
command IDs, interrupt, stop, failed-channel fencing and <=64 KiB frames. It
refuses overlap/replay/unexpected fields/events, >32,000-byte text and prompt
quota overflow. Caller cancellation fails/closes transport rather than abandoning
a running turn; a deliberate guest interrupt only cancels that turn and returns
the session to ready. Dispose completes all pending callers with failure, never
claims SDK/VM termination. `sdk-closed` is a guest-writer milestone only.

Standalone tests cover arbitrary Unicode prompts/text, busy overlap, interrupt,
stop, wrong IDs, unsolicited text/close, extra fields, actual caller cancellation
and disposal-before-ready. A bounded test timeout prevents silent test hangs.
The actual Release XPC `--general-control` run sends three host prompts including
Unicode through this controller, receives replies, interrupts/stops, and then
validates/persists review only after VZ stop and kernel workerexit.

```sh
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --general-control
```

The socketpair/native launch owner still remains diagnostic and the guest bundle
still starts the fixed sdk-smoke runner/model fixture. This host controller alone
is not general repository-session enablement. Next integration is host-configured
guest runner/model plus real manifest/selection lifecycle and UI; supervisor
termination, failure-generation fencing and runtime distribution remain gates.
Normal Mac startup stays fail-closed and no real keys/model costs were used.

## Interactive Release control/provider/review — integrated diagnostics validated

The worker now supports a separate anonymous control socketpair in addition to
provider IPC. `XpcControlRelay` relays only bounded <=64 KiB framed controls/events
over vsock 4055, with 1,000-message bounds and no pathname/listener/networkdevice.
It closes only after host stop and guest sdk-closed; malformed/EOF paths stop the
flow. The existing SDK mux guest runtime joins/closes writers before review.

Actual Release Catalyst `--control` passes two host prompts, two replies,
interrupt, stop, successful SDK edit, SDK join, VZ stop, kernel workerexit, host
manifest/content validation and completed review save/reload. `--control-invalid`
sends invalid prompt ID 0: the guest validation closes the SDK, host control
channel shuts down, no review/source change is accepted and supervisor reports
flow failure. The negative test PASS is rejection behavior, not session success.

```sh
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --control
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --control-invalid
```

The host controller remains a fixed two-turn diagnostic, not a general user
session manager. Normal Mac repository startup is still fail-closed. Production
still needs arbitrary host-configured model/prompt/manifest runner, selection/UI,
control cancellation/revocation integration, supervisor termination/authority
semantics, read-only descriptor capability hardening, quotas and runtime packaging.
No real repository/provider keys/model costs are used by these tests.

## Mac permission record publication — filesystem durability barrier added

Mac Catalyst permission reads/writes now use descriptor-relative no-follow host
storage. Reads enforce regular single-link host-private records and a 4 MiB bound;
only a missing record yields empty permissions. Existing unsafe/link/nonprivate
records fail closed; no silent chmod/migration resets approvals. Parent storage
must be host-owned, not writable by others and have no explicit/inherited ACL.
The writer creates a 0600 temp record in the pinned parent, flushes file contents,
requests Darwin `F_FULLFSYNC`, atomically renames over the validated existing
record, and directory-fsyncs before reporting success. Unsupported/failed flush
does not become a successful durable commit. Windows uses its existing path.

Standalone tests terminate separate processes after create/write/full-flush/
rename/directory-sync and reopen the record: old or new complete bytes only,
never partial publication. Public records and links are refused. Temp remnants
are not loaded or auto-deleted. Actual Release XPC after-edit broker revocation
also passes with this storage path. These are process-exit tests, not physical
power-loss/filesystem crash simulations or malicious same-user host protection.

Normal Mac usersessions remain blocked. Supervisor termination, general control
and UI flow are not solved by durable metadata; successful workerexit must still
precede successful permission publication.

## Release broker permission revocation — integrated before/after-edit tests pass

Two actual sandboxed Release-Catalyst XPC tests now connect the real
`SandboxNetworkBroker`, private `SandboxPermissionService` and
`MacSandboxSessionLifetime` to the worker SDK/provider route. The approved fixture
origin is example.com; a different example.org request stays pending in host
approval and opens no HTTP connection. Tests revoke before first modelresponse
and during continuation after the exact successful SDK edit-toolresult. All
earlier edit-turn provider replies are synthetic; no stored keys/token costs.

Broker pending approval cancellation precedes lifetime termination; socketpair
shutdown causes worker cleanup, native supervisor kernel-observes workerexit,
and only then does permission revoke return and reload with RevokedAt. No review
bytes or source edits are delivered, and same-lifetime restart is refused. This
uses the existing permissionstore writer: reload persistence is validated, not
power-loss durability/crash fsync guarantees. The supervisor remains running;
this proves worker/VM termination, not supervisor termination or a production
claim that every helper process has exited.

```sh
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --revocation
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --edited-revocation
```

Normal Mac usersessions remain unavailable. Next integrated work is a bounded
general control/session runner, not more synthetic provider variants. Permission
store durability and supervisor authority/lifetime semantics must be resolved
before production enables the hard durable-revocation contract. The guest has no
networkadapter, receives copied selections only, and never receives provider keys.

## Release host-bound provider and cancellation — integrated diagnostics pass

The Release SDK edit/review flow now uses a host-issued anonymous AF_UNIX
socketpair capability transported over the authenticated XPC chain. No socket
pathname/listener or TCP endpoint is introduced. `XpcProviderRelay.swift` forwards
guest vsock completion frames with sequential request IDs, one outstanding
request, 4 MiB request/1 MiB reply bounds and a 100-request quota. Host
`MacSandboxProviderChannel` validates framing/IDs and invokes the existing
host-bound `MacSandboxProviderProtocol`. Model/authority validation remains on
the host. The diagnostic answers are synthetic and use no credentials/network.

`--provider` passes selected snapshot -> SDK -> host callback -> actual edit ->
VM stop -> kernel workerexit -> host manifest validation -> review save/reload.
`--provider-cancel` holds the first host request pending, cancels it via the Mac
repository lifetime barrier, shuts down the socketpair and requires supervisor
kernel workerexit (result 55) before cancellation completes. No review or original
edit is delivered. Provider failure with missing workerexit remains an error and
fences starts. This uses `MacSandboxSessionLifetime`, not yet a durable permission
store revocation/real approval broker test on this XPC route.

```sh
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --provider
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --provider-cancel
```

Still pending: approval/broker revocation before durable commit, revocation after
successful SDK edit, arbitrary user prompts/control, general models/manifests,
descriptor capability hardening/disk quotas, production UI/session manager and
authenticated runtime distribution. The supervisor remains a local diagnostic
service. No real repository/keys/token costs were used and Mac startup stays
fail-closed; these tests are not production enablement.

## Release SDK selected-copy edit/review — twice validated, broker still pending

The nested XPC worker now boots the existing fixed `sdk-workspace-init` runtime
with 2 GiB, imports the host-selected snapshot through an anonymous descriptor,
executes the real embedded SDK edit tool using its synthetic in-guest provider,
joins/closes the SDK and captures manifest-order review into anonymous spool.
Ready requires import completion, generation marker and completed review capture.
Explicit VZ stop then copies spool bytes into a host-owned anonymous output fd;
there is no named output path/shared repository. Host decoding happens only after
supervisor acknowledges VZ stop and kernel-observes workerexit.

The actual Release Catalyst diagnostic validates original manifest/order/hashes,
expected edited content and unchanged original, then saves/reloads a completed
host review. Two consecutive `--review` runs passed. XPC-worker builds disable
stdout/base64 spool publishing; the legacy standalone helper uses its unchanged
publishing path. Host and native spool regressions also pass.

```sh
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --review
```

This remains a fixed synthetic edit, **not general sandbox readiness**. The guest
has no network, but hostbroker provider traffic, arbitrary session prompts,
network approval and durable revocation are not wired to this new XPC flow yet.
Production must enforce read-only input descriptor capabilities, bounded output
file growth/chunk validation, original-manifest authority and cancellation before
durable review publication. Current diagnostic output cap is validated on reload,
not an OS-enforced malicious-worker disk quota. No real repository/keys/costs are
used, and normal Mac UI startup remains fail-closed.

## Release workspace import fixed — SDK image memory requirement

The first-file import failure was narrowed to writing the guest manifest. The
new XPC workspace VM allocated only 1 GiB for the bundled SDK initramfs, whereas
the established SDK helper uses 2 GiB. Giving workspace runs that same 2 GiB
allocation fixes the import. Actual sandboxed Release-Catalyst now passes the
selected snapshot -> anonymous descriptor -> authenticated XPC -> guest transfer,
original unchanged, explicit VM stop and kernel-observed workerexit. Temporary
guest stage/error-frame instrumentation was removed. No entitlements or direct
repository fallback changed. This is still transfer only; SDK edit, broker,
general control/review and durable revocation on this route remain unconnected.

## Release selected-snapshot XPC integration — guest import blocked

The Release Catalyst diagnostic now creates a selected-only snapshot using the
existing host manifest/hash/size rules, serializes it into an anonymous private
file, and passes only that file descriptor over authenticated XPC to the worker.
No repository path or shared directory crosses IPC. Worker verifies an anonymous
regular file with bounded size, boots the workspace-import guest init and reuses
`WorkspaceTransfer` with an explicit descriptor instead of helper stdin.

Release App Sandbox refused readable ancestor traversal in snapshot preparation.
Directory ancestry now uses `O_SEARCH` handles while preserving component-relative
`O_NOFOLLOW`; final directories remain readable where needed. This works in the
actual sandboxed parent and standalone host tests retain link/overlap refusals.
No entitlement or permission fallback was added.

Integrated transfer remains **failing** (result 52): the guest closes vsock before
returning the first file's stored length/content. Testing freshly compiled guest
transfer bytes did not resolve it. No snapshot is applied, no review or durable
revocation succeeds. Temporary guest-status/console instrumentation was removed.
Both worker transfer and host selection limits remain fail-closed.

```sh
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --workspace
```

This command must currently fail, rather than approving UI startup. Provider,
general prompt/control and review persistence on this new Release route are still
unconnected. Fix first-file import, then test actual SDK editing and broker
revocation before enabling real Mac repository sessions.

## Release worker-owned VM via vsock — repeated boot/stop/exit validated

The initial console-marker boot probe was intermittent. The worker now boots the
already bundled vsock diagnostic init, uses `VsockCheck` for bounded framed
request/echo/ack/clean EOF, and drains serial output without treating it as proof.
Four consecutive actual Release-Catalyst runs passed: two explicit VM stops
and two supervisor-connection-EOF cleanups, each followed by kernel-observed
workerexit. No synthetic boot sleeps, retries or filesystem fallback are used.

Explicit stop is two-phase: VZ stop completes while the worker is alive, the
authenticated reply is validated, then the supervisor requests workerexit and
waits for NOTE_EXIT. EOF cleanup has no VZ-success reply; it establishes kernel
worker death, not the same graceful-stop evidence. A worker stop failure, boot
timeout, invalid IPC or missing process observation remains a failure. This
milestone still does not prove malicious worker replacement/PID reuse resistance.

Builder invocation now additionally requires a verified diagnostic helper:
`--guest-helper /absolute/helper.app`. The worker bundle receives only immutable
guest resources from that helper, not any host repository. Both nested XPC
components remain sandboxed with exactly virtualization + App Sandbox. The
supervisor remains alive; it is not yet a completed repository-session manager.

**Remaining production gates:** bounded snapshot/provider/control/review traffic
over this XPC route; original-manifest validation; broker cancellation and durable
revocation through the Mac lifetime service; forced cleanup and supervisor-loss
fencing; full user-session UI; runtime provenance/licenses/updates; distribution
signing and end-to-end Windows regression validation. The working Debug SDK-edit
flow and this Release VM-lifetime flow are still separate. Normal Mac repository
startup remains fail-closed, not enabled by these test flags.

## Integrated Release XPC worker VM — boot/stop works, repeatability still blocked

`XpcWorkerVm.swift` now owns a real Virtualization.framework VM inside the nested
certificate-authenticated XPC worker. Guest assets are copied at build time from
an explicitly signature-verified local diagnostic helper; startup validates
bundled hashes/sizes. No networkdevices, directoryshares or host disks exist; only
virtio socket and bounded serial boot-marker diagnostics are configured. No host
repository or provider key is passed. Builder now requires `--guest-helper`.

Actual sandboxed Release-Catalyst `--worker-vm` booted Linux, obtained its distinct
console marker, acknowledged `VZVirtualMachine.stop` while worker remained alive,
then exited worker and observed kernel NOTE_EXIT before reporting success. Kernel
NOTE_EXITSTATUS is refused for this nested process on this host, so clean VZ stop
uses authenticated acknowledgement followed by separately kernel-confirmed exit;
the acknowledgement alone never counts as workerexit.

The next `--worker-vm-eof` run failed before EOF injection: no validated guest boot
marker arrived within the 30-second bound (result 52). It remains a genuine
failing integration test, not marked as PASS or retried automatically. Worker
ready/start failure, VM stop failure or timeout fences the supervisor and leaves
normal Mac session startup disabled. There is still no general user session,
repository transfer or durable permission revocation on this new XPC route.

```sh
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --worker-vm
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --worker-vm-eof
```

Next gate is reliable repeated boot and VZ-stop cleanup across supervisor EOF,
not UI enablement. VM failures must not fall back to original repository access.

## Actual supervisor process failure — host fail-closed validated

`--supervisor-crash` performs a real `SIGKILL` of the fixed native XPC supervisor
itself after an authenticated worker ready response. It never signals a reported
PID. Catalyst receives an XPC failure and exits the diagnostic unsuccessfully,
explicitly reporting termination unconfirmed. It does not retry, restart a
session, save review or commit any approval revocation.

launchd logs show the supervisor disappearing and its active nested worker being
removed. This is not host kernel-confirmed workerexit. A worker-container EOF
evidence experiment failed to produce reliable evidence: launchd may remove the
worker before its handler completes. That file mechanism was removed; no shared
path or filesystem evidence is used as a substitute termination barrier. Normal
connection-EOF cleanup previously tested must not be generalized to process crash.

```sh
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --supervisor-crash
```

This test's PASS means only correct host failure behavior after genuine supervisor
death. Worker cleanup, supervisor generation fencing across launchd restart and
durable permission state remain unresolved. VM integration stays disabled until
an independent surviving observer can confirm the worker's OS process lifetime,
or the host keeps the operation blocked after supervisor failure. No success may
be inferred from launchd logs, XPC error or a worker-written completion record.

## launchd restart deadline and session ownership — repeated probe validated

Unified launchd logs show approximately 10-second spacing between successive
short-lived worker launches. The old 10-second ready timeout raced that service
restart policy. The probe now makes one bounded 15-second ready attempt (no
retry, sleep or launchd policy changes). The five-call lifecycle probe has a
separate 90-second total IPC bound; ordinary deadlines are unchanged.

Each worker handshake now echoes a fresh supervisor-generated UUID session ID.
All subsequent commands must carry that exact ID. The worker accepts one owner
per process; replay/overlap cannot establish a second session in the same worker.
The supervisor still keeps its fence after unexpected/unknown cleanup. Two
consecutive complete lifecycle runs passed after this change; this establishes
local repeatability, not production-grade PID-generation/race proof.

The historical restart failure below was therefore a startup-deadline race, not
evidence that a disconnect or timeout confirms cleanup. VM sessions, durable
revocation, actual supervisor-crash tests and forced termination remain unproven.
Do not exempt real unknown early termination merely because diagnostic fixture
death cases have explicit expected refusal values.

## Synthetic worker lifetime faults — repeated-run race remains blocked

One complete lifecycle run passed, but repetition exposed launchd/XPC restart
timing: EOF-call readiness timed out (43) and the subsequent start had no valid
peer (44). This is a real blocker, not a successful restart milestone. The service
now stops the sequence after its first unexpected outcome and keeps its worker
gate fenced for the service lifetime on unknown cleanup; later starts are refused.
No retries, sleeps or disconnect-as-exit fallback mask the race. VM integration
remains disabled. Early death test exceptions below are synthetic fault fixtures,
not permission to restart real sessions after unconfirmed termination.

`--worker-lifecycle` exercises five separate calls inside the authenticated native
supervisor: exit before ready (refusal 44), death before watch registration
(refusal 48), ordinary kernel-confirmed exit, cleanup when the supervisor closes
its worker connection, then a fresh worker start/exit. Early failures are never
converted into successful termination based on an XPC error. The worker now exits
on supervisor connection loss after ready, except the deliberate live-disconnect
fixture. Each call uses a fresh connection; overlapping worker diagnostic runs
are refused via a service-wide gate rather than sharing worker authority.

```sh
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --worker-lifecycle
```

This validates **connection-EOF cleanup**, not an actual supervisor process crash.
The lifetime test does not prove PID reuse resistance or forced cleanup of a
malicious worker, and creates no VM/repository/provider session or durable
permission commit. A failure still leaves production starts disabled. The
20-second worker fixture deadline remains diagnostic cleanup only. Before
connecting a VM: real supervisor-crash testing, independently recorded process
identity/generation, ownership fencing and cancellation while work is active are
still required. The supervisor itself remains running.

## Nested native XPC worker — synthetic kernel exit locally proven

The native supervisor XPC service can launch a nested native XPC worker using
public C-XPC APIs. Both retain exactly App Sandbox + virtualization, and both
run host-file/loopback isolation checks. Connections are mutually pinned to the
local certificate plus expected identifiers. After an authenticated ready reply,
the native supervisor obtains `xpc_connection_get_pid`, registers kernel
`EVFILT_PROC/NOTE_EXIT`, sends exit over XPC (never signals by reported PID), and
returns success to Catalyst only after observing kernel exit. This works in the
actual certificate-signed sandboxed Release Catalyst app.

Negative test: a worker that cancels XPC but stays alive yields refusal 47 after
five seconds, not exit success. Its fixed 20-second diagnostic self-cleanup is
not a revocation barrier. The ordinary worker exits without an exit reply, avoiding
the previous service-reply authentication race. Worker signatures/entitlements
are resealed before the containing service and app in local probe packaging.

```sh
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --worker
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --worker-disconnect
```

This is **synthetic cooperative process supervision**, not completed revocation:
no VM is owned by the worker yet, no broker request is canceled, and no permission
store commits here. The supervisor remains running. Before production use,
validate PID/watch registration races with early worker death/restart, explicit
per-session worker ownership, cancellation/EOF cleanup, bounded forced termination
and supervisor failure. Do not count kernel death of a replaced process or
supervisor/XPC disconnect as confirmation. If rights require the supervisor too
to exit, that process needs its own confirmed lifetime barrier. The historical
LaunchServices and direct Catalyst limitations below still apply.

## Native supervisor launch identity probe — blocked

The certificate-authenticated XPC service now has a fixed `supervise` diagnostic:
native `NSWorkspace.openApplicationAtURL` launches only the bundled helper, then
requires an OS-returned live `NSRunningApplication`, kernel exit watch and native
dynamic identity check before reporting helper exit. The helper retains exactly
App Sandbox + virtualization; no file/network/inherit rights were added.

On this machine, launch acceptance returns an unusable running-application
object: PID -1 and no bundle URL. The supervisor returns refusal 31; no process
watch, signal or successful revocation is performed. Five-second preboot delay
and explicit AppKit finishLaunching in a separate helper experiment did not fix
this. Those helper alterations were removed from source; experimental bundles
remain only in approved temp storage. The normal helper/Windows path is unchanged.
The fixed boot helper can launch independently and self-stop, but this does not
prove a supervisor-controlled lifetime or successful VM boot from this route.

```sh
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app \
  --expect-supervisor-blocked
```

This is a negative regression only. Direct Catalyst exit observation remains
blocked separately. Before adding more supervisor machinery, investigate a VM
owned directly by the native XPC service: it removes this extra app-launch/PID
handoff, but service exit itself and the durable revocation contract still need
a supported confirmation mechanism. Never infer exit from XPC disconnect alone.

## XPC process termination probe — peer/process binding blocked

The actual sandboxed Release Catalyst host can register `kqueue`/`EVFILT_PROC`
`NOTE_EXIT` for the service's reported PID. However, a reported PID is not an
authenticated process handle. Catalyst's public SDK exposes neither
`xpc_connection_get_pid` nor `SecCodeCopyGuestWithAttributes` for deriving/checking
the live peer process. PID reuse/substitution must not be ignored. The probe
therefore closes the watch and returns refusal 22 **before sending any exit
command**. No signal or durable permission change is performed. Normal XPC IPC
tests still pass; successful stop replies and connection invalidation remain
insufficient proof of process exit. No VM has been connected to this XPC probe.

```sh
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app \
  --expect-exit-blocked
```

This is a known-negative regression, not a termination success test. Next
architecture work must establish a supported OS-bound process lifetime identity,
or move process supervision to a native macOS component that can obtain it,
without weakening the host revocation barrier or using private Catalyst APIs.

## Local certificate-based XPC follow-up — synthetic runtime validated

With explicit user permission, a 14-day self-signed code-signing identity named
`CodeBadger Local XPC Probe ebf02acfbd96` was imported into the login keychain.
Certificate SHA-1: `6A9FA8FE906B764CCEB8A1CECE398769DB8BB09B`. Private-key access
was limited on import to `/usr/bin/codesign`; loose key and PKCS#12 files were
deleted. Certificate metadata is retained outside the repository in approved temp
storage. User-level code-signing-only trust setup requires macOS confirmation;
no TLS trust, system trust or blanket application access is requested.

The follow-up probe now requires an explicit certificate identity and pins the
exact leaf certificate plus expected bundle identifier on both XPC peers. The
signed service configuration carries the parent certificate pin, not its CDHash,
removing the parent/service signing circularity. Packaging seals that same pin
in the parent and verifies both signatures against it. Compile checks and the
real Release-Catalyst synthetic runtime now pass. The service verifies host-file
and loopback isolation before accepting IPC. Tests cover echo and stop protocol,
wrong service identifier/certificate, invalid sequence, extra fields and a
65,537-byte payload. A separately re-signed wrong-parent test is still needed.
Certificate pinning here
is local test bootstrap, not a production update/signing policy.

Builder arguments: `--sign <identity> --certificate-sha1 <lowercase-SHA1>`.
Packaging additionally requires `-p:MacSandboxXpcProbeIdentity=<identity>`.
Existing ad-hoc probe instructions below describe the historical blocked result,
not the certificate-based follow-up. Do not distribute any probe bundle.

Cleanup, when no longer needed: remove the user trust entry for this certificate,
then delete **this exact named certificate and its associated private key** from
the login keychain using Keychain Access. Do not remove other identities or
change global keychain partition/access settings. Expiration is not deletion.

macOS code-signing-only trust confirmation completed; the identity is valid.
No global partition-list changes or password collection were needed. Metadata:
`/private/var/folders/fd/4l5nrg3n0kz6nktvcxm_jxk80000gp/T/opencode/CodeBadgerLocalSigning-ca3db0fbdd09463eba0c4ecf30d8a98d/identity.json`.

Exiting immediately in an XPC send-barrier races the parent's peer-code validation
and can reject an otherwise valid queued reply. The probe keeps the service alive
after protocol stop; it does not claim confirmed termination. Launchd lifetime
and explicit VM/helper exit remain the next gate.

```sh
python3 -B installer/Build-MacSandboxXpcProbe.py /absolute/new/approved/probe \
  --sign <local-test-identity> --certificate-sha1 <lowercase-certificate-SHA1>
dotnet build CodeBadger.csproj -f net11.0-maccatalyst -c Release --no-restore \
  -p:RuntimeIdentifier=maccatalyst-arm64 -p:MacSandboxReleaseLaunchDiagnostic=true \
  -p:MacSandboxHelperBundle=/absolute/diagnostic-helper.app \
  -p:MacSandboxXpcProbeBundle=/absolute/new/approved/probe \
  -p:MacSandboxXpcProbeIdentity=<local-test-identity>
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app
```

## Historical ad-hoc C-XPC runtime probe — trust bootstrap blocked

`installer/Build-MacSandboxXpcProbe.py` builds a synthetic native `.xpc` service
and Catalyst static C bridge outside the repository. Opt-in packaging uses
`MacSandboxXpcProbeBundle` alongside the Release-launch diagnostic. This is not a
VM helper replacement or a distributable app. Service rights must remain exactly
App Sandbox + virtualization. SDK automatic XPC signing stripped entitlements;
the local diagnostic target explicitly reapplies that profile and reseals the
ad-hoc parent. This final signing step is experimental, not production packaging.

Exploration confirmed C-XPC request/reply works from Catalyst when the service was
accidentally unsigned for sandbox purposes; this is **not** security evidence and
that profile was immediately rejected. With the correct sandbox profile, reading
the parent bundle/executable to derive its identity is refused. No host file
exception was added. Embedding the exact ad-hoc parent CDHash in service metadata
creates a signing cycle: modifying/signing the embedded service changes the
parent CDHash when resealed. Bundle-ID-only authentication is not an alternative.

The checked-in service therefore refuses all connections without provisioned
parent trust. The bridge pins the service's exact verified code hash, bounds a
synthetic payload to 64 KiB, refuses unexpected sequence/operations and has a
10-second wait. No VM/repository/provider/key operation is implemented. Public
`xpc_connection_get_pid` is unavailable for Catalyst; self-reported PID is only
diagnostic text, never used to signal or confirm exit. An echo stop reply and XPC
invalidation must not be treated as confirmed VM/process termination.

Next real decision/gate: a stable signing identity for mutual requirements, or an
independent authenticated capability bootstrap whose trust does not depend on
parent/service CDHash circularity. A Developer ID is not required merely to run
a local signing experiment, but no certificate was generated/installed here.
Even with identity solved, XPC lifetime/termination semantics and VM ownership
still require validation before durable revocation can report success.

```sh
python3 -B installer/Build-MacSandboxXpcProbe.py /absolute/new/approved/probe-directory
dotnet build CodeBadger.csproj -f net11.0-maccatalyst -c Release --no-restore \
  -p:RuntimeIdentifier=maccatalyst-arm64 -p:MacSandboxReleaseLaunchDiagnostic=true \
  -p:MacSandboxHelperBundle=/absolute/diagnostic-helper.app \
  -p:MacSandboxXpcProbeBundle=/absolute/new/approved/probe-directory
python3 -B tests/MacSandboxXpcProbe.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app
```

The last command proves the known fail-closed **negative** outcome, not successful
authenticated IPC. No signing-identity or permission fallback is performed.

## Native LaunchServices independent boot — locally proven, IPC still blocked

Direct `LSOpenCFURLRef` from the sandboxed Release Catalyst parent launches a
separately sandboxed native helper successfully. External harness evidence from
the helper's own container shows isolation checks, zero-network/zero-share VM
configuration, guest boot and VM stop. Exact helper entitlements remain App
Sandbox + virtualization; no inherit, app group, host-file or network entitlement
was added. The parent keeps its existing Release entitlement set.

The `/usr/bin/open` subprocess experiment was inconclusive from the sandboxed
parent (empty output/early return; redirecting to `/dev/stdout` also caused a wait
error). It is not used. The native API returns launch acceptance only. It does
**not** supply a helper PID, confirmed exit, authenticated IPC or cancellation
ownership. This milestone therefore does not unblock actual Release sessions.

For a local independent-launch bundle, the builder accepts
`--launchservices-fixture <fresh-lowercase-UUID-hex>`. That signed Info.plist marker
alone enables no-argument fixed boot and writes up to 16 KiB of fixed boot evidence
in the helper's container cache. No repository/provider traffic is logged. Ordinary
bundles still refuse no-argument startup. Fixture bundles are never distributable;
do not package one into Debug's normal startup/UI test flow.

Build the opt-in Release parent as below, with that marked helper, then run:

```sh
python3 -B tests/MacSandboxLaunchServices.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app
```

The test requires fresh evidence after launch, not a stale previous record. It
does not treat launch acceptance as sandbox readiness. Still required: an
authenticated XPC/anonymous-endpoint capability handoff that Catalyst and native
macOS both support, peer code-identity validation, bounded bidirectional IPC and
host-owned termination confirmation on revoke/EOF/timeout. The evidence file is
**not** such an IPC mechanism and must not evolve into a shared-directory fallback.

Public API compile probes on the Catalyst target show an additional constraint:
`NSXPCConnection.initWithServiceName:` is unavailable on Catalyst. The lower-level
public C `xpc_connection_create` and `xpc_connection_set_peer_code_signing_requirement`
are available. This suggests a small Catalyst-native C bridge to a bundled XPC
service as the next experiment, not reflection/private API bypasses of NSXPC.
Code-signing requirements must pin actual code identity (not just a bundle ID),
and their failure must prevent traffic; ad-hoc development identity is not a
distribution trust root. No runtime XPC service/IPC proof exists yet.

```sh
xcrun clang -target arm64-apple-ios17.0-macabi -fobjc-arc -fsyntax-only \
  tests/MacSandboxXpcAvailability.m
# Expected to fail: NSXPC service initializer is unavailable on Catalyst.
xcrun clang -target arm64-apple-ios17.0-macabi -fobjc-arc -fsyntax-only \
  -DCODEBADGER_PROBE_NSXPC tests/MacSandboxXpcAvailability.m
```

## Sandboxed Release-parent launch probe — BLOCKED

The opt-in `MacSandboxReleaseLaunchDiagnostic=true` build permits only Release
ARM64 with an explicit diagnostic helper. It adds a compile-time fixed boot-only
entrypoint, uses the existing Release parent App Sandbox/network-client profile,
and leaves ordinary Release helper bundling refused. It is an experiment that
automatically exits, not an app to distribute. No repository/provider/credential
flow is enabled. The .NET SDK also supplies the parent's existing allow-jit
entitlement; the helper retains exactly App Sandbox + virtualization, no inherit.

Locally reproduced on Apple Silicon/macOS 26.7.3: the same nested Release helper
boots and stops successfully when launched standalone. From the sandboxed
Catalyst parent, existing `Process.Start` spawning exits 133 with empty output
before helper `main`. Crash reports identify `EXC_BREAKPOINT / SIGTRAP` in
`_libsecinit_appsandbox`, annotation `SYSCALL_SET_USERLAND_PROFILE`. Thus signature
checks run but the helper cannot establish its separate sandbox under this spawn
route. VM startup and provider/file IPC never occur. Do not "fix" this by granting
inherit, host paths or network to the helper: that breaks the isolation contract.

```sh
dotnet build CodeBadger.csproj -f net11.0-maccatalyst -c Release --no-restore \
  -p:RuntimeIdentifier=maccatalyst-arm64 \
  -p:MacSandboxReleaseLaunchDiagnostic=true \
  -p:MacSandboxHelperBundle=/absolute/path/diagnostic-helper.app
python3 -B tests/MacSandboxReleaseLaunch.py \
  bin/Release/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app \
  --expect-spawn-refusal
```

Without `--expect-spawn-refusal` the test fails on the blocked launch; the explicit
flag tests the known negative result, never marks the sandbox Release-ready.
Next architecture gate: independently launched helper via LaunchServices/XPC with
authenticated, bounded host IPC and the same cancellation/termination barrier.
Current stdin/stdout transport cannot simply be preserved with LaunchServices.
Validate Catalyst support and capability binding before replacing it. Hardened
runtime, signing identity and Gatekeeper/GitHub install behavior remain separate
unproven gates; no Developer ID or notarization was used in this probe.

## Completed-review recovery milestone

Mac startup now discovers completed review records for configured active OpenCode
repositories. A history button opens read-only recovery; repository settings also
provide **Completed reviews**. The store lives in a private `mac-sandbox-reviews`
directory under app data. Normal repository sessions still do not produce records:
the general Mac session manager/start flow remains disabled. Diagnostic fixtures
stay in their own stores; they are not imported into the user store.

Discovery enumerates via `fdopendir`/`readdir` on a pinned no-follow descriptor,
accepts canonical host-generated names only, bounds entries (1,024), records (256)
and serialized bytes read per discovery (64 MiB), and fully revalidates records
before offering repository-bound summaries. Invalid records are reported as
unavailable, not displayed as recoverable changes or deleted. Pending files are
never offered. Recovery reloads and validates again; it cannot apply changes or
start a VM. Explicit confirmed discard revalidates binding/content and performs
one descriptor-relative unlink plus directory fsync. There is no recursive cleanup
or automatic pending-file repair. Same-user malicious host substitution remains
outside the stated threat model; Unix filesystem operations are not an attestation.

Standalone tests terminate separate processes at publication checkpoints: created,
written, file-flushed, linked, unlinked and directory-synced. A second process runs
discovery/reload. Before publication, pending files remain hidden. Between linkat
and unlink, the two-hardlink record is refused and retained for investigation.
After unlink, a complete validated single-link record may be recovered even if
the save caller never observed success. Publication reports success only after
directory fsync. These are **process-exit tests**, not power-loss/filesystem-crash
tests: APFS/hardware durability and whether stronger `F_FULLFSYNC` is needed remain
release validation work. Interrupted discard fsync failures are reported as
unconfirmed; refresh resolves the currently visible store state.

`tests/MacSandboxCatalystRestart.py` starts the actual Catalyst app three times:
save a fixed private fixture, restart/discover/reload/discard, restart/confirm
absence. Original contents remain unchanged; no helper, network, keys or provider
costs are involved. This validates app-process restart and Darwin filesystem ABI,
not automated click-through coverage of the recovery UI.

```sh
python3 -B tests/MacSandboxCatalystRestart.py \
  bin/Debug/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app
```

The Mac sandbox is **not enabled** by this helper. The existing fail-closed UI
and OpenCode startup guard remain unchanged. Windows uses its existing code.

## Proven locally

On Apple Silicon, a standalone native macOS `.app`, ad-hoc signed with only
`com.apple.security.app-sandbox` and `com.apple.security.virtualization`, can
boot Alpine Linux through Virtualization.framework and stop the VM. It has:

- zero network devices and no host network entitlement;
- zero shared directories and zero host storage devices;
- one virtio-socket device, reserved for future host/guest IPC;
- a bounded serial boot check, not a user terminal or OpenCode session.

The actual Debug MAUI/Catalyst app now packages the helper in `Contents/Helpers`
when explicitly requested. `MacSandboxHelperService` checks the containing app
signature, the nested helper signature, the exact two helper entitlements, and
the complete diagnostic event sequence. It starts only `--boot-check`, clears
the child environment, bounds diagnostic output, and terminates the child on
failure/cancellation/timeout. Catalyst spawning must not specify a working
directory (macOS returns errno 45); the helper uses absolute bundle resources.

Before starting the VM, the helper verifies that opening `/Users/Shared` and
connecting to loopback TCP are denied with a permissions error. The same checks
pass when launched by the real Debug CodeBadger app. This is a targeted runtime
check, not a proof covering every host path or every possible network operation.

The Alpine ARM64 `vmlinuz-virt` is a compressed EFI **zboot** executable.
`VZLinuxBootLoader` needs the decompressed Linux `Image` (ARM64 magic at offset
56). Passing the wrapper caused the previous VM-start failure. The builder
validates the wrapper's compression bounds and the decompressed image.

## Build and test

Use a netboot archive with a trusted upstream SHA-256. No download or automatic
update is performed. The builder reads only two exact regular archive entries,
does not extract arbitrary paths, and refuses an existing output directory.

```sh
python3 -B tests/MacSandboxKernel.py
python3 -B installer/Build-MacSandboxHelper.py \
  --archive /absolute/path/alpine-netboot.tar.gz \
  --sha256 <trusted-upstream-sha256> \
  --output /absolute/path/outside-repository/CodeBadgerSandboxHelper.app
python3 -B tests/MacSandboxBoot.py /absolute/path/outside-repository/CodeBadgerSandboxHelper.app
dotnet run --project tests/MacSandboxHelper/MacSandboxHelper.csproj
dotnet build CodeBadger.csproj -f net11.0-maccatalyst -c Debug --no-restore \
  -p:MacSandboxHelperBundle=/absolute/path/outside-repository/CodeBadgerSandboxHelper.app
python3 -B tests/MacSandboxCatalystBoot.py bin/Debug/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app
```

The default signing identity `-` is for local development only. It is **not**
Developer ID signing, notarization, or a Gatekeeper-ready GitHub release.
Bundle resources contain a hash manifest and are covered by the bundle
signature. This is not a protocol for trusting remotely supplied manifests.

Settings → Sandbox exposes **Test VM boot** only when a helper is packaged.
A successful diagnostic never enables repository sandbox settings or starts
OpenCode. The normal build does not download or build a guest image. Opt-in
helper packaging refuses Release and non-ARM64 configurations for now.

## Remaining security gates before enabling sessions

1. Validate a supported launch path for a **sandboxed Release parent** and
   Developer ID distribution. The current process-spawn test covers the local
   unsandboxed Debug Catalyst host only, with a separately sandboxed helper.
   LaunchServices/XPC behavior, hardened runtime, notarization and distribution
   are not proven. Do not add host file/network exceptions to make it work.
2. Build an immutable guest runtime containing OpenCode and a vsock agent.
   Validate actual host/guest transport; configuring a socket device alone
   does not prove transport. No virtual network adapter is allowed.
3. Implement host-side, descriptor-relative, no-follow Mac file selection and
   snapshot creation. Reject links, sensitive paths, traversal and excessive
   selections. Either configured size limit must refuse startup, including
   growth during copying; **never fall back to direct access**.
4. Transfer only the snapshot through bounded vsock messages; never share the
   original repository or grant the helper broad filesystem access.
5. Bind provider messages to the host-selected repository/model/endpoint and
   reuse the host approval broker. Keys stay exclusively in Catalyst.
6. On revocation, cancel requests and confirm VM/helper termination before
   reporting success. A broken helper/transport must fail closed.
7. Retrieve bounded output for originally selected files and require explicit
   review. Apply changes with no-follow handles, original-hash conflict checks
   and host-owned backups. Never apply guest-controlled paths directly.
8. Exercise the full flow, malicious guest output, size-limit races, permission
   revocation, crash cleanup and Windows regressions before enabling the UI.

Intel Macs are not supported by this milestone; they remain fail-closed.

## Vsock milestone

`--vsock-check` now performs a real bounded guest-to-host request, host echo and
guest acknowledgment over virtio-socket port 4050. The listener accepts a single
connection, checks fixed versioned payloads with little-endian length framing,
rejects trailing bytes and requires guest EOF. Reads/writes run off the VZ queue
with socket timeouts. No URL, command, file path or credentials are accepted.
The diagnostic passes standalone and from the actual Debug Catalyst app.

Alpine's vsock drivers are modules absent from the stock initramfs. For this
diagnostic, the builder reads only the three needed modules from the verified
archive's `modloop-virt` SquashFS. It appends a deterministic CPIO overlay with
those modules, a fixed init script and the locally compiled test executable.
It does not extract archive paths into the host filesystem.

Compile `guest/vsock-check.c` using a trusted ARM64 Linux static cross-compiler,
for example a checksum-verified Zig toolchain:

```sh
zig cc -target aarch64-linux-musl -static -Os -Wall -Wextra -Werror \
  Platforms/MacCatalyst/SandboxHelper/guest/vsock-check.c -o /absolute/temp/vsock-check
# In an isolated Python environment install dissect.squashfs==1.10.
# Add --vsock-check /absolute/temp/vsock-check to the helper builder invocation.
python3 -B tests/MacSandboxGuest.py
python3 -B tests/MacSandboxBoot.py /absolute/path/helper.app --vsock
# Build Catalyst with MacSandboxHelperBundle pointing to this new helper.
python3 -B tests/MacSandboxCatalystBoot.py bin/Debug/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --vsock
```

Settings exposes **Test VM connection**. It fails closed if the packaged image
has no vsock diagnostic. This is not yet the provider/file-transfer protocol.

## Mac snapshot milestone

`Services/MacSandboxWorkspace.cs` prepares a selected-only private snapshot on
Apple Silicon, independently of Windows workspace code. It opens every source
component with descriptor-relative `openat` and `O_NOFOLLOW`, rejects nonregular
files and hardlinks, hashes copied bytes, checks source metadata before/after,
and enforces both size limits during copying. It never returns direct mode.
Snapshot and repository ancestry must not overlap; output directories are 0700
and files 0600. Errors leave a private partial snapshot, never a runnable result.
Snapshot storage with explicit or inherited macOS ACLs is refused, even when
its Unix mode appears private.

Only explicit file selections work yet. Directory expansion, UI browsing,
guest transfer, capture/review and safe application are not connected. Host
source writers are not locked out by these Unix descriptor checks; metadata
checks detect ordinary concurrent modifications, not a malicious host process
with the same user's privileges. Broader host-process compromise is not covered.

```sh
CODEBADGER_TEST_TEMP=/absolute/approved/canonical/temp \
  dotnet run --project tests/MacSandboxHelper/MacSandboxHelper.csproj
```

Tests cover selected-only contents/hashes, exact size boundaries, both size-limit
refusals, traversal, sensitive paths, symlinks in any selected component,
hardlinks, FIFO refusal, overlapping trees and unsafe snapshot-parent modes.
Fixtures are left in the indicated temporary directory for inspection.

## Selected-file transfer milestone

`MacSandboxWorkspace.WriteTransferAsync` streams only the prepared snapshot's
manifest paths, rechecking file types, lengths, hashes, private root permissions,
ACLs and size limits. It sends a bounded binary stream to helper stdin, not a
repository/snapshot host path. The helper forwards validated entries over vsock
port 4051. The guest creates `/workspace` privately and uses no-follow
descriptor-relative creation with exclusive files, never archive extraction.

For diagnostics the guest reads each created file back and the helper compares
SHA-256 with the sent content. Success requires the final marker and clean EOF,
then the VM is stopped. This exercises storage/transport correctness, not guest
attestation: a compromised guest could fake its responses. Per-file traffic is
chunked at 64 KiB, and only conservative ASCII paths are supported for now.

Build `guest/workspace-transfer.c` with the same static Linux cross-compiler and
add `--workspace-check /absolute/temp/workspace-transfer` to the helper builder
(together with `--vsock-check`). Then run:

```sh
python3 -B tests/MacSandboxTransfer.py /absolute/path/helper.app
# Build Catalyst with MacSandboxHelperBundle pointing to that helper.
python3 -B tests/MacSandboxCatalystBoot.py bin/Debug/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --workspace
```

The real Catalyst diagnostic creates synthetic selected/unselected fixtures in
its cache, snapshots only the selected files and checks VM transfer/shutdown.
There is no repository session entry point or UI enablement. Malicious protocol
tests cover traversal, sensitive paths, duplicate files, limits, truncation and
trailing bytes. Snapshot mutation is rejected by the host stream writer.

## Provider preparation and runtime probe

`Services/MacSandboxProviderProtocol.cs` adds a separate Mac host-bound request
handler using the existing approval broker. It accepts completion JSON only,
pins the host model, rejects guest authority/credential fields and duplicates,
requires non-streaming bodies, propagates cancellation and bounds requests,
replies and request count. This is **not wired to a live VM session** yet;
protocol unit tests use a synthetic callback, not the network.

`--provider-check` now tests the actual guest → vsock (port 4052) → helper →
Catalyst callback → guest chain. The helper forwards one bounded base64-encoded
request event and reads one bounded length-prefixed reply from stdin. Catalyst
validates the isolation/configuration sequence and binds the request through
`MacSandboxProviderProtocol` before responding. The diagnostic callback is
synthetic; it does not access provider settings, credentials or the network.
Malformed, oversized, truncated and trailing replies fail closed.

```sh
# Compile guest/provider-check.c as a static ARM64 Linux executable.
# Add --provider-check /absolute/temp/provider-check to the helper builder.
python3 -B tests/MacSandboxProviderRelay.py /absolute/path/helper.app
# Package that helper in the Debug Catalyst build, then:
python3 -B tests/MacSandboxCatalystBoot.py bin/Debug/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --provider
python3 -B tests/MacSandboxCatalystBoot.py bin/Debug/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --cancellation
```

The helper handles SIGTERM on its Virtualization queue, stops the VM and exits
unsuccessfully. Catalyst confirms helper exit, falling back to a forced kill
only if graceful shutdown times out. Tests exercise termination while waiting
for a host reply and verify `vm-stopped` before unsuccessful exit. This proves
diagnostic cancellation, **not** repository permission revocation: there is no
Mac repository session owner connected to `SandboxPermissionService` yet.

A local exploratory Linux runtime probe ran OpenCode 2.4.2 ARM64 musl
`--version` in a no-network VM. The CLI npm archive was verified against its
published SHA-512. The musl CLI also needs Alpine libstdc++/libgcc and a normal
guest `/dev` setup with devtmpfs and `/dev/shm`; without that setup Bun aborted.
The exploratory probe also disabled JSC JIT, so it does not establish whether
that setting is required. Runtime libraries, licensing/provenance verification,
image packaging and real provider/agent execution remain unimplemented; no
exploratory runtime was bundled into the production helper.

The runtime probe is now reproducible as an **optional diagnostic bundle**.
Compile `guest/runtime-check.c`, then supply `--runtime-check` and local archive
paths/checksums for OpenCode, libgcc and libstdc++ to the builder. The builder
reads only exact regular entries, refuses symlinks/duplicates and verifies the
caller-supplied SHA-256 for each archive. The caller must establish checksum
trust/provenance separately; computing a checksum of an untrusted download is
not authenticity verification. No runtime download is automated.

The native App Sandbox helper and the actual Debug Catalyst app both pass
`--runtime-check`: the guest executes OpenCode, checks its exit status/version,
and confirms that result through vsock before shutdown. The diagnostic runtime
uses JIT disabled, devtmpfs and `/dev/shm`. It is not a ready-to-distribute
runtime: license notices/source obligations, authenticated update metadata and
a working provider-backed OpenCode agent loop remain security/release gates.

```sh
python3 -B tests/MacSandboxRuntime.py
python3 -B tests/MacSandboxBoot.py /absolute/path/runtime-helper.app --runtime
python3 -B tests/MacSandboxCatalystBoot.py bin/Debug/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --runtime
```

## Review primitives

`MacSandboxWorkspace.ReadReviewAsync` decodes bounded stopped-guest contents in
the host's original manifest order. It accepts no guest file paths, refuses extra
entries/trailing bytes and represents missing files as review-only deletions.
`ApplyModification` is an explicit host approval operation for existing files:
it checks the original hash, pins no-follow directory/file descriptors, rejects
hardlinks, uses an advisory exclusive lock, saves a private durable backup and
restores the original if a write fails. Deletion and new-file application are
not supported. No automatic guest-to-repository write is enabled.

The review stream is not connected to the guest/session shutdown yet. Callers
must stop guest writers before retrieving output. Unix advisory locks do not
exclude malicious same-user host processes; a full host compromise is outside
this threat model. Tests cover review path binding, backups, successful
application, original conflicts, extra output and refusal to apply deletions.

## Embedded SDK preparation

`Resources/Raw/mac-sandbox/` now contains a separate Mac guest SDK runner and
Unix-socket provider transport. Windows assets are untouched. The transport
bounds both frames, requires clean EOF, forces non-streaming host completion,
synthesizes the OpenAI SSE shape inside the guest, rejects direct destinations,
and handles abort/closed/quota states. Its fixed socket is
`/run/codebadger/provider.sock`; it does not listen on TCP.

`guest/provider-proxy.c` compiles as a static ARM64 Linux Unix-to-vsock relay on
port 4053, with one request at a time, frame/whole-request bounds, clean EOF and
fail-closed quota handling. This relay is **not bundled or booted yet**. The
existing one-request diagnostic on port 4052 is not the production session
relay and does not accept connections on 4053.

The SDK runner refuses non-Linux execution or a working directory other than
`/workspace`, reads host model settings from a fixed guest path, disables
project configuration discovery, uses embedded OpenCode without a listener and
injects the Mac broker fetch. It deliberately refuses session execution until
the guest lifecycle/control agent is connected. No API key is staged.

```sh
node tests/MacSandboxTransport.mjs
# Optional smoke test with pinned @opencode/sdk 2.4.2 in isolated test modules:
CODEBADGER_SDK_TEST_MODULES=/absolute/isolated/node_modules \
CODEBADGER_TEST_TEMP=/absolute/approved/temp \
  node tests/MacSandboxSdkProbe.mjs
```

The embedded SDK smoke test passes on the host with a synthetic callback and
no HTTP listener. It does **not** prove Linux SDK dependencies/native modules,
guest runtime packaging, agent tools, permission revocation or stop/review.
Those are the next gates before a real repository session can be enabled.

### Resolved Linux SDK crash and combined provider smoke test

An exploratory Apple Silicon VM with Alpine Node 24.22.3 and locally restored
`@opencode/sdk` 2.4.2 Linux ARM64/musl dependencies successfully starts the
embedded SDK (`urls: []`) and creates a session. The first `sessions.generate`
initially terminated with **Segmentation fault**. The probe uses no real provider or credentials, no network
devices and no host directory sharing. Host Node 24.11.0 executes the equivalent
synthetic generation successfully.

Exploratory dependencies/VM images are in the approved session temporary folder,
not default app assets. A guest ptrace probe located the fault inside Node:
`icu_78::Normalizer2::getInstance` returned null, followed by a null dereference.
The manually assembled image omitted Alpine's separate ICU data dependency.
Adding `icu-data-full` 78.1 and setting `ICU_DATA=/usr/share/icu/78.1` resolves
the reproduction: Unicode normalization and synthetic SDK generation succeed.
No sandbox rights, network adapter or original repository exposure were added.
The resolved dependency graph also warns
that `@opentui/core` expects Node >=26.4.0, so Node-version compatibility must be
checked. Do not treat CLI `--version` success as proof of SDK/agent readiness.
The new `MacSandboxSdkRuntime.py` validates an offline diagnostic archive and
requires Node ARM64 ELF, pinned SDK 2.4.2 and matching ICU data. It rejects links,
duplicates, traversal, file/directory conflicts and oversized entries. The
archive checksum verifies bytes only; dependency authenticity, lockfiles,
licenses and authenticated updates still need a release workflow. Local
experimental runtime archives are not GitHub-release-ready.

`sdk-smoke.mjs` checks ICU presence before invoking normalization and requires
successful synthetic generation from an embedded SDK with no listener. A
native sandboxed helper now passes `--sdk-check`, including from actual Debug
Catalyst. The optional builder arguments are `--sdk-runtime` and
`--sdk-runtime-sha256`.

With `--sdk-provider-proxy` (compiled `guest/provider-proxy.c`) and
`--vsock-check` for kernel modules, `--sdk-provider-check` exercises a complete
generation through guest SDK → Unix socket → vsock 4053 → native helper →
Catalyst's host-bound synthetic provider callback → guest SDK. Success requires
both the relay's completion and the SDK's exact synthetic result before VM
shutdown. The helper accepts one provider connection only in this diagnostic;
this is not a multiple-turn production session or guest attestation.

```sh
CODEBADGER_TEST_TEMP=/absolute/approved/temp python3 -B tests/MacSandboxSdkRuntime.py
python3 -B tests/MacSandboxBoot.py /absolute/path/sdk-helper.app --sdk
python3 -B tests/MacSandboxCatalystBoot.py bin/Debug/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --sdk
python3 -B tests/MacSandboxCatalystBoot.py bin/Debug/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --sdk-provider
```

Mac repository execution remains disabled until agent tools, selected-file
transfer plus generation in one session, permission revocation and complete
stop/review lifecycle are tested end to end.

## Combined selected-file edit and review diagnostic

`--sdk-workspace-check` now imports only a synthetic `selected.txt` snapshot,
runs an OpenCode SDK agent turn with an actual `edit` tool call supplied by a
synthetic model callback, waits for the turn, closes the SDK, and captures the
file through vsock port 4054. The helper waits for import, SDK completion and
captured output, stops the VM, and only then emits `workspace-review`.

The host binds returned bytes to its snapshot manifest and checks the original
synthetic source remains unchanged. No automatic application occurs, no user
repository is used, no credentials enter the guest, and no network device or
shared host folder exists. This diagnostic uses an in-guest synthetic provider;
the separate SDK-provider diagnostic covers the host provider path. Combining
both with multiple requests and revocation is still required for real sessions.

Build `guest/review-check.c` and supply `--sdk-review-check` alongside the offline
SDK runtime, `--vsock-check`, and `--workspace-check` executable. Then:

```sh
python3 -B tests/MacSandboxWorkspaceReview.py /absolute/path/helper.app
# Package this helper in the Debug Catalyst build:
python3 -B tests/MacSandboxCatalystBoot.py bin/Debug/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --sdk-workspace
```

The one-file review helper does not support arbitrary paths, deletion or new
files; it is a bounded diagnostic, not the full session capture agent. Successful
guest output is not attestation against a compromised guest. SDK writer exit is
ordered before capture by the fixed init script, and the VM is fully stopped
before host review delivery. Original source is never shared with the VM.

## Host-provider combined session diagnostic

`--sdk-session-check` combines selected-only import, multiple SDK requests
through Unix socket/vsock 4053 to a host-bound synthetic model, an actual SDK
edit tool call, guest writer exit, review capture and VM-stop before delivery.
The helper accepts one provider connection at a time with a 100-request quota;
snapshot stdin remains open for subsequent bounded provider reply frames.
Snapshot transfer completes before host provider reply writes begin.

Build a diagnostic bundle with both `--sdk-review-check` and
`--sdk-provider-proxy`, plus the offline SDK archive and workspace/vsock guest
executables. No real provider/key is used by these entry points:

```sh
python3 -B tests/MacSandboxSession.py /absolute/path/helper.app
python3 -B tests/MacSandboxSession.py /absolute/path/helper.app --cancel
python3 -B tests/MacSandboxCatalystBoot.py bin/Debug/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --sdk-session
```

The combined test passes with three host requests (title, edit, continuation).
Cancellation while awaiting the second host reply stops the VM and emits no
review. The actual Catalyst test verifies returned modification and unchanged
original fixture. These tests prove callback/transport/lifecycle ordering, not
the durable permission store's revocation flow or real HTTPS provider access.
Mac repository sessions are still disabled and Windows code is unchanged.

## Durable permission revocation diagnostic

`MacSandboxSessionLifetime` is a host-owned repository stop barrier. It cancels
the running operation and waits for that operation's helper cleanup, rather
than treating cancellation itself as termination. Racing starts are blocked
once revocation begins. Unconfirmed termination faults stay fail-closed; the
current conservative barrier lasts for the app lifetime (there is no guest
operation that can clear it).

On Catalyst, `SandboxPermissionService.RevokeAsync` now waits for this barrier
before the existing terminal stop and durable revocation commit. The Windows
revocation path is unchanged. No production Mac repository session is enabled
by this wiring; only the repository-bound helper diagnostic uses the barrier.

The actual Catalyst revocation test uses an isolated permission store in cache,
a synthetic repository ID, a real sandboxed helper and the real host broker.
The broker request remains in an unapproved-origin callback: no HTTP connection
is opened, no credentials are used, and no user approvals are modified.
Revocation cancels the broker approval wait, stops the helper/VM and only then
persists `RevokedAt`. Tests also check cleanup waiting, restart races and
refusal to report success after an unconfirmed termination.

```sh
# Package a diagnostic helper built with --provider-check:
python3 -B tests/MacSandboxCatalystBoot.py bin/Debug/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --revocation
```

Remaining gates include HTTPS provider requests, full multi-turn repository
session ownership, revocation during those sessions, image distribution and
runtime provenance/licensing. A genuine provider request requires an explicit
test choice and must not silently use stored user credentials or spend tokens.

## Key-free HTTPS broker diagnostic

The explicit Debug-only `--mac-sandbox-https-check` (test wrapper `--https`)
runs a real isolated guest request through vsock into the actual host broker.
The host ignores guest prompt/destination data and performs one fixed GET to
`https://example.com/`, using a dedicated cache approvalstore and a synthetic
repository ID. No stored settings, provider credentials or model tokens are
used. The diagnostic grants only that origin, checks the public fixture, sends
the guest only its fixed synthetic reply, confirms helper exit and durably
revokes the test grant. A fresh permission service verifies the saved revocation.

The same diagnostic checks refusal of denied approvals, plaintext HTTP,
loopback and private IPv4 endpoints. These checks do not open another HTTPS
connection. A failure remains an unsuccessful diagnostic, never a reason to
enable repository sandbox execution or bypass TLS/public-address checks.

```sh
# Requires a packaged helper built with --provider-check. Explicit network test:
python3 -B tests/MacSandboxCatalystBoot.py bin/Debug/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --https
```

This demonstrates host HTTPS, approval persistence, revocation and guest relay,
not real chat-completions authentication or model execution. End-user Mac
repository sessions and Release helper packaging remain disabled.

## Guest session control module

`Resources/Raw/mac-sandbox/session-control.mjs` implements a bounded framed guest
control protocol for `prompt`, `interrupt` and `stop`. IDs must increase, only
documented fields are accepted, prompts/assistant text and queued events are
bounded, and concurrent prompt turns are refused. Interrupt joins the admitted
turn; stop joins writers and closes the SDK before emitting `sdk-closed`.
Unexpected control EOF also shuts down the SDK. Failed event delivery or turns
fail closed, and raw provider/tool error bodies are not sent through events.

`sdk-runner.mjs` now uses this controller with inherited guest pipes and fixed
host-staged guest paths. It checks ICU data and session-config file type/size
before startup. It is still **not launched for user repositories**: the verified
guest lifecycle launcher and full app/helper/vsock control channel are not yet
wired. `sdk-closed` is not VM termination or approval to apply edits; host VM
stop and review validation remain mandatory.

Unit tests cover fragmented/truncated frames, replay/extra fields, overlapping
prompts, interrupt/stop joining, failed outputs and EOF cleanup. The host SDK
compatibility test exercises a real agent turn through this controller. The
Linux combined diagnostic uses it for prompt/interrupt/stop and still passes
selected-file edit, three host-provider requests and review after VM-stop.

```sh
node tests/MacSandboxControl.mjs
CODEBADGER_SDK_TEST_MODULES=/absolute/isolated/node_modules \
CODEBADGER_TEST_TEMP=/absolute/approved/temp node tests/MacSandboxSdkProbe.mjs
```

Pending: interactive controls across the host boundary, runtime installation,
session UI, full-session revocation, and authenticated model-provider testing.

## Interactive vsock control diagnostic

`--sdk-control-check` now runs the real guest controller on vsock port 4055.
The native guest `control-check.c` gives Node ordinary pipes and relays them to
the fixed vsock connection (libuv cannot use AF_VSOCK directly as stdio). The
native macOS `ControlRelay` passes bounded frames in both directions, and the
host `MacSandboxControlDiagnostic` validates a fixed two-turn state sequence.
No TCP listener, host directory share, arbitrary host executable or credentials
are provided. Node/SDK stay inside Linux.

The standalone VM test and actual Catalyst diagnostic both pass two host
prompts/replies, interrupt, `sdk-closed`, control completion and VM-stop. An
oversized command frame terminates the VM unsuccessfully. SDK-close is never
treated as VM termination. This is still a synthetic diagnostic: interactive
UI controls, provider traffic, selected-file import/review and revocation must
be combined in one full session before user repositories can be enabled.

Compile `guest/control-check.c` with the static ARM64 cross-compiler and add
`--sdk-control-check` to the builder together with the offline SDK runtime and
`--vsock-check` for kernel modules:

```sh
python3 -B tests/MacSandboxVsockControl.py /absolute/path/helper.app
python3 -B tests/MacSandboxVsockControl.py /absolute/path/helper.app --malformed
python3 -B tests/MacSandboxCatalystBoot.py bin/Debug/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --control
```

## Interactive selected-file review diagnostic

`--sdk-interactive-check` combines selected-file import, the real vsock control
channel, two SDK prompt turns, an actual edit tool call on the guest copy,
interrupt/stop, guest writer exit, review capture and VM-stop before delivery.
The host sends the snapshot before command frames; no simultaneous readers
consume helper stdin during the import phase. The native control parent joins
Node exit before the fixed review executable runs.

The actual Catalyst test checks the returned `selected.txt` modification and
unchanged original fixture. Cancellation during a turn stops the VM and
publishes no review. Host parser tests refuse reversed review/VM-stop order.
The model remains a synthetic in-guest callback in this diagnostic; combining
interactive controls with host provider replies requires separate authenticated
IPC lanes or a single framed multiplexed channel to avoid sharing stdin readers.
Do not enable repository sessions using the current diagnostic channels.

Build with `--sdk-control-check` and `--sdk-review-check`, plus SDK runtime,
vsock modules and workspace-transfer executable:

```sh
python3 -B tests/MacSandboxVsockControl.py /absolute/path/helper.app --interactive
python3 -B tests/MacSandboxVsockControl.py /absolute/path/helper.app --interactive --cancel
python3 -B tests/MacSandboxCatalystBoot.py bin/Debug/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --interactive
```

## Multiplexed interactive host-provider diagnostic

`--sdk-mux-check` combines interactive host commands, selected-file snapshot,
multiple host provider callbacks, actual SDK edit and stopped-VM review. After
the snapshot import phase, `HostInputMux` is the only helper stdin reader.
Frames have a 9-byte header: lane byte, little-endian UInt32 request ID and
little-endian UInt32 payload length. Control lane 1 requires request ID zero
and <=64 KiB payload; provider lane 2 requires the currently pending host
request ID and <=1 MiB reply. One provider request is pending at a time, with
100-request quota and at most eight queued control frames. Invalid lanes,
unsolicited/mismatched replies and truncated input fail closed.

The actual Catalyst diagnostic passes two prompts, four synthetic provider
requests, selected-file edit, SDK-close and VM-stop before host review. No real
provider credentials or repository data are used. Negative VM tests confirm
invalid lanes, wrong IDs, unsolicited responses, truncation and cancellation
stop without review. These are still fixed diagnostic entry points, not the
end-user sandbox runtime/UI; release provenance, general file manifests and
full-session durable revocation remain required before enablement.

Build with SDK runtime, control/review executables, provider proxy and
workspace/vsock executables, then:

```sh
python3 -B tests/MacSandboxMux.py /absolute/path/helper.app
python3 -B tests/MacSandboxMux.py /absolute/path/helper.app --wrong-id
python3 -B tests/MacSandboxMux.py /absolute/path/helper.app --invalid-lane
python3 -B tests/MacSandboxMux.py /absolute/path/helper.app --unsolicited
python3 -B tests/MacSandboxMux.py /absolute/path/helper.app --truncated
python3 -B tests/MacSandboxMux.py /absolute/path/helper.app --cancel
python3 -B tests/MacSandboxCatalystBoot.py bin/Debug/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --mux
```

## Full interactive diagnostic revocation

The repository lifetime barrier now wraps the complete selected-file,
interactive-control, multiplexed-provider VM diagnostic. The real Catalyst
test uses a private permission store and the actual host broker, holding its
request in a denied-by-default approval wait. Revocation cancels broker work,
joins helper cleanup and only then saves `RevokedAt`. A fresh permission service
checks persistence; the original selected fixture remains unchanged and no
review callback is accepted from the canceled operation.

Two cases pass: revocation at the first pending model request, and revocation
after the SDK returned the exact successful selected-file edit tool result,
while the continuation request is awaiting approval. The latter uses synthetic
host responses up to the edit; it never sends credentials or opens HTTP. The
tool result is diagnostic evidence, not guest attestation. Even an already
modified guest copy must never be applied to the original during revocation.

```sh
# Package a helper with SDK runtime, workspace/control/review and provider proxy:
python3 -B tests/MacSandboxCatalystBoot.py bin/Debug/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --mux-revocation
python3 -B tests/MacSandboxCatalystBoot.py bin/Debug/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --edited-revocation
```

The fixed one-file runtime remains diagnostic-only. General manifests, safe
runtime distribution/licensing, end-user session UI and real authenticated
model-provider access are not enabled by these tests. Windows remains on its
existing session and permission paths.

## Manifest-order guest review

Guest import now records all selected paths, in host order, in a manifest
outside `/workspace`. Review opens only those paths using descriptor-relative
no-follow traversal; it does not discover new files in the guest tree. It
rejects nonregular files, symlinks/hardlinks, invalid manifests and oversized
output. Missing selected paths are represented as review-only deletions, which
the host does not automatically apply. Returned bytes contain lengths/content
in manifest order, not guest-selected target paths.

The real interactive mux diagnostic now passes three selected files: modified
text, unchanged nested binary and empty nested text. Catalyst's host decoder
returns only the modification and verifies the original fixture is unchanged.
The synthetic edit target is still `selected.txt`; general interactive user
prompts/model configuration and selection UI are not enabled yet.

The diagnostic review transfer retains a **1 MiB total output cap** in addition
to configured file/selection limits. Exceeding a cap refuses the operation and
never grants direct access. A production review transfer needs bounded chunked
host staging rather than one base64 diagnostic event. The manifest is not
attestation against a compromised guest; the trusted host's original manifest
and hashes remain authoritative.

```sh
python3 -B tests/MacSandboxMux.py /absolute/path/helper.app --multiple-files
python3 -B tests/MacSandboxCatalystBoot.py bin/Debug/net11.0-maccatalyst/maccatalyst-arm64/CodeBadger.app --mux
```

## Chunked interactive review diagnostic

Interactive/mux review now emits sequential `review-chunk` events (<=64 KiB
decoded each) after VM-stop, followed by `review-complete` with chunk count,
total byte length and SHA-256. The host rejects missing/reordered/duplicated
chunks, invalid sizes/base64, mismatched completion/hash and partial output.
It still decodes returned data only against the original host manifest, never
guest-provided application paths. Cancellation publishes no review chunks.

The additional diagnostic stream cap is now derived from configured workspace
quotas rather than the former fixed diagnostic ceiling. This is
not the final full-size review architecture: the helper and diagnostic host
still assemble a bounded in-memory payload before exposing file changes.
Large production review needs host-private staging/streaming and recovery.
No size failure permits direct repository access. Noninteractive legacy
diagnostic entry points retain their small-output expectations.

The real VM test passes four selected files with >2 MiB binary review content,
alongside two interactive prompts, four synthetic provider requests and edit
on selected text. Actual Catalyst mux decoding passes as well. Unit tests
exercise chunk bounds/order, final hashes and incomplete streams.

```sh
python3 -B tests/MacSandboxMux.py /absolute/path/helper.app --multiple-files --large-review
```

## Anonymous host review staging

The interactive Catalyst path now receives review chunks into a host-private
0600 file opened relative to a checked no-follow staging parent. Its pathname
is unlinked immediately: the open descriptor remains readable/writable, but
there is no named guest-content file to survive cancellation or host process
exit. Explicit/inherited ACLs and writable-by-others parents are refused.
The stream hash is computed incrementally; the host decodes files directly
from staging instead of rebuilding a giant base64 review event.

Captured changes remain private to the helper operation until successful
helper exit. Bad chunk sequence, incomplete streams and failed/canceled helper
operations do not publish review. Tests verify anonymous-file visibility,
content integrity, disposal cleanup and unsafe parent refusal. Actual Catalyst
mux and revocation-after-edit checks continue to pass.

This removes the host's whole-stream buffering during chunk reception, but
individual changed file contents and the helper's quota-bounded diagnostic capture
are still bounded in-memory. The diagnostic cap is intentionally unchanged.
This is not durable recoverable review storage: crash recovery UI and production
helper-side streaming remain work before enabling real repository sessions.

## Helper-side anonymous review spool

The native helper now captures guest review into its own anonymous 0600 file,
not a whole-review `Data` buffer. It unlinks the pathname before later setup,
checks host ownership/mode and zero hardlink count, sets close-on-exec, hashes
incrementally and reads at most 64 KiB per transmitted chunk after VM-stop.
Cancel/error paths close the descriptor or terminate the helper, leaving no
named guest-content file. Legacy noninteractive diagnostics still refuse
large single-event output rather than silently allocating it.

The >2 MiB multi-file interactive VM test, actual Catalyst mux test and
revocation-after-edit tests pass. A native spool regression checks contents,
chunk order/hash, no named files, cleanup and quota-bound refusal:

```sh
CODEBADGER_TEST_TEMP=/absolute/approved/temp python3 -B tests/MacSandboxReviewSpool.py
```

Both helper and Catalyst now use anonymous staging for the review stream. The
configured diagnostic cap remains bounded by workspace limits and storage exhaustion is
tested. Changed file content is still decoded into bounded host `FileChange`
objects. Durable review recovery and an installable verified runtime remain
separate requirements; user repository execution remains disabled.

## Completed review persistence

`MacSandboxReviewStore` stores only completed host-decoded changes, bound to a
repository ID/path with original and updated hashes. The caller must confirm
helper exit before saving. Records are bounded, use host-private 0600 files in
a no-follow pinned private directory, and publish via same-directory link
without overwriting any existing record. File content is flushed before
publication and the directory is fsynced. Pending files never have valid
`review-<id>.json` names and are not loaded as completed reviews.

Loading checks binding, limits, regular file/no hardlinks, ACLs, private mode,
unique safe paths and content hashes. It never applies edits, starts a VM or
changes repository content. A malformed/corrupt/missing review is an error,
not permission to silently discard it or resume work. This is local host-owned
integrity checking, not protection against a malicious same-user host process
capable of rewriting both record and hashes.

The actual Catalyst mux diagnostic saves its completed VM review, reconstructs
the store service, reloads it and checks original source is unchanged. Unit
tests cover reload, binding, permissions, content tampering, truncation,
pending-file refusal and symlink refusal. Durable records persist until an
explicit future review/discard workflow; startup discovery, recovery UI,
pending cleanup and full crash-point testing are still not connected.
