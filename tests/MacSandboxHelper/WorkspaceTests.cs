using CodeBadger.Services;
using System.Security.Cryptography;

internal static class WorkspaceTests
{
    private static void Refuse(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) { return; }
        throw new Exception("Unsafe Mac snapshot selection was accepted.");
    }

    public static void Run()
    {
        if (!OperatingSystem.IsMacOS()) return;
        string parent = Environment.GetEnvironmentVariable("CODEBADGER_TEST_TEMP")
            ?? throw new InvalidOperationException("Set CODEBADGER_TEST_TEMP to an approved canonical temporary directory.");
        string test = Path.Combine(parent, "mac-snapshot-test-" + Guid.NewGuid().ToString("N"));
        string repository = Path.Combine(test, "repository"), snapshots = Path.Combine(test, "snapshots");
        Directory.CreateDirectory(repository);
        Directory.CreateDirectory(snapshots);
        File.SetUnixFileMode(snapshots, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Directory.CreateDirectory(Path.Combine(repository, "src"));
        File.WriteAllText(Path.Combine(repository, "src", "one.txt"), "reviewed original");
        File.WriteAllText(Path.Combine(repository, ".env"), "not selected");
        File.WriteAllText(Path.Combine(repository, "unselected.txt"), "not selected");
        var workspace = MacSandboxWorkspace.Create(repository, snapshots, ["src/one.txt"], new(1, 1));
        if (workspace.Files.Count != 1 || workspace.Files[0].Length != 17 ||
            workspace.Files[0].Sha256 != Convert.ToHexString(SHA256.HashData("reviewed original"u8.ToArray())) ||
            Directory.GetFiles(workspace.Directory, "*", SearchOption.AllDirectories).Length != 1 ||
            File.ReadAllText(Path.Combine(workspace.Directory, "src", "one.txt")) != "reviewed original")
            throw new Exception("Snapshot selection/content/hash failed.");
        if ((File.GetUnixFileMode(workspace.Directory) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead)) != 0)
            throw new Exception("Snapshot is not private.");
        using (var transfer = new MemoryStream())
        {
            MacSandboxWorkspace.WriteTransferAsync(workspace, transfer).GetAwaiter().GetResult();
            byte[] bytes = transfer.ToArray();
            if (!bytes.AsSpan(0, 8).SequenceEqual("CBWS0001"u8) || !bytes.AsSpan(bytes.Length - 8).SequenceEqual("CBWSDONE"u8))
                throw new Exception("Snapshot stream framing failed.");
            if (bytes.Length > MacSandboxWorkspace.MaximumTransferBytes(workspace)) throw new Exception("Transfer framing exceeds quota.");
        }
        File.WriteAllText(Path.Combine(workspace.Directory, "src", "one.txt"), "modified snapshot");
        Refuse(() => MacSandboxWorkspace.WriteTransferAsync(workspace, new MemoryStream()).GetAwaiter().GetResult());
        byte[] edited = "approved edit"u8.ToArray();
        byte[] BuildReview(byte[] body)
        {
            using var stream = new MemoryStream();
            byte[] item = new byte[4];
            stream.Write("CBRV0002"u8);
            foreach (uint value in new uint[] { 1, 1 * 1024 * 1024, 1 * 1024 * 1024, (uint)body.Length })
            {
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(item, value);
                stream.Write(item);
            }
            stream.Write(body);
            return stream.ToArray();
        }
        using (var review = new MemoryStream())
        {
            review.Write(BuildReview(edited));
            review.Position = 0;
            var changes = MacSandboxWorkspace.ReadReviewAsync(workspace, review).GetAwaiter().GetResult();
            if (changes.Count != 1 || changes[0].RelativePath != "src/one.txt" || !changes[0].GetContent().SequenceEqual(edited))
                throw new Exception("Guest review manifest binding failed.");
            string backup = MacSandboxWorkspace.ApplyModification(repository, changes[0], snapshots);
            if (File.ReadAllText(backup) != "reviewed original" || File.ReadAllText(Path.Combine(repository, "src", "one.txt")) != "approved edit")
                throw new Exception("Reviewed application or backup failed.");
            Refuse(() => MacSandboxWorkspace.ApplyModification(repository, changes[0], snapshots));
            review.WriteByte(1);
            review.Position = 0;
            Refuse(() => MacSandboxWorkspace.ReadReviewAsync(workspace, review).GetAwaiter().GetResult());
        }
        using (var growth = new MemoryStream(BuildReview(edited)))
        {
            growth.WriteByte(1);
            Refuse(() => MacSandboxWorkspace.ReadReviewAsync(workspace, growth).GetAwaiter().GetResult());
        }
        using (var deletion = new MemoryStream())
        {
            byte[] header = new byte[4];
            deletion.Write("CBRV0002"u8);
            foreach (uint value in new uint[] { 1, 1 * 1024 * 1024, 1 * 1024 * 1024, uint.MaxValue })
            {
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header, value);
                deletion.Write(header);
            }
            deletion.Position = 0;
            var changes = MacSandboxWorkspace.ReadReviewAsync(workspace, deletion).GetAwaiter().GetResult();
            if (!changes.Single().Deleted) throw new Exception("Deletion review failed.");
            try { MacSandboxWorkspace.ApplyModification(repository, changes[0], snapshots); throw new Exception("Deletion applied unexpectedly."); }
            catch (NotSupportedException) { }
        }
        string prefix = "{\"event\":\"isolation-verified\",\"hostFilesDenied\":true,\"networkDenied\":true}\n{\"event\":\"configuration-valid\",\"networkDevices\":0,\"sharedDirectories\":0,\"socketDevices\":1}\n{\"event\":\"vm-started\"}\n";
        byte[] payload = BuildReview(edited);
        string eventLine = "{\"event\":\"workspace-review\",\"bodyBase64\":\"" + Convert.ToBase64String(payload) + "\"}";
        string output = prefix + "{\"event\":\"vm-stopped\"}\n" + eventLine;
        var decoded = MacSandboxHelperService.DecodeWorkspaceReviewAsync(output, workspace).GetAwaiter().GetResult();
        if (decoded.Count != 1) throw new Exception("Stopped VM review decoding failed.");
        foreach (string invalid in new[] { prefix + eventLine + "\n{\"event\":\"vm-stopped\"}",
            output.Replace("vm-stopped", "vm-started"), output + "\n{}", output.Replace("bodyBase64", "guestPath"),
            prefix + "{\"event\":\"vm-stopped\"}\n{\"event\":\"workspace-review\",\"bodyBase64\":\"not base64\"}" })
            Refuse(() => MacSandboxHelperService.DecodeWorkspaceReviewAsync(invalid, workspace).GetAwaiter().GetResult());
        foreach (string path in new[] { "../unselected.txt", "/etc/passwd", "src/../one.txt", ".env", "opencode.json", "src\\one.txt", "src//one.txt", "src" })
            Refuse(() => MacSandboxWorkspace.Create(repository, snapshots, [path]));
        Refuse(() => MacSandboxWorkspace.Create(repository, snapshots, []));
        Refuse(() => MacSandboxWorkspace.Create(repository, snapshots, ["src/one.txt", "src/one.txt"]));
        File.CreateSymbolicLink(Path.Combine(repository, "link.txt"), Path.Combine(repository, "src", "one.txt"));
        Directory.CreateSymbolicLink(Path.Combine(repository, "alias"), Path.Combine(repository, "src"));
        Refuse(() => MacSandboxWorkspace.Create(repository, snapshots, ["link.txt"]));
        Refuse(() => MacSandboxWorkspace.Create(repository, snapshots, ["alias/one.txt"]));
        var browserTree = MacSandboxWorkspace.GetBrowserTree(repository);
        var sourceDirectory = browserTree.Single(entry => entry.RelativePath == "src");
        if (!sourceDirectory.IsDirectory || sourceDirectory.Children.Single().RelativePath != "src/one.txt" ||
            sourceDirectory.Children.Single().Length != "approved edit"u8.Length ||
            browserTree.Any(entry => entry.Name is ".env" or "link.txt" or "alias"))
            throw new Exception("Mac sandbox browser tree did not expose only safe regular files and sizes.");
        using (var link = System.Diagnostics.Process.Start("/bin/ln", new[] { Path.Combine(repository, "src", "one.txt"), Path.Combine(repository, "hardlink.txt") })!)
        {
            link.WaitForExit();
            if (link.ExitCode != 0) throw new Exception("Hardlink fixture creation failed.");
        }
        Refuse(() => MacSandboxWorkspace.Create(repository, snapshots, ["hardlink.txt"]));
        browserTree = MacSandboxWorkspace.GetBrowserTree(repository);
        if (browserTree.Any(entry => entry.Name == "hardlink.txt"))
            throw new Exception("Mac sandbox browser exposed a hard-linked file.");
        Refuse(() => MacSandboxWorkspace.Create(repository, snapshots, ["src/one.txt"]));
        using (var fifo = System.Diagnostics.Process.Start("/usr/bin/mkfifo", new[] { Path.Combine(repository, "fifo") })!)
        {
            fifo.WaitForExit();
            if (fifo.ExitCode != 0) throw new Exception("FIFO fixture creation failed.");
        }
        Refuse(() => MacSandboxWorkspace.Create(repository, snapshots, ["fifo"]));
        browserTree = MacSandboxWorkspace.GetBrowserTree(repository);
        if (browserTree.Any(entry => entry.Name == "fifo"))
            throw new Exception("Mac sandbox browser exposed a special file.");
        File.WriteAllBytes(Path.Combine(repository, "boundary.bin"), new byte[1024 * 1024]);
        var boundary = MacSandboxWorkspace.Create(repository, snapshots, ["boundary.bin"], new(1, 1));
        if (boundary.Files.Single().Length != 1024 * 1024) throw new Exception("Exact copy size boundary failed.");
        File.WriteAllBytes(Path.Combine(repository, "large.bin"), new byte[1024 * 1024 + 1]);
        Refuse(() => MacSandboxWorkspace.Create(repository, snapshots, ["large.bin"], new(1, 2)));
        File.WriteAllBytes(Path.Combine(repository, "a.bin"), new byte[700000]);
        File.WriteAllBytes(Path.Combine(repository, "b.bin"), new byte[700000]);
        Refuse(() => MacSandboxWorkspace.Create(repository, snapshots, ["a.bin", "b.bin"], new(1, 1)));
        Refuse(() => MacSandboxWorkspace.Create(repository, repository, ["a.bin"]));
        File.SetUnixFileMode(snapshots, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherWrite);
        Refuse(() => MacSandboxWorkspace.Create(repository, snapshots, ["a.bin"]));
        File.SetUnixFileMode(snapshots, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using (var acl = System.Diagnostics.Process.Start("/bin/chmod", new[] { "+a", "everyone allow read,write,search", snapshots })!)
        {
            acl.WaitForExit();
            if (acl.ExitCode != 0) throw new Exception("ACL fixture creation failed.");
        }
        Refuse(() => MacSandboxWorkspace.Create(repository, snapshots, ["a.bin"]));
        Console.WriteLine("PASS: Mac no-follow snapshot, selected-only content, hashes, private permissions, traversal/sensitive/link refusal and both size limits. Fixtures: " + test);
    }
}
