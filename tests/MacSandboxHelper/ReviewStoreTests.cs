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
        Refuse(() => store.Load(id, Guid.NewGuid(), "/synthetic/repository"));
        Refuse(() => store.Load(id, repository, "/another/repository"));
        if (store.Discover(repository, "/synthetic/repository").Reviews.Single().Id != id ||
            store.Discover(repository, "/another/repository").Reviews.Count != 0) throw new Exception("Discovery binding failed.");
        Refuse(() => store.Discard(id, Guid.NewGuid(), "/synthetic/repository"));
        Guid discard = store.Save(repository, "/synthetic/repository", changes);
        store.Discard(discard, repository, "/synthetic/repository");
        Refuse(() => store.Load(discard, repository, "/synthetic/repository"));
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
        if (store.Discover(repository, "/synthetic/repository") is not { Reviews.Count: 0, UnavailableCount: 1 })
            throw new Exception("Corrupt record discovered.");
        File.WriteAllText(file, contents[..(contents.Length / 2)]);
        Refuse(() => store.Load(id, repository, "/synthetic/repository"));
        Guid partial = Guid.NewGuid();
        File.WriteAllText(Path.Combine(root, ".pending-" + partial.ToString("N")), contents);
        Refuse(() => store.Load(partial, repository, "/synthetic/repository"));
        File.Delete(file); // Only the fixture created by this test.
        File.CreateSymbolicLink(file, Path.Combine(root, ".pending-" + partial.ToString("N")));
        Refuse(() => store.Load(id, repository, "/synthetic/repository"));
        if (store.Discover(repository, "/synthetic/repository") is not { Reviews.Count: 0, UnavailableCount: 1 })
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
