using CodeBadger.Services;
using System.Security.Cryptography;
using System.Text.Json;

internal static class ReviewChunkTests
{
    public static void Run()
    {
        byte[] data = new byte[131073];
        JsonElement Chunk(int sequence, byte[] bytes) => JsonSerializer.SerializeToElement(new {
            @event = "review-chunk", sequence, bodyBase64 = Convert.ToBase64String(bytes) });
        JsonElement End(int chunks, int length, string hash) => JsonSerializer.SerializeToElement(new {
            @event = "review-complete", chunks, length, sha256 = hash });
        string hash = Convert.ToHexString(SHA256.HashData(data));
        using (var stream = new MacSandboxReviewChunks())
        {
            stream.Accept(Chunk(0, data[..65536]));
            stream.Accept(Chunk(1, data[65536..131072]));
            stream.Accept(Chunk(2, data[131072..]));
            stream.Accept(End(3, data.Length, hash));
            if (!stream.Complete || !stream.DiagnosticEvent().Contains("workspace-review")) throw new Exception("Review chunks not completed.");
        }
        using (var stream = new MacSandboxReviewChunks(maximumBytes: 131073))
        {
            stream.Accept(Chunk(0, data[..65536]));
            stream.Accept(Chunk(1, data[65536..131072]));
            stream.Accept(Chunk(2, data[131072..]));
            stream.Accept(End(3, data.Length, hash));
            if (!stream.Complete) throw new Exception("Configured review boundary rejected.");
        }
        using (var stream = new MacSandboxReviewChunks(maximumBytes: 131072))
        {
            stream.Accept(Chunk(0, data[..65536]));
            stream.Accept(Chunk(1, data[65536..131072]));
            bool refused = false;
            try { stream.Accept(Chunk(2, data[131072..])); } catch (InvalidDataException) { refused = true; }
            if (!refused) throw new Exception("Review immediately above configured bound accepted.");
        }
        foreach (var invalid in new[] { Chunk(1, [1]), Chunk(0, []), Chunk(0, new byte[65537]), End(0, 0, hash) })
        {
            using var stream = new MacSandboxReviewChunks();
            bool refused = false;
            try { stream.Accept(invalid); } catch (InvalidDataException) { refused = true; }
            if (!refused) throw new Exception("Invalid review chunk accepted.");
        }
        using (var stream = new MacSandboxReviewChunks())
        {
            stream.Accept(Chunk(0, [1]));
            try { stream.Accept(End(1, 1, hash)); throw new Exception("Bad review hash accepted."); }
            catch (InvalidDataException) { }
            try { stream.DiagnosticEvent(); throw new Exception("Partial review accepted."); }
            catch (InvalidDataException) { }
        }
        if (OperatingSystem.IsMacOS())
        {
            string parent = Environment.GetEnvironmentVariable("CODEBADGER_TEST_TEMP")!;
            string storage = Path.Combine(parent, "review-staging-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(storage);
            File.SetUnixFileMode(storage, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using (var file = MacSandboxWorkspace.CreateReviewStagingStream(storage))
            {
                if (Directory.EnumerateFileSystemEntries(storage).Any()) throw new Exception("Named staging file left visible.");
                file.Write(data);
                file.Position = 0;
                byte[] copy = new byte[data.Length];
                file.ReadExactly(copy);
                if (!copy.SequenceEqual(data)) throw new Exception("Anonymous staging changed contents.");
            }
            using (var stream = new MacSandboxReviewChunks(MacSandboxWorkspace.CreateReviewStagingStream(storage)))
            {
                stream.Accept(Chunk(0, [1]));
                try { stream.DiagnosticEvent(); throw new Exception("Partial disk review accepted."); }
                catch (InvalidDataException) { }
            }
            if (Directory.EnumerateFileSystemEntries(storage).Any()) throw new Exception("Staging output survived disposal.");
            File.SetUnixFileMode(storage, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherWrite);
            bool refused = false;
            try { using var file = MacSandboxWorkspace.CreateReviewStagingStream(storage); }
            catch (UnauthorizedAccessException) { refused = true; }
            if (!refused) throw new Exception("Writable-by-others staging accepted.");
        }
        Console.WriteLine("PASS: review chunk sequence, size, completion/hash and partial-stream refusal.");
    }
}
