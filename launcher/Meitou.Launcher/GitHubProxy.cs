using System.Reflection;

namespace Meitou.Launcher;

/// <summary>
/// The available routes for public GitHub requests and the route chosen in the launcher.
/// </summary>
static class GitHubProxy
{
    /// <summary>
    /// The saved choice that lets a game version refresh try more than one mirror.
    /// </summary>
    internal const string Automatic = "automatic";

    /// <summary>
    /// A route and the cache subfolder for responses through that route. Direct requests have no subfolder.
    /// </summary>
    internal sealed record Mirror(string Id, string? CacheFolder)
    {
        /// <summary>
        /// Whether this route sends requests through a proxy.
        /// </summary>
        internal bool IsProxy => CacheFolder is not null;

        /// <summary>
        /// The proxied form of a public GitHub URL. Other hosts and the direct route keep the original URL.
        /// </summary>
        internal string Route(string url)
        {
            if (!IsProxy || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;
            if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0) return url;
            if (uri.Host is not ("api.github.com" or "github.com" or "raw.githubusercontent.com" or
                "release-assets.githubusercontent.com" or "media.githubusercontent.com" or "user-images.githubusercontent.com")) return url;

            return $"https://{Id}/{uri.AbsoluteUri}";
        }
    }

    /// <summary>
    /// Direct GitHub access, also used when launcher self-updates request the repository's metadata.
    /// </summary>
    internal static Mirror Direct { get; } = new("direct", null);

    /// <summary>
    /// The original proxy uses its existing cache folder.
    /// </summary>
    static readonly Mirror Primary = new("gh-proxy.com", "gh-proxy");

    /// <summary>
    /// The supported manual routes, in display order.
    /// </summary>
    internal static IReadOnlyList<Mirror> Options { get; } =
        [Direct, Primary, new("gh-proxy.org", "gh-proxy.org"), new("gh.geekertao.top", "gh.geekertao.top")];

    /// <summary>
    /// The build or environment default for users who have yet to select a route.
    /// </summary>
    static readonly Mirror Default = LoadDefault();

    /// <summary>
    /// The saved choice, which is either a mirror ID or <see cref="Automatic"/>.
    /// </summary>
    internal static string Selection { get; private set; } = Default.Id;

    /// <summary>
    /// The route used by new requests. In-flight requests keep their own route.
    /// </summary>
    internal static Mirror Active { get; private set; } = Default;

    /// <summary>
    /// Whether a game version refresh may switch to another mirror.
    /// </summary>
    internal static bool IsAutomatic => Selection == Automatic;

    /// <summary>
    /// Applies a saved or newly selected route. Gitee uses its own public endpoints.
    /// </summary>
    internal static void Select(string? id)
    {
        if (!LauncherRepository.IsGitee && id == Automatic)
        {
            Selection = Automatic;
            if (!Active.IsProxy) Active = Primary;

            return;
        }

        Active = LauncherRepository.IsGitee ? Direct : Options.FirstOrDefault(mirror => mirror.Id == id) ?? Default;
        Selection = Active.Id;
    }

    /// <summary>
    /// The current mirror first, then each other proxy once. Direct GitHub remains a manual choice.
    /// </summary>
    internal static Mirror[] AutomaticRoutes()
    {
        var current = Active;
        return [current, .. Options.Where(mirror => mirror.IsProxy && mirror != current)];
    }

    /// <summary>
    /// Reuses the successful mirror for new requests while Automatic is selected.
    /// </summary>
    internal static void UseAutomaticMirror(Mirror mirror)
    {
        if (IsAutomatic && mirror.IsProxy) Active = mirror;
    }

    /// <summary>
    /// An environment override takes precedence over the build default when there is no saved route.
    /// </summary>
    static Mirror LoadDefault()
    {
        if (LauncherRepository.IsGitee) return Direct;
        if (bool.TryParse(Environment.GetEnvironmentVariable("MEITOU_LAUNCHER_GITHUB_PROXY"), out bool enabled)) return enabled ? Primary : Direct;

        var fromBuild = typeof(GitHubProxy).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "MeitouLauncherGitHubProxy")?.Value;

        return bool.TryParse(fromBuild, out enabled) && enabled ? Primary : Direct;
    }
}
