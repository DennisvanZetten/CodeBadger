#if DEBUG
using System.Security.Cryptography;
using CodeBadger.Services;

namespace CodeBadger;

// Fixed, key-free fixture shared by three separately launched Catalyst processes.
// Never reads a real repository, approvals, provider settings or a helper bundle.
internal static class MacSandboxRecoveryDiagnostic
{
    internal static void Run(string stage, Guid id)
    {
        string root = Path.Combine(Path.GetFullPath(FileSystem.CacheDirectory), "sandbox-restart-check-" + id.ToString("N"));
        string source = Path.Combine(root, "source");
        if (stage == "prepare")
        {
            if (Directory.Exists(root)) throw new IOException("Restart fixture already exists.");
            Directory.CreateDirectory(root);
            File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.CreateDirectory(source);
            File.WriteAllText(Path.Combine(source, "selected.txt"), "original");
        }
        else if (!Directory.Exists(root)) throw new IOException("Restart fixture missing.");
        var store = new MacSandboxReviewStore(MacSandboxWorkspace.PrepareReviewDirectory(root));
        if (stage == "prepare")
            store.Save(id, source, [new("selected.txt", Convert.ToHexString(SHA256.HashData("original"u8.ToArray())),
                "reviewed"u8.ToArray(), new(1, 1))]);
        var discovery = store.Discover(id, source);
        if (discovery.UnavailableCount != 0 || discovery.Reviews.Count != (stage == "empty" ? 0 : 1) ||
            store.Discover(Guid.NewGuid(), source).Reviews.Count != 0 || File.ReadAllText(Path.Combine(source, "selected.txt")) != "original")
            throw new InvalidDataException("Restart discovery/binding/source mismatch.");
        foreach (var review in discovery.Reviews)
        {
            if (!store.Load(review.Id, id, source)[0].GetContent().SequenceEqual("reviewed"u8.ToArray()))
                throw new InvalidDataException("Restart contents mismatch.");
            if (stage == "discard") store.Discard(review.Id, id, source);
        }
        Console.WriteLine("MAC_SANDBOX_RESTART_CHECK_PASS " + stage);
    }
}
#endif
