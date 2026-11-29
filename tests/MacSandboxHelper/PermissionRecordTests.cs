using CodeBadger.Services;
using System.Diagnostics;

internal static class PermissionRecordTests
{
    internal static void Child(string[] args)
    {
        MacSandboxWorkspace.WritePermissionRecord(args[1], "[{\"revoked\":true}]"u8.ToArray(),
            stage => { if (stage == args[2]) Environment.Exit(91); });
    }
    internal static void Run()
    {
        if (!OperatingSystem.IsMacOS()) return;
        string parent = Environment.GetEnvironmentVariable("CODEBADGER_TEST_TEMP")!;
        foreach (string stage in new[] { "created", "written", "flushed", "published", "synced", "complete" })
        {
            string directory = Path.Combine(parent, "permission-record-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string path = Path.Combine(directory, "permissions.json");
            if (MacSandboxWorkspace.ReadPermissionRecord(path) is not null) throw new Exception("Missing permission record accepted.");
            MacSandboxWorkspace.WritePermissionRecord(path, "[{\"revoked\":false}]"u8.ToArray());
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet") start.ArgumentList.Add(typeof(PermissionRecordTests).Assembly.Location);
            foreach (string value in new[] { "--permission-record-child", path, stage }) start.ArgumentList.Add(value);
            using var child = Process.Start(start)!;
            if (!child.WaitForExit(20000)) { child.Kill(); throw new Exception("Permission record child timed out."); }
            if (child.ExitCode != (stage == "complete" ? 0 : 91)) throw new Exception("Permission record publication failed.");
            string loaded = System.Text.Encoding.UTF8.GetString(MacSandboxWorkspace.ReadPermissionRecord(path)!);
            string expected = stage is "published" or "synced" or "complete" ? "[{\"revoked\":true}]" : "[{\"revoked\":false}]";
            if (loaded != expected) throw new Exception("Permission record crash recovery not old/new atomic.");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
            bool publicRefused = false;
            try { MacSandboxWorkspace.ReadPermissionRecord(path); }
            catch (UnauthorizedAccessException) { publicRefused = true; }
            if (!publicRefused) throw new Exception("Public permission record accepted.");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Delete(path); // Own fixture only.
            File.CreateSymbolicLink(path, Path.Combine(directory, "missing"));
            bool refused = false;
            try { MacSandboxWorkspace.WritePermissionRecord(path, "[]"u8.ToArray()); }
            catch (IOException) { refused = true; }
            if (!refused) throw new Exception("Linked permission record replaced.");
        }
        Console.WriteLine("PASS: permission record fullfsync/atomic rename/directory fsync, separate-process crash stages, old/new-only recovery and link refusal.");
    }
}
