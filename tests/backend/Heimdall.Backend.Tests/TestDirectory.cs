namespace Heimdall.Backend.Tests;

/// <summary>Cleanup of per-test temp directories.</summary>
internal static class TestDirectory
{
    /// <summary>
    /// Deletes <paramref name="path"/> recursively. A file still held open (e.g. by a background writer that
    /// has not observed its cancellation yet) or a vanished directory leaves it for the OS temp cleanup; a
    /// test must not fail in Dispose over its scratch directory.
    /// </summary>
    public static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // See summary: best-effort cleanup.
        }
    }
}
