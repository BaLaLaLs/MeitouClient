using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Meitou.Launcher;

/// <summary>
/// The public GitHub or Gitee repository serving the launcher's releases and news.
/// </summary>
static class LauncherRepository
{
    /// <summary>
    /// The official feed, used when no repository is configured.
    /// </summary>
    const string Upstream = "https://github.com/VlcekM/MeitouClient";

    /// <summary>
    /// The directory of release and news caches for configured mirrors.
    /// </summary>
    internal const string CacheFolder = "repository-cache";

    /// <summary>
    /// The validated repository page selected at startup.
    /// </summary>
    static readonly Uri RepositoryUri = Load();

    /// <summary>
    /// The mirror's cache key, or null for the official feed and its existing cache layout.
    /// </summary>
    static readonly string? CacheKey = string.Equals(Web, Upstream, StringComparison.OrdinalIgnoreCase)
        ? null : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Web.ToLowerInvariant())));

    /// <summary>
    /// Whether the repository uses the Gitee API and release format.
    /// </summary>
    internal static bool IsGitee => RepositoryUri.Host == "gitee.com";

    /// <summary>
    /// The platform's name in status messages.
    /// </summary>
    internal static string Name => IsGitee ? "Gitee" : "GitHub";

    /// <summary>
    /// The endpoint name shown while fetching or reporting an error.
    /// </summary>
    internal static string SourceName(GitHubProxy.Mirror mirror) => mirror.IsProxy ? mirror.Id : Name;

    /// <summary>
    /// The repository's web URL without a trailing slash.
    /// </summary>
    internal static string Web => RepositoryUri.GetLeftPart(UriPartial.Path);

    /// <summary>
    /// The repository's REST API URL.
    /// </summary>
    static string Api => (IsGitee ? "https://gitee.com/api/v5/repos" : "https://api.github.com/repos")
        + RepositoryUri.AbsolutePath;

    /// <summary>
    /// The URL of a branch's raw files, without a trailing slash.
    /// </summary>
    internal static string Raw(string branch) => IsGitee ? $"{Web}/raw/{branch}"
        : $"https://raw.githubusercontent.com{RepositoryUri.AbsolutePath}/{branch}";

    /// <summary>
    /// The macOS installation guide in the selected repository.
    /// </summary>
    internal static Uri KenshiMacGuide => new($"{Web}/blob/{NewsFeed.Branch}/docs/kenshi-on-macos.md");

    /// <summary>
    /// The selected repository and route's cache root inside the launcher's current data folder.
    /// </summary>
    internal static string CacheDirectory(GitHubProxy.Mirror mirror)
    {
        var data = LauncherConfig.DataDirectory;
        if (mirror.CacheFolder is { } routeFolder) return Path.Combine(data, CacheFolder, routeFolder, CacheKey ?? "upstream");

        return CacheKey is null ? data : Path.Combine(data, CacheFolder, CacheKey);
    }

    /// <summary>
    /// A read request for an endpoint relative to the selected repository's API URL.
    /// </summary>
    internal static HttpRequestMessage ApiRequest(string endpoint, GitHubProxy.Mirror mirror)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, mirror.Route(Api + endpoint));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(IsGitee ? "application/json" : "application/vnd.github+json"));

        return request;
    }

    /// <summary>
    /// A temporary environment override takes precedence over the repository embedded at publish time.
    /// </summary>
    static Uri Load()
    {
        var fromEnvironment = Parse(Environment.GetEnvironmentVariable("MEITOU_LAUNCHER_REPOSITORY"));
        if (fromEnvironment is not null) return fromEnvironment;

        var fromBuild = typeof(LauncherRepository).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "MeitouLauncherRepository")?.Value;

        return Parse(fromBuild) ?? new Uri(Upstream);
    }

    /// <summary>
    /// Parses an HTTPS repository page on one of the two supported public platforms.
    /// </summary>
    internal static Uri? Parse(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort) return null;
        if (uri.Host is not ("github.com" or "gitee.com") || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return null;

        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) path = path[..^4];

        return Regex.IsMatch(path, @"\A/[a-zA-Z0-9_.-]+/[a-zA-Z0-9_.-]+\z") ? new Uri(uri, path) : null;
    }
}
