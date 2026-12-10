using System.Reflection;
using Velopack;
using Velopack.Logging;
using Velopack.Sources;

namespace Meitou.Launcher;

/// <summary>
/// Self-update through Velopack, one channel per build family (<see cref="Releases.Channel"/>). Standard builds read the launcher releases
/// of their repository. Fork builds read the channel feed attached to their latest stable release. Only installed launchers update themselves.
/// </summary>
public sealed class LauncherUpdater(Releases releases, bool prereleases)
{
    /// <summary>
    /// The package ID used for the mirror launcher, separate from other launcher packages.
    /// </summary>
    const string ForkPackageId = "MeitouMirrorLauncher";

    /// <summary>
    /// The configured fork's update feed, or null for the standard launcher release listing.
    /// </summary>
    static readonly ForkReleaseSource? ForkFeed = LoadForkFeed();

    /// <summary>
    /// Velopack's update manager over the launcher releases of this repository, on this runtime's channel.
    /// </summary>
    readonly UpdateManager _manager = new((IUpdateSource?)ForkFeed ?? new LauncherReleaseSource(releases, prereleases),
        new UpdateOptions { ExplicitChannel = Releases.Channel });

    /// <summary>
    /// The update found by the last check, downloaded and waiting to be applied; null when none.
    /// </summary>
    UpdateInfo? _pending;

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
        var feed = await source.GetReleaseFeed(NullVelopackLogger.Instance, ForkPackageId, Releases.Channel);
        var latest = feed.Assets.Where(a => a.Type == VelopackAssetType.Full).MaxBy(a => a.Version);

        return latest is not null && latest.Version.CompareTo(current) > 0 ? (latest.Version.ToString(), source.ReleasePage) : default;
    }

    /// <summary>
    /// The newer launcher version in the repository, or null (none, or not installed).
    /// </summary>
    public async Task<string?> CheckAsync()
    {
        if (!_manager.IsInstalled) return null;
        _pending = await _manager.CheckForUpdatesAsync();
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
    /// Reads the fork's stable channel asset and downloads packages from the same GitHub release without using the REST API.
    /// </summary>
    sealed class ForkReleaseSource(string repository) : SimpleWebSource($"{repository}/releases/latest/download/", timeout: 3)
    {
        /// <summary>
        /// The fork's release page for portable launchers.
        /// </summary>
        internal string ReleasePage => $"{repository}/releases/latest";

        /// <summary>
        /// Reads only stable packages for the fork launcher, with filenames resolved beside the channel feed.
        /// </summary>
        public override async Task<VelopackAssetFeed> GetReleaseFeed(IVelopackLogger logger, string? appId, string channel,
            Guid? stagingId = null, VelopackAsset? latestLocalRelease = null)
        {
            var feed = await base.GetReleaseFeed(logger, appId, channel, stagingId, latestLocalRelease).ConfigureAwait(false);
            return feed with { Assets = [.. feed.Assets.Where(IsForkPackage)] };
        }

        /// <summary>
        /// The fork package ID and a plain package filename keep both discovery and download on the fork.
        /// </summary>
        static bool IsForkPackage(VelopackAsset asset) => string.Equals(asset.PackageId, ForkPackageId, StringComparison.OrdinalIgnoreCase)
            && asset.Version is { IsPrerelease: false } && asset.Type is VelopackAssetType.Full or VelopackAssetType.Delta
            && asset.FileName is { } file && file.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase)
            && file.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+');
    }

    /// <summary>
    /// Velopack's GitHub source reads assets from their public download URLs for both hosts. The override supplies only this repository's
    /// <c>launcher-v*</c> releases from <see cref="Releases"/>, bypassing Velopack's own GitHub listing.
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
            return [.. list
                .Where(r => r.Kind == ReleaseKind.Launcher && (includePrereleases || !r.Prerelease))
                .Select(ToGithubRelease)];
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
