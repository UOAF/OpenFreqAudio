namespace OpenFreqAudio.Tests;

/// <summary>A new, empty temporary folder, which is deleted on dispose</summary>
internal sealed class TempDir : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("ofa_terrain_").FullName;

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch { /* temp folder best-effort */ }
    }
}
