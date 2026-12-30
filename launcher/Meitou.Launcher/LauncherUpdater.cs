using System.Reflection;
using Velopack;
using Velopack.Logging;
using Velopack.Sources;

namespace Meitou.Launcher;

/// <summary>
/// Self-update through Velopack (docs/launcher.md, "Self-update"): the feed of the newest <c>launcher-v*</c> release, one Velopack channel
/// per build family (<see cref="Releases.Channel"/>; an Intel launcher on Apple silicon thereby becomes the ARM build). Only a launcher installed by
/// its Setup or AppImage can update itself; a build run from anywhere else reports <see cref="IsInstalled"/> false.
/// </summary>
public sealed class LauncherUpdater(Releases releases, bool prereleases)
{
    /// <summary>
    /// Velopack's update manager over the launcher releases of this repository, on the channel of the builds this launcher installs.
    /// </summary>
    readonly UpdateManager _manager = new((IUpdateSource?)ForkFeed ?? new LauncherReleaseSource(releases, prereleases), new UpdateOptions
    {
        ExplicitChannel = Releases.Channel,

        // Changing channels, the newest release is taken even when it is the installed version: no waiting for the one after it.
        AllowVersionDowngrade = Releases.Channel != Releases.OwnChannel,
    });

    /// <summary>
    /// The update found by the last check, downloaded and waiting to be applied; null when none.
    /// </summary>
    UpdateInfo? _pending;

    /// <summary>
    /// Fork builds use the signed channel feed on their latest stable release. Standard builds use their repository's launcher releases.
    /// </summary>
    static readonly ForkReleaseSource? ForkFeed = LoadForkFeed();

    /// <summary>
    /// Whether the launcher was installed by its Setup or AppImage, so it can update itself.
    /// </summary>
    public bool IsInstalled => _manager.IsInstalled;

    /// <summary>
    /// Whether this build discovers launcher updates through the fork's dedicated feed.
    /// </summary>
    internal static bool UsesForkFeed => ForkFeed is not null;

    /// <summary>
    /// The latest stable fork launcher and its release page when newer than this portable build.
    /// </summary>
    internal static async Task<(string? Version, string? Page)> CheckForkPortableAsync(string currentVersion)
    {
        if (ForkFeed is not { } source) return default;

        var current = SemanticVersion.Parse(currentVersion);
        var feed = await source.GetReleaseFeed(NullVelopackLogger.Instance, ForkReleaseSource.PackageId, Releases.Channel);
        var latest = feed.Assets.Where(a => a.Type == VelopackAssetType.Full).MaxBy(a => a.Version);

        return latest is not null && latest.Version.CompareTo(current) > 0 ? (latest.Version.ToString(), source.ReleasePage) : default;
    }

    /// <summary>
    /// Reads the update repository embedded by the fork's build.
    /// </summary>
    static ForkReleaseSource? LoadForkFeed()
    {
        var value = typeof(LauncherUpdater).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "MeitouLauncherUpdateRepository")?.Value;
        if (value is null) return null;

        if (LauncherRepository.Parse(value) is not { Host: "github.com" } repository)
            throw new InvalidOperationException("MeitouLauncherUpdateRepository is not a valid GitHub repository URL.");

        return new ForkReleaseSource(repository.GetLeftPart(UriPartial.Path));
    }

    /// <summary>
    /// The newer launcher version in the repository, or null (none, or not installed).
    /// </summary>
    public async Task<string?> CheckAsync(CancellationToken ct)
    {
        if (!_manager.IsInstalled) return null;
        var pending = await _manager.CheckForUpdatesAsync();
        ct.ThrowIfCancellationRequested();
        _pending = pending;
        return _pending?.TargetFullRelease.Version.ToString();
    }

    /// <summary>
    /// Downloads the update <see cref="CheckAsync"/> found, then restarts into it.
    /// </summary>
    public async Task UpdateAndRestartAsync(Action<int> progress, CancellationToken ct)
    {
        if (_pending is null) return;
        await _manager.DownloadUpdatesAsync(_pending, progress, ct);
        _manager.ApplyUpdatesAndRestart(_pending.TargetFullRelease);
    }

    /// <summary>
    /// Velopack's GitHub source, given only the newest <c>launcher-v*</c> release with a feed for this channel, from <see cref="Releases"/>' cached
    /// list. Velopack downloads the feed of every release it is given, one after another, and takes the highest version; its own listing reads only
    /// the newest 10 releases, which game releases would soon crowd the launcher's out of.
    /// </summary>
    sealed class LauncherReleaseSource(Releases releases, bool prereleases)
        : GithubSource(LauncherRepository.Web, null, prereleases)
    {
        /// <summary>
        /// Launcher packages in the selected repository and channel.
        /// </summary>
        protected override async Task<GithubRelease[]> GetReleases(bool includePrereleases)
        {
            var (list, _) = await releases.FetchForLauncherUpdateAsync();
            string feed = $"releases.{Releases.Channel}.json"; // Velopack's name for a channel's feed
            var newest = list
                .Where(r => r.Kind == ReleaseKind.Launcher && (includePrereleases || !r.Prerelease) && r.Assets.Any(a => a.Name == feed))
                .MaxBy(r => r.Version, Comparer<string>.Create(Releases.CompareVersions));
            return newest is null ? [] : [ToGithubRelease(newest)];
        }

        /// <summary>
        /// <paramref name="r"/> as Velopack's GitHub source lists a release.
        /// </summary>
        static GithubRelease ToGithubRelease(Release r) =>
            new GithubRelease
            {
                Name = r.Title,
                Prerelease = r.Prerelease,
                PublishedAt = r.Published.UtcDateTime,
                Assets = [.. r.Assets.Select(ToGithubAsset)],
            };

        /// <summary>
        /// <paramref name="a"/> as Velopack's GitHub source lists a release's file.
        /// </summary>
        static GithubReleaseAsset ToGithubAsset(ReleaseAsset a) =>
            new GithubReleaseAsset { Name = a.Name, BrowserDownloadUrl = a.Url, Url = a.Url, ContentType = "application/octet-stream" };
    }
}
