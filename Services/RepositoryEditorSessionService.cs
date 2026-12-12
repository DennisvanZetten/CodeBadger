using System.Text.Json;

namespace CodeBadger.Services;

public sealed class RepositoryEditorSessionService
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _directory = Path.Combine(FileSystem.AppDataDirectory, "editor-sessions");

    public async Task<RepositoryEditorSession?> LoadAsync(Guid repositoryId)
    {
        await _gate.WaitAsync();
        try
        {
            var path = GetPath(repositoryId);
            if (!File.Exists(path)) return null;
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<RepositoryEditorSession>(stream);
        }
        finally { _gate.Release(); }
    }

    public async Task SaveAsync(Guid repositoryId, RepositoryEditorSession session)
    {
        await _gate.WaitAsync();
        try
        {
            Directory.CreateDirectory(_directory);
            var path = GetPath(repositoryId);
            var temporaryPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await JsonSerializer.SerializeAsync(stream, session);
                File.Move(temporaryPath, path, true);
            }
            finally
            {
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
            }
        }
        finally { _gate.Release(); }
    }

    private string GetPath(Guid repositoryId) => Path.Combine(_directory, repositoryId.ToString("N") + ".json");
}

public sealed class RepositoryEditorSession
{
    public string RepositoryPath { get; set; } = string.Empty;
    public string? ActivePath { get; set; }
    public List<RepositoryEditorSessionTab> Tabs { get; set; } = [];
}

public sealed class RepositoryEditorSessionTab
{
    public string Path { get; set; } = string.Empty;
    public int SelectionStart { get; set; }
    public int SelectionEnd { get; set; }
    public string SelectionDirection { get; set; } = "none";
    public double ScrollTop { get; set; }
    public double ScrollLeft { get; set; }
}
