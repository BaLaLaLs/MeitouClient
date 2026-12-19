using System.Text.Json;
using Meitou.Content;

namespace Meitou.Launcher;

/// <summary>
/// The selected repository's last release list and ETag in <c>releases-cache.json</c>, so the list still shows offline (docs/launcher.md).
/// </summary>
static class ReleaseCache
{
    /// <summary>
    /// The cached answer: page 1's ETag and every page's releases as one JSON array.
    /// </summary>
    internal sealed record Cache(string? ETag, string Body);

    /// <summary>
    /// Where the cache is kept, in the selected repository and route's cache directory.
    /// </summary>
    static string CacheFile(string directory) => Path.Combine(directory, "releases-cache.json");

    /// <summary>
    /// The cached answer, or null when there is none or it cannot be read.
    /// </summary>
    internal static Cache? Read(string directory)
    {
        var path = CacheFile(directory);
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), LauncherJson.Default.Cache) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Keeps <paramref name="cache"/> as the last answer.
    /// </summary>
    internal static void Write(Cache cache, string directory)
    {
        Directory.CreateDirectory(directory);
        AtomicFile.WriteAllText(CacheFile(directory), JsonSerializer.Serialize(cache, LauncherJson.Default.Cache));
    }
}
