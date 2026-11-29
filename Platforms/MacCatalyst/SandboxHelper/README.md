# Native macOS VM helper — boot milestone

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

A local exploratory Linux runtime probe ran OpenCode 2.4.2 ARM64 musl
`--version` in a no-network VM. The CLI npm archive was verified against its
published SHA-512. The musl CLI also needs Alpine libstdc++/libgcc and a normal
guest `/dev` setup with devtmpfs and `/dev/shm`; without that setup Bun aborted.
The exploratory probe also disabled JSC JIT, so it does not establish whether
that setting is required. Runtime libraries, licensing/provenance verification,
image packaging and real provider/agent execution remain unimplemented; no
exploratory runtime was bundled into the production helper.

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
