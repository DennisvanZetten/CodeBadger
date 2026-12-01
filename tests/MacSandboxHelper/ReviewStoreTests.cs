using CodeBadger.Services;
using System.Security.Cryptography;
using System.Diagnostics;

internal static class ReviewStoreTests
{
    [System.Runtime.InteropServices.DllImport("/usr/lib/libSystem.B.dylib", SetLastError = true)]
    private static extern nint write(int descriptor, byte[] bytes, nuint count);
    public static void Run()
    {
        if (!OperatingSystem.IsMacOS()) return;
        string parent = Environment.GetEnvironmentVariable("CODEBADGER_TEST_TEMP")!;
        string root = Path.Combine(parent, "review-store-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Guid repository = Guid.NewGuid();
        string originalHash = Convert.ToHexString(SHA256.HashData("original"u8.ToArray()));
        string source = Path.Combine(root, "source"), copies = Path.Combine(root, "copies");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(copies);
        File.SetUnixFileMode(copies, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(Path.Combine(source, "selected.txt"), "only selected");
        var snapshot = MacSandboxWorkspace.Create(source, copies, ["selected.txt"], new(1, 1));
        using (var transfer = MacSandboxWorkspace.CreateReadOnlyTransferAsync(root, snapshot).GetAwaiter().GetResult())
        {
            if (transfer.CanWrite || transfer.ReadByte() != 'C') throw new Exception("Read-only snapshot capability invalid.");
            if (write(checked((int)transfer.SafeFileHandle.DangerousGetHandle()), [1], 1) != -1 ||
                System.Runtime.InteropServices.Marshal.GetLastPInvokeError() != 9)
                throw new Exception("Kernel allowed writing the read-only snapshot descriptor.");
            if (Directory.GetFiles(root, "mac-transfer-*").Length != 0) throw new Exception("Transfer still has a pathname.");
        }
        var changes = new[] { new SandboxWorkspace.FileChange("src/file.txt", originalHash, "reviewed"u8.ToArray(), new(1, 1)) };
        var store = new MacSandboxReviewStore(root);
        Guid id = store.Save(repository, "/synthetic/repository", changes);
        var loaded = new MacSandboxReviewStore(root).Load(id, repository, "/synthetic/repository");
        if (loaded.Count != 1 || !loaded[0].GetContent().SequenceEqual("reviewed"u8.ToArray())) throw new Exception("Review recovery failed.");
        byte[] savedHeader = new byte[8];
        using (var savedRecord = File.OpenRead(Path.Combine(root, "review-" + id.ToString("N") + ".json"))) savedRecord.ReadExactly(savedHeader);
        if (!savedHeader.AsSpan().SequenceEqual("CBRREV02"u8))
            throw new Exception("New review record did not use the streaming format.");
        Guid legacyId = Guid.NewGuid();
        string legacyJson = System.Text.Json.JsonSerializer.Serialize(new {
            Schema = 1, RepositoryId = repository, RepositoryPath = "/synthetic/repository",
            Limits = new { FileMb = 1, TotalMb = 1 },
            Changes = new[] { new { Path = "legacy.txt", OriginalHash = originalHash,
                UpdatedHash = Convert.ToHexString(SHA256.HashData("legacy"u8)), Content = Convert.ToBase64String("legacy"u8) } }
        });
        using (var legacyRecord = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(legacyJson)))
            MacSandboxWorkspace.WriteReviewRecord(root, "review-" + legacyId.ToString("N") + ".json", legacyRecord, 1024 * 1024);
        if (!new MacSandboxReviewStore(root).Load(legacyId, repository, "/synthetic/repository")[0].GetContent().SequenceEqual("legacy"u8.ToArray()))
            throw new Exception("Legacy JSON review recovery failed.");
        if (store.Discover(repository, "/synthetic/repository").Reviews.All(summary => summary.Id != legacyId))
            throw new Exception("Legacy JSON review discovery failed.");
        store.Discard(legacyId, repository, "/synthetic/repository");
        Refuse(() => store.Load(id, Guid.NewGuid(), "/synthetic/repository"));
        Refuse(() => store.Load(id, repository, "/another/repository"));
        if (!store.Discover(repository, "/synthetic/repository").Reviews.Any(summary => summary.Id == id) ||
            store.Discover(repository, "/another/repository").Reviews.Count != 0) throw new Exception("Discovery binding failed.");
        Refuse(() => store.Discard(id, Guid.NewGuid(), "/synthetic/repository"));
        Guid discard = store.Save(repository, "/synthetic/repository", changes);
        store.Discard(discard, repository, "/synthetic/repository");
        Refuse(() => store.Load(discard, repository, "/synthetic/repository"));

        // Large content must be streamed through staging and durable storage;
        // do not call GetContent() on this fixture.
        const int largeLength = 16 * 1024 * 1024 + 1;
        string largePath = Path.Combine(source, "large.txt");
        using (var output = new FileStream(largePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            byte[] block = new byte[65536];
            Array.Fill(block, (byte)'z');
            for (int remaining = largeLength; remaining > 0; remaining -= Math.Min(remaining, block.Length))
                output.Write(block, 0, Math.Min(remaining, block.Length));
        }
        string stagedLarge = Path.Combine(copies, "large-snapshot");
        Directory.CreateDirectory(stagedLarge);
        File.SetUnixFileMode(stagedLarge, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.Copy(largePath, Path.Combine(stagedLarge, "large.txt"));
        var largeWorkspace = new SandboxWorkspace.PreparedWorkspace(stagedLarge,
            [new("large.txt", Convert.ToHexString(SHA256.HashData(new byte[0])), largeLength)], new(32, 32));
        var largeReviewBytes = new MemoryStream();
        void WriteUInt(uint value)
        {
            Span<byte> data = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(data, value);
            largeReviewBytes.Write(data);
        }
        largeReviewBytes.Write("CBRV0002"u8);
        WriteUInt(1); WriteUInt(32 * 1024 * 1024); WriteUInt(32 * 1024 * 1024); WriteUInt(largeLength);
        using (var input = File.OpenRead(largePath)) input.CopyTo(largeReviewBytes);
        largeReviewBytes.Position = 0;
        string originalLargeHash = Convert.ToHexString(SHA256.HashData(new byte[0]));
        // Rebind limits and source metadata for this isolated durable-store test.
        var actualLargeWorkspace = largeWorkspace with { Limits = new(32, 32), Files = [new("large.txt", originalLargeHash, largeLength)] };
        using var staging = MacSandboxWorkspace.CreateReviewStagingStream(root);
        staging.Write(largeReviewBytes.ToArray());
        staging.Position = 0;
        var largeChanges = MacSandboxWorkspace.ReadReviewAsync(actualLargeWorkspace, staging, reviewStagingParent: root).GetAwaiter().GetResult();
        Guid largeId = store.Save(repository, "/synthetic/repository", largeChanges);
        var largeSummary = store.Discover(repository, "/synthetic/repository").Reviews.Single(summary => summary.Id == largeId);
        if (largeSummary.ContentBytes != largeLength) throw new Exception("Large streamed review discovery length mismatch.");
        var largeLoaded = store.Load(largeId, repository, "/synthetic/repository");
        using (var content = largeLoaded.Single().OpenContentRead())
        {
            if (content.Length != largeLength || content.ReadByte() != 'z') throw new Exception("Large streamed review reload failed.");
            content.Position = largeLength - 1;
            if (content.ReadByte() != 'z') throw new Exception("Large streamed review tail mismatch.");
        }
        store.Discard(largeId, repository, "/synthetic/repository");
        foreach (var change in largeChanges.Concat(largeLoaded)) change.Dispose();
        string file = Path.Combine(root, "review-" + id.ToString("N") + ".json");
        if ((File.GetUnixFileMode(file) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            throw new Exception("Review record not private.");
        string contents = File.ReadAllText(file);
        File.WriteAllText(file, contents.Replace("\"Schema\":1", "\"Schema\":1,\"Schema\":1"));
        Refuse(() => store.Load(id, repository, "/synthetic/repository"));
        File.WriteAllText(file, contents.Replace("\"Schema\":1", "\"Schema\":1,\"Unexpected\":true"));
        Refuse(() => store.Load(id, repository, "/synthetic/repository"));
        File.WriteAllText(file, contents.Replace("cmV2aWV3ZWQ=", "bW9kaWZpZWQ="));
        Refuse(() => store.Load(id, repository, "/synthetic/repository"));
        var corruptDiscovery = store.Discover(repository, "/synthetic/repository");
        if (corruptDiscovery.UnavailableCount != 1 || corruptDiscovery.Reviews.Any(summary => summary.Id == id))
            throw new Exception("Corrupt record discovered.");
        File.WriteAllText(file, contents[..(contents.Length / 2)]);
        Refuse(() => store.Load(id, repository, "/synthetic/repository"));
        Guid partial = Guid.NewGuid();
        File.WriteAllText(Path.Combine(root, ".pending-" + partial.ToString("N")), contents);
        Refuse(() => store.Load(partial, repository, "/synthetic/repository"));
        File.Delete(file); // Only the fixture created by this test.
        File.CreateSymbolicLink(file, Path.Combine(root, ".pending-" + partial.ToString("N")));
        Refuse(() => store.Load(id, repository, "/synthetic/repository"));
        var linkedDiscovery = store.Discover(repository, "/synthetic/repository");
        if (linkedDiscovery.Reviews.Any(summary => summary.Id == id) || linkedDiscovery.UnavailableCount != 1)
            throw new Exception("Linked record discovered.");
        if (MacSandboxWorkspace.FindExistingReviewDirectory(root) is not null || Directory.Exists(Path.Combine(root, "mac-sandbox-reviews")))
            throw new Exception("Startup discovery created a review store.");
        string prepared = MacSandboxWorkspace.PrepareReviewDirectory(root);
        if (MacSandboxWorkspace.FindExistingReviewDirectory(root) != prepared) throw new Exception("Existing review store not discovered.");
        if (prepared != MacSandboxWorkspace.PrepareReviewDirectory(root) ||
            new MacSandboxReviewStore(prepared).Discover(repository, "/synthetic/repository").Reviews.Count != 0)
            throw new Exception("Private store creation/reopening failed.");
        string unsafeParent = Path.Combine(root, "unsafe");
        Directory.CreateDirectory(unsafeParent);
        File.CreateSymbolicLink(Path.Combine(unsafeParent, "mac-sandbox-reviews"), prepared);
        Refuse(() => MacSandboxWorkspace.PrepareReviewDirectory(unsafeParent));
        Refuse(() => MacSandboxWorkspace.FindExistingReviewDirectory(unsafeParent));
        string denyParent = Path.Combine(root, "deny-parent");
        Directory.CreateDirectory(denyParent);
        using (var chmod = Process.Start(new ProcessStartInfo("/bin/chmod") {
            UseShellExecute = false, ArgumentList = { "+a", "everyone deny delete", denyParent }
        })!)
        {
            chmod.WaitForExit();
            if (chmod.ExitCode != 0) throw new Exception("Deny ACL fixture failed.");
        }
        string denyStore = MacSandboxWorkspace.PrepareReviewDirectory(denyParent);
        if (MacSandboxWorkspace.FindExistingReviewDirectory(denyParent) != denyStore) throw new Exception("Safe deny-only parent refused.");
        using (var chmod = Process.Start(new ProcessStartInfo("/bin/chmod") {
            UseShellExecute = false, ArgumentList = { "+a", "everyone allow read", denyParent }
        })!) { chmod.WaitForExit(); if (chmod.ExitCode != 0) throw new Exception("Allow ACL fixture failed."); }
        bool allowRefused = false;
        try { MacSandboxWorkspace.PrepareReviewDirectory(denyParent); }
        catch (UnauthorizedAccessException) { allowRefused = true; }
        if (!allowRefused) throw new Exception("Access-granting parent ACL accepted.");
        string bounded = Path.Combine(root, "bounded");
        Directory.CreateDirectory(bounded);
        File.SetUnixFileMode(bounded, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        for (int index = 0; index < 257; index++)
            File.WriteAllText(Path.Combine(bounded, "review-" + Guid.NewGuid().ToString("N") + ".json"), "{}");
        Refuse(() => new MacSandboxReviewStore(bounded).Discover(repository, "/synthetic/repository"));
        RestartAndCrashTests(parent, repository);
        Console.WriteLine("PASS: private completed review reload, repository binding, content hashes, truncation/pending/link refusal.");
    }

    internal static void Child(string[] args)
    {
        var store = new MacSandboxReviewStore(args[1]);
        Guid repository = Guid.Parse(args[2]);
        if (args[3] == "load")
        {
            var discovery = store.Discover(repository, "/synthetic/repository");
            if (discovery.Reviews.Count != int.Parse(args[4])) throw new Exception("Restart discovery mismatch.");
            foreach (var review in discovery.Reviews)
                if (!store.Load(review.Id, repository, "/synthetic/repository")[0].GetContent().SequenceEqual("reviewed"u8.ToArray()))
                    throw new Exception("Restart content mismatch.");
            return;
        }
        store = new(args[1]) { PublicationCheckpoint = stage => { if (stage == args[3]) Environment.Exit(91); } };
        store.Save(repository, "/synthetic/repository", [new("src/file.txt",
            Convert.ToHexString(SHA256.HashData("original"u8.ToArray())), "reviewed"u8.ToArray(), new(1, 1))]);
    }

    private static void RestartAndCrashTests(string parent, Guid repository)
    {
        if (!OperatingSystem.IsMacOS()) return;
        foreach (string stage in new[] { "created", "written", "flushed", "linked", "unlinked", "synced", "complete" })
        {
            string root = Path.Combine(parent, "review-crash-" + stage + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            RunChild(root, repository, stage, stage == "complete" ? 0 : 91);
            int expected = stage is "unlinked" or "synced" or "complete" ? 1 : 0;
            RunChild(root, repository, "load", 0, expected.ToString());
            var discovery = new MacSandboxReviewStore(root).Discover(repository, "/synthetic/repository");
            if (stage == "linked" && discovery.UnavailableCount != 1) throw new Exception("Double-hardlink crash not refused.");
            if (stage is "created" or "written" or "flushed" or "linked" && Directory.GetFiles(root, ".pending-*").Length != 1)
                throw new Exception("Crash fixture did not retain pending publication.");
        }
        Console.WriteLine("PASS: independent process restart and publication crash checkpoints; pending/double-hardlink fail closed.");
    }

    private static void RunChild(string root, Guid repository, string stage, int expectedExit, string? count = null)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet") start.ArgumentList.Add(typeof(ReviewStoreTests).Assembly.Location);
        foreach (string argument in new[] { "--review-store-child", root, repository.ToString(), stage }) start.ArgumentList.Add(argument);
        if (count is not null) start.ArgumentList.Add(count);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(20000)) { process.Kill(); throw new Exception("Review child timeout."); }
        if (process.ExitCode != expectedExit) throw new Exception("Review child failed: " + output.GetAwaiter().GetResult() + error.GetAwaiter().GetResult());
    }
    private static void Refuse(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException) { return; }
        throw new Exception("Invalid durable review accepted.");
    }
}
