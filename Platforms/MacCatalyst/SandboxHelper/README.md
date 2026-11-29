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
```

The default signing identity `-` is for local development only. It is **not**
Developer ID signing, notarization, or a Gatekeeper-ready GitHub release.
Bundle resources contain a hash manifest and are covered by the bundle
signature. This is not a protocol for trusting remotely supplied manifests.

## Remaining security gates before enabling sessions

1. Package and launch the native helper from the actual Catalyst application.
   The local standalone test does **not** prove parent sandbox inheritance,
   LaunchServices/XPC behavior, helper authentication, release signing, or
   distribution. Do not add host file/network exceptions to make it work.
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
