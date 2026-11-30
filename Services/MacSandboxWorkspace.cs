using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace CodeBadger.Services;

/// <summary>
/// Mac-only snapshot preparation. Every source path component is opened relative
/// to a pinned directory descriptor with O_NOFOLLOW. No direct access fallback.
/// Only explicit regular-file selections are supported in this milestone.
/// </summary>
public static class MacSandboxWorkspace
{
    private const int NoFollow = 0x100, DirectoryFlag = 0x100000, CloseOnExec = 0x1000000;
    private const int SearchOnly = 0x40000000;
    private const int NonBlock = 4, ReadOnly = 0, WriteOnly = 1, CreateFlag = 0x200, Exclusive = 0x800;
    private const ushort TypeMask = 0xf000, Regular = 0x8000, DirectoryType = 0x4000;
    private const int SymlinkType = 0xa000, AtSymlinkNoFollow = 0x20;

    /// <summary>Create an anonymous host-private staging file. Unix unlink
    /// removes its pathname immediately; the descriptor survives until close.
    /// Process exit therefore cannot leave review contents in a named file.</summary>
    internal static FileStream CreateReviewStagingStream(string privateParent)
    {
        RequireMac();
        using var parent = OpenDirectory(Absolute(privateParent));
        var info = Info(parent);
        if (info.User != geteuid() || (info.Mode & 0x12) != 0)
            throw new UnauthorizedAccessException("Review staging parent must be host-owned and not writable by others.");
        RefuseAcl(parent, allowDenyOnly: true);
        string name = "mac-review-" + Guid.NewGuid().ToString("N");
        var file = OpenAt(parent, name, 2 | CreateFlag | Exclusive, 0x180); // O_RDWR, 0600
        try
        {
            RefuseAcl(file);
            if (unlinkat(Fd(parent), name, 0) != 0) throw NativeError();
            return new FileStream(file, FileAccess.ReadWrite);
        }
        catch { file.Dispose(); throw; }
    }

    /// <summary>Serialize a host snapshot then pass only a read-only anonymous
    /// descriptor. No writable capability or snapshot pathname crosses XPC.</summary>
    internal static async Task<FileStream> CreateReadOnlyTransferAsync(string privateParent,
        SandboxWorkspace.PreparedWorkspace workspace, CancellationToken token = default)
    {
        RequireMac();
        using var parent = OpenDirectory(Absolute(privateParent));
        ValidatePermissionParent(parent);
        string name = "mac-transfer-" + Guid.NewGuid().ToString("N");
        try
        {
            Stat written;
            using (var handle = OpenAt(parent, name, WriteOnly | CreateFlag | Exclusive, 0x180))
            {
                RefuseAcl(handle);
                using var output = new FileStream(handle, FileAccess.Write);
                await WriteTransferAsync(workspace, output, token);
                output.Flush(flushToDisk: true);
                written = Info(handle);
                long maximumTransportBytes = MaximumTransferBytes(workspace);
                if (written.Size > maximumTransportBytes)
                    throw new InvalidDataException("XPC snapshot transport exceeds the configured workspace quota; startup refused.");
            }
            var reader = OpenAt(parent, name, ReadOnly | NonBlock);
            try
            {
                ValidateFile(Info(reader));
                RefuseAcl(reader);
                if (!Unchanged(written, Info(reader))) throw new IOException("Transfer record changed before read-only handoff.");
                if (unlinkat(Fd(parent), name, 0) != 0) throw NativeError();
                if (Info(reader).Links != 0 || (fcntl(Fd(reader), 3, 0) & 3) != ReadOnly)
                    throw new UnauthorizedAccessException("Anonymous read-only transfer capability required.");
                return new FileStream(reader, FileAccess.Read);
            }
            catch { reader.Dispose(); throw; }
        }
        finally { unlinkat(Fd(parent), name, 0); }
    }

    internal static string PrepareReviewDirectory(string hostParent)
    {
        RequireMac();
        using var parent = OpenDirectory(Absolute(hostParent));
        var info = Info(parent);
        if (info.User != geteuid() || (info.Mode & 0x12) != 0)
            throw new UnauthorizedAccessException("Review parent is not host-owned.");
        RefuseAcl(parent, allowDenyOnly: true);
        const string name = "mac-sandbox-reviews";
        if (mkdirat(Fd(parent), name, 0x1c0) != 0 && Marshal.GetLastPInvokeError() != 17) throw NativeError();
        using var directory = OpenAt(parent, name, ReadOnly | DirectoryFlag);
        ValidatePrivateStorage(directory);
        if (fsync(Fd(parent)) != 0) throw NativeError();
        return Path.Combine(Absolute(hostParent), name);
    }

    /// <summary>Read-only startup discovery. Do not create storage or change
    /// permissions merely because the home page was opened.</summary>
    internal static string? FindExistingReviewDirectory(string hostParent)
    {
        RequireMac();
        string root = Absolute(hostParent);
        using var parent = OpenDirectory(root);
        SafeFileHandle directory;
        try { directory = OpenAt(parent, "mac-sandbox-reviews", ReadOnly | DirectoryFlag); }
        catch (IOException error) when (error.InnerException is Win32Exception { NativeErrorCode: 2 }) { return null; }
        using (directory)
        {
            var info = Info(parent);
            if (info.User != geteuid() || (info.Mode & 0x12) != 0)
                throw new UnauthorizedAccessException("Review parent is not host-owned.");
            RefuseAcl(parent, allowDenyOnly: true);
            ValidatePrivateStorage(directory);
        }
        return Path.Combine(root, "mac-sandbox-reviews");
    }

    /// <summary>Lists a bounded Mac repository tree for explicit sandbox selection.
    /// Directory entries are inspected without following links; only regular
    /// single-link files with safe, supported relative paths are selectable.</summary>
    public static IReadOnlyList<SandboxWorkspace.BrowserEntry> GetBrowserTree(string repositoryPath)
    {
        RequireMac();
        using var root = OpenDirectory(Absolute(repositoryPath));
        int visited = 0;
        return ListDirectory(root, string.Empty, 0, ref visited);
    }

    private static IReadOnlyList<SandboxWorkspace.BrowserEntry> ListDirectory(SafeFileHandle directory,
        string relative, int depth, ref int visited)
    {
        if (depth > 20) return [];
        int descriptor = dup(Fd(directory));
        if (descriptor < 0) throw NativeError();
        IntPtr stream = fdopendir(descriptor);
        if (stream == IntPtr.Zero) { close(descriptor); throw NativeError(); }
        var entries = new List<SandboxWorkspace.BrowserEntry>();
        try
        {
            while (true)
            {
                Marshal.SetLastPInvokeError(0);
                IntPtr entry = readdir(stream);
                if (entry == IntPtr.Zero)
                {
                    if (Marshal.GetLastPInvokeError() != 0) throw NativeError();
                    break;
                }
                int length = (ushort)Marshal.ReadInt16(entry, 18);
                if (length == 0) continue;
                string? name = Marshal.PtrToStringUTF8(IntPtr.Add(entry, 21), length);
                if (string.IsNullOrEmpty(name) || name is "." or "..") continue;
                if (++visited > 10000) throw new InvalidDataException("Repository tree exceeds the 10,000 entry browser limit.");
                string childRelative = relative.Length == 0 ? name : relative + "/" + name;
                if (!IsSupportedTransferPath(childRelative)) continue;
                if (fstatat(Fd(directory), name, out Stat info, AtSymlinkNoFollow) != 0)
                {
                    int error = Marshal.GetLastPInvokeError();
                    if (error is 2 or 20 or 40) continue; // vanished, non-directory, or symbolic link
                    throw NativeError();
                }
                ushort type = (ushort)(info.Mode & TypeMask);
                if (type == DirectoryType)
                {
                    SafeFileHandle child;
                    try { child = OpenAt(directory, name, ReadOnly | DirectoryFlag); }
                    catch (IOException error) when (error.InnerException is Win32Exception { NativeErrorCode: 2 or 20 or 40 or 62 }) { continue; }
                    using (child)
                    {
                        var children = ListDirectory(child, childRelative, depth + 1, ref visited);
                        entries.Add(new(name, childRelative, true, false, children));
                    }
                }
                else if (type == Regular && info.Links == 1)
                {
                    entries.Add(new(name, childRelative, false, false, [], info.Size));
                }
                // Symlinks, hardlinks and special files are intentionally hidden.
            }
        }
        finally { closedir(stream); }
        return entries.OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool IsSupportedTransferPath(string relative)
    {
        if (relative.Length > 1024 || relative.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '_' or '-')))
            return false;
        try { ValidateSelection(relative); return true; }
        catch (ArgumentException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal static IReadOnlyList<Guid> ListReviewRecords(string privateParent)
    {
        RequireMac();
        using var parent = OpenDirectory(Absolute(privateParent));
        ValidatePrivateStorage(parent);
        int descriptor = dup(Fd(parent));
        if (descriptor < 0) throw NativeError();
        IntPtr directory = fdopendir(descriptor);
        if (directory == IntPtr.Zero) { close(descriptor); throw NativeError(); }
        var ids = new List<Guid>();
        try
        {
            int count = 0;
            while (true)
            {
                Marshal.SetLastPInvokeError(0);
                IntPtr entry = readdir(directory);
                if (entry == IntPtr.Zero)
                {
                    if (Marshal.GetLastPInvokeError() != 0) throw NativeError();
                    break;
                }
                if (++count > 1024) throw new InvalidDataException("Review directory exceeds discovery bounds.");
                // Darwin dirent: d_namlen at 18, d_name at 21. Never use a
                // pathname enumeration that can follow a substituted parent.
                int length = (ushort)Marshal.ReadInt16(entry, 18);
                if (length != 44) continue;
                string? name = Marshal.PtrToStringUTF8(IntPtr.Add(entry, 21), length);
                if (name is not null && name.StartsWith("review-", StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal) &&
                    Guid.TryParseExact(name.Substring(7, 32), "N", out Guid id) && id != Guid.Empty &&
                    name == "review-" + id.ToString("N") + ".json") ids.Add(id);
                if (ids.Count > 256) throw new InvalidDataException("Too many completed reviews.");
            }
        }
        finally { closedir(directory); }
        return ids.Order().ToArray();
    }

    internal static void WriteReviewRecord(string privateParent, string name, Stream bytes, long maximumBytes, Action<string>? checkpoint = null)
    {
        RequireMac();
        ValidateRecordName(name);
        using var parent = OpenDirectory(Absolute(privateParent));
        ValidatePrivateStorage(parent);
        string temporary = ".pending-" + Guid.NewGuid().ToString("N");
        using var handle = OpenAt(parent, temporary, 2 | CreateFlag | Exclusive, 0x180);
        try
        {
            checkpoint?.Invoke("created");
            RefuseAcl(handle);
            var info = Info(handle);
            if (info.User != geteuid() || (info.Mode & 0x3f) != 0 || info.Links != 1)
                throw new UnauthorizedAccessException("Review record is not host-private.");
            using var stream = new FileStream(handle, FileAccess.ReadWrite);
            byte[] buffer = new byte[65536];
            long copied = 0;
            int read;
            while ((read = bytes.Read(buffer, 0, buffer.Length)) > 0)
            {
                copied = checked(copied + read);
                if (copied > maximumBytes) throw new InvalidDataException("Review record exceeds its quota.");
                stream.Write(buffer, 0, read);
            }
            checkpoint?.Invoke("written");
            stream.Flush(flushToDisk: true);
            checkpoint?.Invoke("flushed");
            // linkat publishes without overwriting an existing review. Both
            // paths are in the same pinned private directory; original repo
            // paths are never used for publication.
            if (linkat(Fd(parent), temporary, Fd(parent), name, 0) != 0) throw NativeError();
            checkpoint?.Invoke("linked");
            if (unlinkat(Fd(parent), temporary, 0) != 0) throw NativeError();
            checkpoint?.Invoke("unlinked");
            if (fsync(Fd(parent)) != 0) throw NativeError();
            checkpoint?.Invoke("synced");
        }
        finally { unlinkat(Fd(parent), temporary, 0); }
    }

    internal static byte[] ReadReviewRecord(string privateParent, string name, int maximumBytes)
    {
        RequireMac();
        ValidateRecordName(name);
        using var parent = OpenDirectory(Absolute(privateParent));
        ValidatePrivateStorage(parent);
        return ReadReviewRecord(parent, name, maximumBytes);
    }

    internal static T ReadReviewRecord<T>(string privateParent, string name, long maximumBytes, Func<Stream, T> read)
    {
        RequireMac();
        ValidateRecordName(name);
        using var parent = OpenDirectory(Absolute(privateParent));
        ValidatePrivateStorage(parent);
        using var handle = OpenAt(parent, name, ReadOnly | NonBlock);
        var before = Info(handle);
        ValidateFile(before);
        RefuseAcl(handle);
        if (before.User != geteuid() || (before.Mode & 0x3f) != 0 || before.Size > maximumBytes)
            throw new UnauthorizedAccessException("Review record storage or size is invalid.");
        using var stream = new FileStream(handle, FileAccess.Read);
        T result = read(stream);
        if (!Unchanged(before, Info(handle)))
        {
            if (result is IDisposable disposable) disposable.Dispose();
            else if (result is IEnumerable<SandboxWorkspace.FileChange> changes)
                foreach (var change in changes) change.Dispose();
            throw new IOException("Review record changed during read.");
        }
        return result;
    }

    internal static void DeleteReviewRecord(string privateParent, string name, long expectedSize, string expectedSha256)
    {
        RequireMac();
        ValidateRecordName(name);
        using var parent = OpenDirectory(Absolute(privateParent));
        ValidatePrivateStorage(parent);
        using (var handle = OpenAt(parent, name, ReadOnly | NonBlock))
        {
            var before = Info(handle);
            ValidateFile(before);
            RefuseAcl(handle);
            if (before.User != geteuid() || (before.Mode & 0x3f) != 0 || before.Size != expectedSize)
                throw new IOException("Review changed before discard.");
            using var stream = new FileStream(handle, FileAccess.Read);
            string hash = Convert.ToHexString(SHA256.HashData(stream));
            if (!hash.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase) || !Unchanged(before, Info(handle)))
                throw new IOException("Review changed before discard.");
        }
        if (unlinkat(Fd(parent), name, 0) != 0 || fsync(Fd(parent)) != 0) throw NativeError();
    }

    private static byte[] ReadReviewRecord(SafeFileHandle parent, string name, int maximumBytes)
    {
        using var handle = OpenAt(parent, name, ReadOnly | NonBlock);
        var before = Info(handle);
        ValidateFile(before);
        RefuseAcl(handle);
        if (before.User != geteuid() || (before.Mode & 0x3f) != 0 || before.Size > maximumBytes)
            throw new UnauthorizedAccessException("Review record storage or size is invalid.");
        using var stream = new FileStream(handle, FileAccess.Read);
        byte[] bytes = new byte[checked((int)before.Size)];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1 || !Unchanged(before, Info(handle))) throw new IOException("Review record changed during read.");
        return bytes;
    }

    internal static void DeleteReviewRecord(string privateParent, string name, byte[] expected)
    {
        RequireMac();
        ValidateRecordName(name);
        using var parent = OpenDirectory(Absolute(privateParent));
        ValidatePrivateStorage(parent);
        byte[] current = ReadReviewRecord(parent, name, expected.Length);
        if (!current.AsSpan().SequenceEqual(expected)) throw new IOException("Review changed before discard.");
        // Only this host-generated name in the pinned store is unlinked. No
        // recursive cleanup or guest/repository pathname is accepted.
        if (unlinkat(Fd(parent), name, 0) != 0 || fsync(Fd(parent)) != 0) throw NativeError();
    }

    // Host permission metadata only. Never accepts a guest-selected pathname.
    internal static byte[]? ReadPermissionRecord(string path)
    {
        RequireMac();
        using var parent = OpenDirectory(Absolute(Path.GetDirectoryName(path)!));
        ValidatePermissionParent(parent);
        string name = PermissionName(path);
        try { return ReadReviewRecord(parent, name, 4 * 1024 * 1024); }
        catch (IOException error) when (error.InnerException is Win32Exception { NativeErrorCode: 2 }) { return null; }
    }

    internal static void WritePermissionRecord(string path, byte[] bytes, Action<string>? checkpoint = null)
    {
        RequireMac();
        if (bytes.Length is 0 or > 4 * 1024 * 1024) throw new InvalidDataException("Permission metadata exceeds bounds.");
        using var parent = OpenDirectory(Absolute(Path.GetDirectoryName(path)!));
        ValidatePermissionParent(parent);
        string name = PermissionName(path);
        // Existing links/nonprivate/nonregular entries are not silently replaced.
        try { ReadReviewRecord(parent, name, 4 * 1024 * 1024); }
        catch (IOException error) when (error.InnerException is Win32Exception { NativeErrorCode: 2 }) { }
        string temporary = ".permission-pending-" + Guid.NewGuid().ToString("N");
        using var handle = OpenAt(parent, temporary, 2 | CreateFlag | Exclusive, 0x180);
        try
        {
            RefuseAcl(handle);
            checkpoint?.Invoke("created");
            using var stream = new FileStream(handle, FileAccess.ReadWrite);
            stream.Write(bytes);
            checkpoint?.Invoke("written");
            stream.Flush(flushToDisk: true);
            // Darwin fullfsync requests flush through the storage device cache.
            // Fail closed rather than claiming durability on unsupported media.
            if (fcntl(Fd(handle), 51, 0) != 0) throw NativeError(); // F_FULLFSYNC
            checkpoint?.Invoke("flushed");
            if (renameat(Fd(parent), temporary, Fd(parent), name) != 0) throw NativeError();
            checkpoint?.Invoke("published");
            if (fsync(Fd(parent)) != 0) throw NativeError();
            checkpoint?.Invoke("synced");
        }
        finally { unlinkat(Fd(parent), temporary, 0); }
    }

    private static string PermissionName(string path)
    {
        string name = Path.GetFileName(path);
        if (name is not ("sandbox-permissions.json" or "diagnostic-permissions.json" or "permissions.json"))
            throw new ArgumentException("Fixed host permission metadata filename required.");
        return name;
    }
    private static void ValidatePermissionParent(SafeFileHandle parent)
    {
        var info = Info(parent);
        if (info.User != geteuid() || (info.Mode & 0x12) != 0)
            throw new UnauthorizedAccessException("Permission directory must be host-owned and not writable by others.");
        RefuseAcl(parent, allowDenyOnly: true);
    }

    private static void ValidatePrivateStorage(SafeFileHandle parent)
    {
        var info = Info(parent);
        if (info.User != geteuid() || (info.Mode & 0x3f) != 0)
            throw new UnauthorizedAccessException("Durable review directory must be host-private.");
        RefuseAcl(parent);
    }
    private static void ValidateRecordName(string name)
    {
        if (name.Length != 44 || !name.StartsWith("review-", StringComparison.Ordinal) || !name.EndsWith(".json", StringComparison.Ordinal) ||
            !Guid.TryParseExact(name.Substring(7, 32), "N", out _)) throw new ArgumentException("Invalid host review identifier.");
    }

    /// <summary>Decodes stopped-guest output in host manifest order. The guest
    /// supplies no paths. Missing files are review-only deletions, never applied.</summary>
    public static async Task<IReadOnlyList<SandboxWorkspace.FileChange>> ReadReviewAsync(
        SandboxWorkspace.PreparedWorkspace workspace, Stream input, CancellationToken token = default, string? reviewStagingParent = null)
    {
        RequireMac();
        workspace.Limits.Validate();
        if (workspace.Files.Count == 0 || workspace.Files.Count > 10000 ||
            workspace.Files.Select(f => ValidateSelection(f.RelativePath)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != workspace.Files.Count)
            throw new InvalidDataException("Invalid Mac review manifest.");
        var changes = new List<SandboxWorkspace.FileChange>();
        byte[] header = new byte[4];
        if (!input.CanSeek || input.Position != 0 || input.Length < 20)
            throw new InvalidDataException("Review protocol header is missing or truncated.");
        uint fileLimit = checked((uint)workspace.Limits.FileBytes);
        uint totalLimit = checked((uint)workspace.Limits.TotalBytes);
        byte[] prefix = new byte[20];
        await input.ReadExactlyAsync(prefix, token);
        uint count = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(prefix.AsSpan(8));
        uint receivedFileLimit = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(prefix.AsSpan(12));
        uint receivedTotalLimit = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(prefix.AsSpan(16));
        if (!prefix.AsSpan(0, 8).SequenceEqual("CBRV0002"u8) || count != workspace.Files.Count || receivedFileLimit != fileLimit || receivedTotalLimit != totalLimit)
            throw new InvalidDataException("Review frame does not match the configured workspace manifest.");
        long total = 0;
        foreach (var original in workspace.Files)
        {
            await input.ReadExactlyAsync(header, token);
            uint length;
            length = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header);
            if (length == uint.MaxValue)
            {
                changes.Add(new(original.RelativePath, original.Sha256, null, workspace.Limits));
                continue;
            }
            if (length > fileLimit || checked(total += length) > totalLimit)
                throw new InvalidDataException("Guest review exceeds the configured Mac copy limits.");
            string stagingParent = reviewStagingParent ?? Path.GetDirectoryName(workspace.Directory)!;
            Stream staged = CreateReviewStagingStream(stagingParent);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[65536];
            long remaining = length;
            while (remaining > 0)
            {
                int chunkLength = (int)Math.Min(remaining, buffer.Length);
                await input.ReadExactlyAsync(buffer.AsMemory(0, chunkLength), token);
                await staged.WriteAsync(buffer.AsMemory(0, chunkLength), token);
                hash.AppendData(buffer, 0, chunkLength);
                remaining -= chunkLength;
            }
            string updatedHash = Convert.ToHexString(hash.GetHashAndReset());
            if (!updatedHash.Equals(original.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                if (staged is FileStream file) file.Flush(flushToDisk: true);
                else await staged.FlushAsync(token);
                changes.Add(new(original.RelativePath, original.Sha256, staged, 0, length, updatedHash, workspace.Limits));
            }
            else staged.Dispose();
        }
        byte[] trailing = new byte[1];
        if (await input.ReadAsync(trailing, token) != 0) throw new InvalidDataException("Unexpected guest review entries or trailing bytes.");
        return changes.AsReadOnly();
    }

    /// <summary>Host-only explicit approval operation. Opens and validates the
    /// original through the same no-follow descriptor used to write it. Advisory
    /// flock cannot defend against malicious same-user host writers.</summary>
    public static string ApplyModification(string repositoryPath, SandboxWorkspace.FileChange change, string backupParent)
    {
        RequireMac();
        if (change.Deleted) throw new NotSupportedException("Deletion requires a separate explicitly reviewed operation.");
        string root = Absolute(repositoryPath), backupRoot = Absolute(backupParent);
        if (Within(root, backupRoot) || Within(backupRoot, root)) throw new ArgumentException("Backup and repository trees must not overlap.");
        string relative = ValidateSelection(change.RelativePath);
        if (change.ContentLength > change.Limits.FileBytes) throw new InvalidDataException("Approved modification exceeds its limit.");
        using var repository = OpenDirectory(root);
        using var backups = OpenDirectory(backupRoot);
        var backupInfo = Info(backups);
        if (backupInfo.User != geteuid() || (backupInfo.Mode & 0x3f) != 0) throw new UnauthorizedAccessException("Backup storage must be host-private.");
        RefuseAcl(backups);
        RefuseAncestor(repository, backups);
        RefuseAncestor(backups, repository);
        using var parent = Walk(repository, relative.Split('/')[..^1], create: false);
        using var target = OpenAt(parent, Path.GetFileName(relative), 2 | NonBlock); // O_RDWR
        if (flock(Fd(target), 2 | 4) != 0) throw NativeError(); // LOCK_EX | LOCK_NB
        var before = Info(target);
        ValidateFile(before);
        if (before.Size > change.Limits.FileBytes) throw new InvalidDataException("Original file exceeds review limits.");
        using var stream = new FileStream(target, FileAccess.ReadWrite);
        using var originalHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        long originalRemaining = before.Size;
        string name = "mac-sandbox-original-" + Guid.NewGuid().ToString("N") + ".bak";
        using (var backup = OpenAt(backups, name, WriteOnly | CreateFlag | Exclusive, 0x180))
        {
            RefuseAcl(backup);
            using var backupStream = new FileStream(backup, FileAccess.Write);
            while (originalRemaining > 0)
            {
                int count = (int)Math.Min(buffer.Length, originalRemaining);
                stream.ReadExactly(buffer.AsSpan(0, count));
                originalHash.AppendData(buffer, 0, count);
                backupStream.Write(buffer, 0, count);
                originalRemaining -= count;
            }
            backupStream.Flush(flushToDisk: true);
        }
        if (stream.ReadByte() != -1 || !Unchanged(before, Info(target)) ||
            !Convert.ToHexString(originalHash.GetHashAndReset()).Equals(change.OriginalSha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Original changed since snapshot creation; modification was not applied.");
        string backupPath = Path.Combine(backupRoot, name);
        // Reopen via pinned parent: refuse a renamed/replaced directory entry
        // rather than silently writing an unlinked or newly substituted file.
        using (var current = OpenAt(parent, Path.GetFileName(relative), ReadOnly | NonBlock))
        {
            var currentInfo = Info(current);
            if (!Unchanged(before, currentInfo) || currentInfo.Links != 1)
                throw new IOException("Original path changed before application. Backup: " + backupPath);
        }
        try
        {
            stream.Position = 0;
            using var updated = change.OpenContentRead();
            updated.CopyTo(stream);
            stream.SetLength(change.ContentLength);
            stream.Flush(flushToDisk: true);
        }
        catch (Exception writeError)
        {
            try
            {
                stream.Position = 0;
                using var restore = OpenAt(backups, name, ReadOnly | NonBlock);
                using var restoreStream = new FileStream(restore, FileAccess.Read);
                restoreStream.CopyTo(stream);
                stream.SetLength(before.Size);
                stream.Flush(flushToDisk: true);
            }
            catch (Exception restoreError)
            {
                throw new IOException("Modification and restoration failed. Original backup: " + backupPath,
                    new AggregateException(writeError, restoreError));
            }
            throw new IOException("Modification failed; original restored. Backup: " + backupPath, writeError);
        }
        return backupPath;
    }

    /// <summary>Streams a previously prepared snapshot, not the original repository.
    /// Rechecks regular files, lengths, hashes and limits. Diagnostic ASCII paths only.</summary>
    public static async Task WriteTransferAsync(SandboxWorkspace.PreparedWorkspace workspace, Stream output,
        CancellationToken token = default)
    {
        RequireMac();
        workspace.Limits.Validate();
        if (workspace.Files.Count == 0 || workspace.Files.Count > 10000)
            throw new InvalidDataException("Invalid Mac snapshot manifest.");
        using var root = OpenDirectory(Absolute(workspace.Directory));
        var rootInfo = Info(root);
        if (rootInfo.User != geteuid() || (rootInfo.Mode & 0x3f) != 0)
            throw new UnauthorizedAccessException("Snapshot is no longer host-private.");
        RefuseAcl(root);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        // Validate the complete manifest before sending any bytes to the guest.
        foreach (var file in workspace.Files)
        {
            string path = ValidateSelection(file.RelativePath);
            if (path.Length > 1024 || path.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '_' or '-')) ||
                !paths.Add(path) || file.Length < 0 || file.Length > workspace.Limits.FileBytes ||
                checked(total += file.Length) > workspace.Limits.TotalBytes)
                throw new InvalidDataException("Snapshot is outside the diagnostic transfer bounds.");
        }
        await output.WriteAsync("CBWS0001"u8.ToArray(), token);
        await NumberAsync(output, (uint)workspace.Files.Count, token);
        await NumberAsync(output, checked((uint)workspace.Limits.FileBytes), token);
        await NumberAsync(output, checked((uint)workspace.Limits.TotalBytes), token);
        byte[] buffer = new byte[65536];
        foreach (var file in workspace.Files)
        {
            token.ThrowIfCancellationRequested();
            using var handle = OpenFile(root, file.RelativePath);
            var before = Info(handle);
            ValidateFile(before);
            RefuseAcl(handle);
            if (before.Size != file.Length) throw new IOException("Snapshot file length changed before transfer.");
            using var input = new FileStream(handle, FileAccess.Read);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] path = System.Text.Encoding.ASCII.GetBytes(file.RelativePath);
            await NumberAsync(output, (uint)path.Length, token);
            await output.WriteAsync(path, token);
            await NumberAsync(output, checked((uint)file.Length), token);
            long remaining = file.Length;
            while (remaining > 0)
            {
                int count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), token);
                if (count == 0) throw new IOException("Snapshot truncated during transfer.");
                hash.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), token);
                remaining -= count;
            }
            if (input.ReadByte() != -1 || !Unchanged(before, Info(handle)) ||
                !Convert.ToHexString(hash.GetHashAndReset()).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Snapshot changed during transfer. No session was started.");
        }
        await output.WriteAsync("CBWSDONE"u8.ToArray(), token);
        await output.FlushAsync(token);
    }

    internal static long MaximumTransferBytes(SandboxWorkspace.PreparedWorkspace workspace)
    {
        // Header (20), end marker (8), and at most 4 + 1024 + 4 framing bytes
        // per selected file. Payload remains limited by TotalBytes.
        return checked(workspace.Limits.TotalBytes + 28L + (long)workspace.Files.Count * 1032);
    }

    private static async Task NumberAsync(Stream stream, uint value, CancellationToken token)
    {
        byte[] bytes = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        await stream.WriteAsync(bytes, token);
    }

    public static SandboxWorkspace.PreparedWorkspace Create(string repositoryPath, string privateParent,
        IEnumerable<string> selectedFiles, SandboxWorkspace.Limits? limits = null)
    {
        RequireMac();
        limits ??= new();
        limits.Validate();
        string root = Absolute(repositoryPath), parent = Absolute(privateParent);
        if (Within(parent, root) || Within(root, parent))
            throw new ArgumentException("Repository and snapshot trees must not overlap.");
        string[] selections = selectedFiles.Select(ValidateSelection).ToArray();
        if (selections.Length == 0 || selections.Length > 10000 ||
            selections.Distinct(StringComparer.OrdinalIgnoreCase).Count() != selections.Length)
            throw new ArgumentException("Select 1–10,000 distinct regular files.");
        using var repository = OpenDirectory(root);
        using var destinationParent = OpenDirectory(parent);
        var parentInfo = Info(destinationParent);
        if (parentInfo.User != geteuid() || (parentInfo.Mode & 0x12) != 0)
            throw new UnauthorizedAccessException("Snapshot parent must be owned by the host user and not writable by others.");
        RefuseAcl(destinationParent);
        // Check descriptor identities as well as lexical paths. Directory aliases
        // or renamed ancestors must not put the snapshot inside the source tree.
        RefuseAncestor(repository, destinationParent);
        RefuseAncestor(destinationParent, repository);
        string name = "mac-workspace-" + Guid.NewGuid().ToString("N");
        if (mkdirat(Fd(destinationParent), name, 0x1c0) != 0) throw NativeError(); // 0700
        using var destination = OpenAt(destinationParent, name, ReadOnly | DirectoryFlag);
        var destinationInfo = Info(destination);
        if (destinationInfo.User != geteuid() || (destinationInfo.Mode & 0x3f) != 0)
            throw new UnauthorizedAccessException("Snapshot directory is not host-private.");
        RefuseAcl(destination);
        var files = new List<SandboxWorkspace.PreparedFile>();
        long total = 0;
        // A failure leaves only a new private partial snapshot, never a runnable
        // workspace. No original source is changed and nothing is auto-deleted.
        foreach (string relative in selections)
        {
            using var source = OpenFile(repository, relative);
            var before = Info(source);
            ValidateFile(before);
            if (before.Size > limits.FileBytes || checked(total + before.Size) > limits.TotalBytes)
                throw new InvalidDataException("Selected files exceed the Mac copy limit. Direct access is not permitted.");
            using var targetParent = EnsureDirectories(destination, relative);
            using var target = OpenAt(targetParent, Path.GetFileName(relative), WriteOnly | CreateFlag | Exclusive, 0x180); // 0600
            RefuseAcl(targetParent);
            RefuseAcl(target);
            using var input = new FileStream(source, FileAccess.Read);
            using var output = new FileStream(target, FileAccess.Write);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[8192];
            long copied = 0;
            int count;
            while ((count = input.Read(buffer)) != 0)
            {
                copied = checked(copied + count);
                if (copied > limits.FileBytes || checked(total + copied) > limits.TotalBytes)
                    throw new InvalidDataException("Selection grew beyond the Mac copy limits. No session was started.");
                hash.AppendData(buffer, 0, count);
                output.Write(buffer, 0, count);
            }
            var after = Info(source);
            ValidateFile(after);
            if (copied != before.Size || !Unchanged(before, after))
                throw new IOException("Selected file changed during snapshot preparation.");
            output.Flush(flushToDisk: true);
            files.Add(new(relative, Convert.ToHexString(hash.GetHashAndReset()), copied));
            total = checked(total + copied);
        }
        string snapshotPath = Path.Combine(parent, name);
        using var resolvedSnapshot = OpenDirectory(snapshotPath);
        var resolvedInfo = Info(resolvedSnapshot);
        if (resolvedInfo.Device != destinationInfo.Device || resolvedInfo.Inode != destinationInfo.Inode)
            throw new IOException("Snapshot location changed during preparation.");
        return new(snapshotPath, files.AsReadOnly(), limits);
    }

    internal static string ValidateSelection(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) ||
            relative.Contains('\\') || relative.Contains(':') || relative.Any(char.IsControl) || relative.Length > 4096)
            throw new ArgumentException("Only canonical relative file paths are allowed.");
        string[] parts = relative.Split('/');
        if (parts.Length > 21) throw new InvalidDataException("Selection nesting exceeds the Mac sandbox limit.");
        foreach (string part in parts)
        {
            if (part.Length == 0 || part is "." or ".." || part.EndsWith(' ') || part.EndsWith('.') ||
                System.Text.Encoding.UTF8.GetByteCount(part) > 255)
                throw new ArgumentException("Non-canonical selection path.");
            string lower = part.ToLowerInvariant();
            if (lower is ".git" or ".hg" or ".svn" or ".ssh" or ".aws" or ".azure" or ".opencode" or ".claude" or ".codex" or
                ".mcp.json" or ".npmrc" or ".pypirc" or ".netrc" or "opencode.json" or "opencode.jsonc" ||
                lower.Contains(".env") || lower.Contains("secret") || lower.Contains("credential") ||
                lower.StartsWith("id_rsa") || lower.StartsWith("id_ed25519") ||
                new[] { ".pem", ".key", ".pfx", ".p12", ".kdbx" }.Contains(Path.GetExtension(lower)))
                throw new UnauthorizedAccessException("Sensitive or agent configuration paths cannot be copied.");
        }
        return relative;
    }

    private static SafeFileHandle OpenFile(SafeFileHandle root, string relative)
    {
        using var directory = Walk(root, relative.Split('/')[..^1], create: false);
        // O_NONBLOCK prevents FIFOs/devices from blocking before fstat rejects them.
        return OpenAt(directory, Path.GetFileName(relative), ReadOnly | NonBlock);
    }

    private static SafeFileHandle EnsureDirectories(SafeFileHandle root, string relative)
        => Walk(root, relative.Split('/')[..^1], create: true);

    private static SafeFileHandle Walk(SafeFileHandle root, IEnumerable<string> parts, bool create)
    {
        var current = OpenAt(root, ".", ReadOnly | DirectoryFlag);
        try
        {
            foreach (string part in parts)
            {
                if (create && mkdirat(Fd(current), part, 0x1c0) != 0 && Marshal.GetLastPInvokeError() != 17)
                    throw NativeError(); // EEXIST; next open must still be a no-follow directory.
                var next = OpenAt(current, part, ReadOnly | DirectoryFlag);
                current.Dispose();
                current = next;
            }
            return current;
        }
        catch { current.Dispose(); throw; }
    }

    private static SafeFileHandle OpenDirectory(string absolute)
    {
        // Catalyst App Sandbox permits traversal to its container but not
        // reading every host ancestor directory. Search-only handles retain
        // descriptor-relative no-follow traversal without enumerating ancestors.
        int fd = open("/", SearchOnly | NoFollow | DirectoryFlag | CloseOnExec, 0);
        if (fd < 0) throw NativeError();
        var current = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            string[] parts = absolute.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (int index = 0; index < parts.Length; index++)
            {
                var next = OpenAt(current, parts[index], DirectoryFlag | (index == parts.Length - 1 ? ReadOnly : SearchOnly));
                current.Dispose();
                current = next;
            }
            return current;
        }
        catch { current.Dispose(); throw; }
    }

    private static SafeFileHandle OpenAt(SafeFileHandle parent, string component, int flags, uint mode = 0)
    {
        int fd = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? openatArm64(Fd(parent), component, flags | NoFollow | CloseOnExec, 0, 0, 0, 0, 0, mode)
            : openat(Fd(parent), component, flags | NoFollow | CloseOnExec, mode);
        if (fd < 0) throw NativeError();
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        // Explicit permissions also avoid relying on the inherited umask.
        if ((flags & (CreateFlag | Exclusive)) == (CreateFlag | Exclusive) && fchmod(fd, mode) != 0)
        {
            var error = NativeError();
            handle.Dispose();
            throw error;
        }
        return handle;
    }

    private static void RefuseAncestor(SafeFileHandle possibleAncestor, SafeFileHandle child)
    {
        var ancestor = Info(possibleAncestor);
        using var first = OpenAt(child, ".", ReadOnly | DirectoryFlag);
        SafeFileHandle current = first;
        try
        {
            for (int depth = 0; depth < 256; depth++)
            {
                var info = Info(current);
                if (info.Device == ancestor.Device && info.Inode == ancestor.Inode)
                    throw new UnauthorizedAccessException("Repository and snapshot directory identities overlap.");
                var next = OpenAt(current, "..", SearchOnly | DirectoryFlag);
                var parent = Info(next);
                if (parent.Device == info.Device && parent.Inode == info.Inode) { next.Dispose(); return; }
                if (!ReferenceEquals(current, first)) current.Dispose();
                current = next;
            }
            throw new InvalidDataException("Directory ancestry exceeds its safety bound.");
        }
        finally { if (!ReferenceEquals(current, first)) current.Dispose(); }
    }

    private static void ValidateFile(Stat info)
    {
        if ((info.Mode & TypeMask) != Regular || info.Links != 1 || info.Size < 0)
            throw new UnauthorizedAccessException("Only unlinked regular files may be copied; directory selections are not supported yet.");
    }

    private static bool Unchanged(Stat a, Stat b) => a.Device == b.Device && a.Inode == b.Inode && a.Size == b.Size &&
        a.ModifiedSeconds == b.ModifiedSeconds && a.ModifiedNanos == b.ModifiedNanos &&
        a.ChangedSeconds == b.ChangedSeconds && a.ChangedNanos == b.ChangedNanos;
    private static Stat Info(SafeFileHandle handle)
    {
        if (fstat(Fd(handle), out Stat info) != 0) throw NativeError();
        return info;
    }
    private static void RefuseAcl(SafeFileHandle handle, bool allowDenyOnly = false)
    {
        IntPtr acl = acl_get_fd_np(Fd(handle), 0x100); // ACL_TYPE_EXTENDED
        if (acl == IntPtr.Zero)
        {
            if (Marshal.GetLastPInvokeError() == 2) return; // ENOENT: no extended ACL
            throw NativeError();
        }
        try
        {
            int result = acl_get_entry(acl, 0, out IntPtr entry); // ACL_FIRST_ENTRY
            // Darwin returns 0 for an entry and -1/EINVAL at the end. Reject
            // every explicit ACL conservatively, including inherited entries.
            if (allowDenyOnly)
            {
                int count = 0;
                while (result == 0)
                {
                    if (++count > 128 || acl_get_tag_type(entry, out int tag) != 0 || tag != 2) // ACL_EXTENDED_DENY
                        throw new UnauthorizedAccessException("Access-granting ACLs are not permitted on Mac storage parents.");
                    result = acl_get_entry(acl, 1, out entry); // ACL_NEXT_ENTRY
                }
            }
            else if (result == 0) throw new UnauthorizedAccessException("Explicit or inherited ACLs are not permitted on Mac snapshot storage.");
            if (result != -1 || Marshal.GetLastPInvokeError() != 22) throw NativeError();
        }
        finally { acl_free(acl); }
    }
    private static int Fd(SafeFileHandle handle) => checked((int)handle.DangerousGetHandle());
    private static Exception NativeError() => new IOException("Mac sandbox file access was refused.", new Win32Exception(Marshal.GetLastPInvokeError()));
    private static string Absolute(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Split('/').Any(part => part is "." or ".."))
            throw new ArgumentException("A canonical absolute directory path is required.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }
    private static bool Within(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);
    private static void RequireMac()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsMacCatalyst()) throw new PlatformNotSupportedException();
        if (RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
            throw new PlatformNotSupportedException("Mac snapshots are validated on Apple Silicon only at this milestone.");
    }

    // Darwin's 64-bit-inode ABI, used on both ARM64 and x64 macOS. Never used on Linux/Windows.
    [StructLayout(LayoutKind.Sequential)]
    private struct Stat
    {
        public int Device;
        public ushort Mode, Links;
        public ulong Inode;
        public uint User, Group;
        public int SpecialDevice;
        public long AccessSeconds, AccessNanos, ModifiedSeconds, ModifiedNanos, ChangedSeconds, ChangedNanos, BirthSeconds, BirthNanos;
        public long Size, Blocks;
        public int BlockSize;
        public uint Flags, Generation;
        public int Spare;
        public long Reserved1, Reserved2;
    }
    [DllImport("/usr/lib/libSystem.B.dylib", SetLastError = true)] private static extern int open(string path, int flags, uint mode);
    [DllImport("/usr/lib/libSystem.B.dylib", SetLastError = true)] private static extern int openat(int directory, string path, int flags, uint mode);
    // Apple ARM64 puts variadic arguments on the stack. Fill the remaining
    // argument registers so mode is in the first stack argument slot.
    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "openat", SetLastError = true)]
    private static extern int openatArm64(int directory, string path, int flags, long x3, long x4, long x5, long x6, long x7, uint mode);
    [DllImport("/usr/lib/libSystem.B.dylib", SetLastError = true)] private static extern int mkdirat(int directory, string path, uint mode);
    [DllImport("/usr/lib/libSystem.B.dylib", SetLastError = true)] private static extern int fchmod(int fd, uint mode);
    [DllImport("/usr/lib/libSystem.B.dylib", SetLastError = true)] private static extern int flock(int fd, int operation);
    [DllImport("/usr/lib/libSystem.B.dylib", SetLastError = true)] private static extern int unlinkat(int directory, string path, int flags);
    [DllImport("/usr/lib/libSystem.B.dylib", SetLastError = true)] private static extern int linkat(int fromDirectory, string from, int toDirectory, string to, int flags);
    [DllImport("/usr/lib/libSystem.B.dylib", SetLastError = true)] private static extern int fsync(int fd);
    [DllImport("/usr/lib/libSystem.B.dylib", SetLastError = true)] private static extern int fcntl(int fd, int command, int argument);
    [DllImport("/usr/lib/libSystem.B.dylib", SetLastError = true)] private static extern int acl_get_tag_type(IntPtr entry, out int tag);
    [DllImport("/usr/lib/libSystem.B.dylib", SetLastError = true)] private static extern int renameat(int fromDirectory, string from, int toDirectory, string to);
    [DllImport("/usr/lib/libSystem.B.dylib", SetLastError = true)] private static extern int dup(int fd);
    [DllImport("/usr/lib/libSystem.B.dylib", SetLastError = true)] private static extern int fstatat(int directory, string path, out Stat info, int flags);
    [DllImport("/usr/lib/libSystem.B.dylib")] private static extern int close(int fd);
    [DllImport("/usr/lib/libSystem.B.dylib", SetLastError = true)] private static extern IntPtr fdopendir(int fd);
    [DllImport("/usr/lib/libSystem.B.dylib", SetLastError = true)] private static extern IntPtr readdir(IntPtr directory);
    [DllImport("/usr/lib/libSystem.B.dylib")] private static extern int closedir(IntPtr directory);
    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "fstat", SetLastError = true)] private static extern int fstat(int fd, out Stat info);
    [DllImport("/usr/lib/libSystem.B.dylib")] private static extern uint geteuid();
    [DllImport("/usr/lib/libSystem.B.dylib", SetLastError = true)] private static extern IntPtr acl_get_fd_np(int fd, int type);
    [DllImport("/usr/lib/libSystem.B.dylib", SetLastError = true)] private static extern int acl_get_entry(IntPtr acl, int entryId, out IntPtr entry);
    [DllImport("/usr/lib/libSystem.B.dylib")] private static extern int acl_free(IntPtr acl);
}
