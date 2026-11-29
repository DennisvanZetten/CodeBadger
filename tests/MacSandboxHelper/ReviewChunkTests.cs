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
        Console.WriteLine("PASS: review chunk sequence, size, completion/hash and partial-stream refusal.");
    }
}
