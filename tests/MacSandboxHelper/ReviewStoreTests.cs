using CodeBadger.Services;
using System.Security.Cryptography;

internal static class ReviewStoreTests
{
    public static void Run()
    {
        if (!OperatingSystem.IsMacOS()) return;
        string parent = Environment.GetEnvironmentVariable("CODEBADGER_TEST_TEMP")!;
        string root = Path.Combine(parent, "review-store-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Guid repository = Guid.NewGuid();
        string originalHash = Convert.ToHexString(SHA256.HashData("original"u8.ToArray()));
        var changes = new[] { new SandboxWorkspace.FileChange("src/file.txt", originalHash, "reviewed"u8.ToArray(), new(1, 1)) };
        var store = new MacSandboxReviewStore(root);
        Guid id = store.Save(repository, "/synthetic/repository", changes);
        var loaded = new MacSandboxReviewStore(root).Load(id, repository, "/synthetic/repository");
        if (loaded.Count != 1 || !loaded[0].GetContent().SequenceEqual("reviewed"u8.ToArray())) throw new Exception("Review recovery failed.");
        Refuse(() => store.Load(id, Guid.NewGuid(), "/synthetic/repository"));
        Refuse(() => store.Load(id, repository, "/another/repository"));
        string file = Path.Combine(root, "review-" + id.ToString("N") + ".json");
        if ((File.GetUnixFileMode(file) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            throw new Exception("Review record not private.");
        string contents = File.ReadAllText(file);
        File.WriteAllText(file, contents.Replace("cmV2aWV3ZWQ=", "bW9kaWZpZWQ="));
        Refuse(() => store.Load(id, repository, "/synthetic/repository"));
        File.WriteAllText(file, contents[..(contents.Length / 2)]);
        Refuse(() => store.Load(id, repository, "/synthetic/repository"));
        Guid partial = Guid.NewGuid();
        File.WriteAllText(Path.Combine(root, ".pending-" + partial.ToString("N")), contents);
        Refuse(() => store.Load(partial, repository, "/synthetic/repository"));
        File.Delete(file); // Only the fixture created by this test.
        File.CreateSymbolicLink(file, Path.Combine(root, ".pending-" + partial.ToString("N")));
        Refuse(() => store.Load(id, repository, "/synthetic/repository"));
        Console.WriteLine("PASS: private completed review reload, repository binding, content hashes, truncation/pending/link refusal.");
    }
    private static void Refuse(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException) { return; }
        throw new Exception("Invalid durable review accepted.");
    }
}
