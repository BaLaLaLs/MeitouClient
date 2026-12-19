using System.Reflection;

namespace Meitou.Launcher;

/// <summary>
/// Public GitHub routes. Metadata and game packages keep separate choices, including the last working route in smart mode.
/// </summary>
static class GitHubProxy
{
    /// <summary>
    /// A route and its cache folder. Direct requests preserve the repository URL.
    /// </summary>
    internal sealed record Mirror(string Id, string? CacheFolder)
    {
        /// <summary>
        /// Whether this route uses a third-party mirror.
        /// </summary>
        internal bool IsProxy => CacheFolder is not null;

        /// <summary>
        /// The public URL with this mirror's prefix, leaving other hosts unchanged.
        /// </summary>
        internal string Route(string url) =>
            IsProxy && GitHubUri(url) is { } uri ? $"https://{Id}/{uri.AbsoluteUri}" : url;

        /// <summary>
        /// The name used by both the choices and the current route display.
        /// </summary>
        internal string Label => IsProxy ? Id : LauncherText.Translate("Direct to GitHub");
    }

    /// <summary>
    /// A saved mode and the two manual choices. Switching away from custom preserves both choices.
    /// </summary>
    internal sealed record Settings(string Mode, Mirror Info, Mirror Download);

    /// <summary>
    /// Automatic failover on each channel.
    /// </summary>
    internal const string Automatic = "automatic";

    /// <summary>
    /// Two fixed choices, which may include direct GitHub.
    /// </summary>
    internal const string Custom = "custom";

    /// <summary>
    /// Direct GitHub access, also used for the launcher's own updates.
    /// </summary>
    internal static Mirror Direct { get; } = new("direct", null);

    /// <summary>
    /// The original mirror keeps its existing cache folder.
    /// </summary>
    static readonly Mirror Primary = new("gh-proxy.com", "gh-proxy");

    /// <summary>
    /// Initial game download route for smart mode.
    /// </summary>
    static readonly Mirror Packages = new("gh-proxy.org", "gh-proxy.org");

    /// <summary>
    /// Additional shared endpoint for both kinds of requests.
    /// </summary>
    static readonly Mirror Alternate = new("gh.geekertao.top", "gh.geekertao.top");

    /// <summary>
    /// Mirrors supporting repository metadata, news and raw files, in retry order.
    /// </summary>
    internal static IReadOnlyList<Mirror> Options { get; } =
        [Direct, Packages, Primary, Alternate];

    /// <summary>
    /// Game downloads also support services without a working GitHub API.
    /// </summary>
    internal static IReadOnlyList<Mirror> DownloadOptions { get; } =
        [Packages, new("gh.monlor.com", "gh.monlor.com"), Primary, new("xsadwsd.kdns.fr", "xsadwsd.kdns.fr"),
            new("fastgit.cc", "fastgit.cc"), Alternate, Direct];

    /// <summary>
    /// The saved choices, separate from the routes picked by automatic failover.
    /// </summary>
    internal static Settings Current { get; private set; } = new(Direct.Id, Direct, Packages);

    /// <summary>
    /// The current release and news route.
    /// </summary>
    internal static Mirror Active { get; private set; } = Direct;

    /// <summary>
    /// The current game download route.
    /// </summary>
    internal static Mirror Download { get; private set; } = Direct;

    /// <summary>
    /// Whether failures can select a different route.
    /// </summary>
    internal static bool IsAutomatic => Current.Mode == Automatic;

    /// <summary>
    /// Only public HTTPS URLs on GitHub's supported hosts may go to a mirror.
    /// </summary>
    internal static bool CanRoute(string url) => GitHubUri(url) is not null;

    /// <summary>
    /// Validates and normalises the URL before attaching a public mirror prefix.
    /// </summary>
    static Uri? GitHubUri(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0) return null;

        return uri.Host is "api.github.com" or "github.com" or "raw.githubusercontent.com" or "release-assets.githubusercontent.com"
            or "media.githubusercontent.com" or "user-images.githubusercontent.com" ? uri : null;
    }

    /// <summary>
    /// Restores two choices, including legacy settings where one mirror handled both kinds of request.
    /// </summary>
    internal static void Restore(LauncherConfig config)
    {
        string? id = config.GitHubMirror;
        var info = Options.FirstOrDefault(m => m.Id == config.GitHubInfoMirror) ?? Direct;
        var download = DownloadOptions.FirstOrDefault(m => m.Id == config.GitHubDownloadMirror) ?? Packages;
        var legacy = Options.FirstOrDefault(m => m.IsProxy && m.Id == id);

        if (LauncherRepository.IsGitee) Select(new(Direct.Id, Direct, Direct));
        else if (legacy is not null) Select(new(Custom, legacy, legacy));
        else if (id == Custom || id == Automatic || id == Direct.Id) Select(new(id, info, download));
        else Select(DefaultSettings());
    }

    /// <summary>
    /// An explicit environment override still selects the original mirror or direct access.
    /// </summary>
    static Settings DefaultSettings()
    {
        if (bool.TryParse(Environment.GetEnvironmentVariable("MEITOU_LAUNCHER_GITHUB_PROXY"), out bool enabled))
            return enabled ? new(Custom, Primary, Primary) : new(Direct.Id, Direct, Packages);

        var fromBuild = typeof(GitHubProxy).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "MeitouLauncherGitHubProxy")?.Value;

        return new(bool.TryParse(fromBuild, out bool smart) && smart ? Automatic : Direct.Id, Direct, Packages);
    }

    /// <summary>
    /// Resolves a draft without changing live requests. Smart mode starts with direct metadata and the first package mirror.
    /// </summary>
    internal static (Mirror Info, Mirror Download) Routes(Settings draft) => draft.Mode switch
    {
        Automatic when IsAutomatic => (Active, Download),
        Automatic => (Direct, Packages),
        Custom => (draft.Info, draft.Download),
        _ => (Direct, Direct)
    };

    /// <summary>
    /// Changes the routes used for new requests.
    /// </summary>
    internal static void Select(Settings settings)
    {
        (Active, Download) = Routes(settings);
        Current = settings;
    }

    /// <summary>
    /// The preferred route followed by the remaining choices, once each, only in smart mode.
    /// </summary>
    static Mirror[] Candidates(Mirror current, IReadOnlyList<Mirror> choices) =>
        IsAutomatic ? [current, .. choices.Where(m => m != current)] : [current];

    /// <summary>
    /// Snapshot for a release or news refresh.
    /// </summary>
    internal static Mirror[] InfoRoutes() => Candidates(Active, Options);

    /// <summary>
    /// Snapshot for a game installation.
    /// </summary>
    internal static Mirror[] DownloadRoutes() => Candidates(Download, DownloadOptions);

    /// <summary>
    /// Remembers a successful metadata route for this session.
    /// </summary>
    internal static void UseAutomaticMirror(Mirror mirror)
    {
        if (IsAutomatic) Active = mirror;
    }

    /// <summary>
    /// Remembers a verified download without changing the metadata route.
    /// </summary>
    internal static void UseAutomaticDownloadMirror(Mirror mirror)
    {
        if (IsAutomatic) Download = mirror;
    }
}
