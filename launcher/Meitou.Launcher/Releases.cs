using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Meitou.Launcher;

/// <summary>
/// What a GitHub release of this repository is: the game (tags <c>v&lt;version&gt;</c>) or the launcher (<c>launcher-v&lt;version&gt;</c>).
/// </summary>
public enum ReleaseKind
{
    /// <summary>
    /// A game release (tag <c>v&lt;version&gt;</c>).
    /// </summary>
    Game,

    /// <summary>
    /// A launcher release (tag <c>launcher-v&lt;version&gt;</c>).
    /// </summary>
    Launcher,
}

/// <summary>
/// A file attached to a release: its name, download URL and, when listed, its size in bytes and digest (<c>sha256:&lt;hex&gt;</c>).
/// </summary>
public sealed record ReleaseAsset(string Name, string Url, long Size, string? Digest);

/// <summary>
/// A published release, its version taken from the tag.
/// </summary>
public sealed record Release(ReleaseKind Kind, string Tag, string Version, string Title, bool Prerelease, DateTimeOffset Published,
    string Notes, string PageUrl, IReadOnlyList<ReleaseAsset> Assets)
{
    /// <summary>
    /// The tag of a local release is this and its version.
    /// </summary>
    const string LocalTagPrefix = "local-";

    /// <summary>
    /// The zip for this build's platform and compatibility channel.
    /// </summary>
    public ReleaseAsset? Asset => Assets.FirstOrDefault(a => a.Name == AssetName);

    /// <summary>
    /// A version installed in <c>versions/</c> that GitHub does not list (a build made from source and copied there): no notes, page or download.
    /// </summary>
    public bool IsLocal => Tag.StartsWith(LocalTagPrefix, StringComparison.Ordinal);

    /// <summary>
    /// The local release of installed <paramref name="version"/>, built (its folder last written) at <paramref name="built"/>.
    /// </summary>
    public static Release Local(string version, DateTimeOffset built) =>
        new(ReleaseKind.Game, LocalTagPrefix + version, version, $"v{version}", false, built, "", "", []);

    /// <summary>
    /// The name of <see cref="Asset"/>.
    /// </summary>
    string AssetName => $"{(Kind == ReleaseKind.Game ? "Meitou" : "MeitouLauncher")}-{Version}-{Releases.Channel}.zip";

    /// <summary>
    /// A game release's zip for the runtime <paramref name="channel"/> (<c>win-x64</c> for Proton on Linux), null when it has none.
    /// </summary>
    public ReleaseAsset? GameAsset(string channel) => Assets.FirstOrDefault(a => a.Name == $"Meitou-{Version}-{channel}.zip");
}

/// <summary>
/// The repository's releases (docs/launcher.md): listed through its REST API without a token and cached for offline use.
/// Installed game versions are in <c>versions/&lt;version&gt;</c>.
/// </summary>
public sealed class Releases(HttpClient http)
{
    #region Listing

    /// <summary>
    /// A refresh through a fixed route and the shorter attempt budget for Automatic.
    /// </summary>
    static readonly TimeSpan ManualTimeout = TimeSpan.FromSeconds(20), AutomaticTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// A route's list and whether a failed refresh used the saved copy.
    /// </summary>
    internal sealed record Listing(List<Release> Releases, string? Problem, GitHubProxy.Mirror Mirror, bool FromCache);

    /// <summary>
    /// GitHub's largest page; the page cap only guards against a runaway loop (5000 releases).
    /// </summary>
    const int PageSize = 100, MaxPages = 50;

    /// <summary>
    /// The platform part of the names of the builds this launcher installs, e.g. <c>win-x64</c>, <c>linux-x64</c>, <c>osx-arm64</c>: its own, but an
    /// Intel launcher on Apple silicon takes the ARM builds of the game and, as its next update, of itself.
    /// </summary>
    public static string Rid => MacSupport.AppleSilicon ? "osx-arm64" : RuntimeInformation.RuntimeIdentifier;

    /// <summary>
    /// Whether this launcher installs the .NET 10 legacy macOS packages.
    /// </summary>
    public static bool LegacyMac =>
#if MEITOU_LEGACY_MAC
        true;
#else
        false;
#endif

    /// <summary>
    /// The package and self-update channel, with a legacy suffix for the compatibility build.
    /// </summary>
    public static string Channel => ChannelOf(Rid);

    /// <summary>
    /// The channel this launcher itself was built for: another than <see cref="Channel"/> only for an Intel launcher on Apple silicon.
    /// </summary>
    public static string OwnChannel => ChannelOf(RuntimeInformation.RuntimeIdentifier);

    /// <summary>
    /// The channel of <paramref name="rid"/>'s builds of this launcher's family.
    /// </summary>
    static string ChannelOf(string rid) => LegacyMac ? $"{rid}-legacy" : rid;

    /// <summary>
    /// The launcher's HTTP client: no timeout, the launcher's name and version as its user agent.
    /// </summary>
    public static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan }; // a big download may take minutes; callers cancel instead
        string version = typeof(Releases).Assembly.GetName().Version?.ToString(3) ?? "0";
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("meitou-launcher", version));
        return client;
    }

    /// <summary>
    /// Every published release, newest first. Falls back to the cached list when the repository cannot be reached or rate-limits.
    /// </summary>
    public async Task<(List<Release> Releases, string? Problem)> FetchAsync(CancellationToken ct = default)
    {
        var listing = await FetchSelectedAsync(null, ct);
        return (listing.Releases, listing.Problem);
    }

    /// <summary>
    /// Reads the original release listing and cache for Velopack's launcher packages.
    /// </summary>
    internal async Task<(List<Release> Releases, string? Problem)> FetchForLauncherUpdateAsync()
    {
        var listing = await FetchMirrorAsync(GitHubProxy.Direct, ManualTimeout, default);
        return (listing.Releases, listing.Problem);
    }

    /// <summary>
    /// Reports each route as it starts. Automatic keeps a usable fallback without mixing pages or ETags from different mirrors.
    /// </summary>
    internal async Task<Listing> FetchSelectedAsync(Action<GitHubProxy.Mirror>? checking, CancellationToken ct)
    {
        var routes = GitHubProxy.InfoRoutes();
        var timeout = GitHubProxy.IsAutomatic ? AutomaticTimeout : ManualTimeout;
        Listing? fallback = null;

        foreach (var mirror in routes)
        {
            ct.ThrowIfCancellationRequested();
            checking?.Invoke(mirror);
            var listing = await FetchMirrorAsync(mirror, timeout, ct);
            if (listing.Problem is null) return listing;

            if (fallback is null || (listing.Releases.Count > 0 && (fallback.Releases.Count == 0 || listing.FromCache && !fallback.FromCache)))
                fallback = listing;
        }

        return fallback!;
    }

    /// <summary>
    /// The newest installable game version on the selected channel.
    /// </summary>
    internal static Release? LatestGame(IEnumerable<Release> releases, bool includePrereleases) =>
        releases.FirstOrDefault(r => r.Kind == ReleaseKind.Game && (includePrereleases || !r.Prerelease) && r.Asset is not null);

    /// <summary>
    /// Reads the same pages as a refresh without using or updating the cache. Returns a package to check when startup has no release yet.
    /// </summary>
    internal async Task<ReleaseAsset?> CheckAsync(GitHubProxy.Mirror mirror, bool includePrereleases, CancellationToken ct)
    {
        var pages = new List<string>();
        var result = await FetchPagesAsync(pages, null, mirror, ct);
        if (result.Problem is not null) throw new HttpRequestException(result.Problem);

        var list = ParseFresh(Join(pages), mirror);
        return LatestGame(list, includePrereleases)?.Asset;
    }

    /// <summary>
    /// A mirror that returns an empty or unrecognised listing must not replace a usable cache or stop smart failover.
    /// </summary>
    static List<Release> ParseFresh(string body, GitHubProxy.Mirror mirror)
    {
        var releases = Parse(body, mirror.IsProxy);
        if (mirror.IsProxy && releases.Count == 0) throw new JsonException();

        return releases;
    }

    /// <summary>
    /// Keeps complete lists on disk. With the proxy, a cold cache can still show the pages fetched before a failure.
    /// </summary>
    async Task<Listing> FetchMirrorAsync(GitHubProxy.Mirror mirror, TimeSpan wait, CancellationToken ct)
    {
        var directory = LauncherRepository.CacheDirectory(mirror);
        var cached = ReleaseCache.Read(directory);
        var pages = new List<string>();
        string? problem = null;
        List<Release>? fresh = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(wait);

        try
        {
            var received = await FetchPagesAsync(pages, cached?.ETag, mirror, timeout.Token);
            problem = received.Problem;
            if (problem is null && pages.Count > 0)
            {
                var body = Join(pages);
                fresh = ParseFresh(body, mirror);
                ReleaseCache.Write(new ReleaseCache.Cache(received.ETag, body), directory);
            }
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException ||
            (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            problem = LauncherText.Translate("{2} not reachable ({1})", e.Message, LauncherRepository.SourceName(mirror));
        }

        ct.ThrowIfCancellationRequested();
        if (fresh is not null) return new Listing(fresh, problem, mirror, false);

        bool fromCache = problem is not null && cached is not null;
        if (fromCache) problem += LauncherText.Translate("; showing the last list");
        string? bodyToShow = cached?.Body;
        if (bodyToShow is null && mirror.IsProxy && pages.Count > 0) bodyToShow = Join(pages);

        return new Listing(bodyToShow is null ? [] : Parse(bodyToShow, mirror.IsProxy), problem, mirror, fromCache);
    }

    /// <summary>
    /// Reads complete JSON pages, stopping on a GitHub 304, the last page or an error. Gitee lists oldest first, so refresh all pages.
    /// </summary>
    async Task<(string? ETag, string? Problem)> FetchPagesAsync(List<string> pages, string? cachedTag, GitHubProxy.Mirror mirror,
        CancellationToken ct)
    {
        string? etag = null;
        for (int page = 1; page <= MaxPages; page++)
        {
            using var request = LauncherRepository.ApiRequest($"/releases?per_page={PageSize}&page={page}", mirror);
            if (!LauncherRepository.IsGitee && page == 1 && cachedTag is not null)
                request.Headers.TryAddWithoutValidation("If-None-Match", cachedTag);

            using var response = await http.SendAsync(request, ct);
            if (page == 1 && cachedTag is not null && response.StatusCode == HttpStatusCode.NotModified) break;
            if (!response.IsSuccessStatusCode)
            {
                var status = response.StatusCode;
                string error = LauncherText.Translate("{3} answered {1} {2}", (int)status, response.ReasonPhrase,
                    LauncherRepository.SourceName(mirror));
                return (null, error);
            }

            if (page == 1) etag = response.Headers.ETag?.ToString();
            var text = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException();

            pages.Add(text);
            if (doc.RootElement.GetArrayLength() < PageSize) break;
        }

        return (etag, null);
    }

    /// <summary>
    /// The pages' JSON arrays as one array.
    /// </summary>
    static string Join(List<string> pages)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartArray();
            foreach (var page in pages)
            {
                using var doc = JsonDocument.Parse(page);
                foreach (var release in doc.RootElement.EnumerateArray()) release.WriteTo(json);
            }
            json.WriteEndArray();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>
    /// The listed releases of this repository that are not drafts and are tagged as the game's or the launcher's, newest first.
    /// </summary>
    static List<Release> Parse(string json, bool useProxy)
    {
        var list = new List<Release>();
        using var doc = JsonDocument.Parse(json);
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            if (r.ValueKind != JsonValueKind.Object || (r.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True))
                continue;

            var tag = TextField(r, "tag_name") ?? "";
            ReleaseKind kind;
            string version;
            if (tag.StartsWith("launcher-v", StringComparison.Ordinal))
            {
                kind = ReleaseKind.Launcher;
                version = tag["launcher-v".Length..];
            }
            else if (tag.Length > 1 && tag[0] == 'v' && char.IsAsciiDigit(tag[1]))
            {
                kind = ReleaseKind.Game;
                version = tag[1..];
            }
            else continue;
            if (IsReleaseVersion(version)) list.Add(ReadRelease(r, kind, tag, version, useProxy));
        }
        return [.. list.OrderByDescending(r => r.Published)];
    }

    /// <summary>
    /// Release versions double as installation folder names and must fit in a single safe path segment.
    /// </summary>
    static bool IsReleaseVersion(string version) => version.Length > 0 && char.IsAsciiDigit(version[0])
        && char.IsAsciiLetterOrDigit(version[^1]) && version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+');

    /// <summary>
    /// Reads the common release fields and the date and web URL provided by this repository's platform.
    /// </summary>
    static Release ReadRelease(JsonElement release, ReleaseKind kind, string tag, string version, bool useProxy)
    {
        string dateField = LauncherRepository.IsGitee ? "created_at" : "published_at";
        var date = release.TryGetProperty(dateField, out var published) && published.ValueKind == JsonValueKind.String
            && published.TryGetDateTimeOffset(out var timestamp) ? timestamp : default;
        string page = useProxy || LauncherRepository.IsGitee ? $"{LauncherRepository.Web}/releases/tag/{Uri.EscapeDataString(tag)}"
            : TextField(release, "html_url") ?? "";
        bool prerelease = release.TryGetProperty("prerelease", out var preview) && preview.ValueKind == JsonValueKind.True;
        var assets = release.TryGetProperty("assets", out var files) && files.ValueKind == JsonValueKind.Array
            ? files.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.Object).Select(a => ReadAsset(a, tag, useProxy)).ToList() : [];

        return new Release(kind, tag, version, TextField(release, "name") ?? tag, prerelease, date, TextField(release, "body") ?? "", page, assets);
    }

    /// <summary>
    /// One entry of a release's <c>assets</c> list.
    /// </summary>
    static ReleaseAsset ReadAsset(JsonElement asset, string tag, bool useProxy)
    {
        var name = TextField(asset, "name") ?? "";
        var url = useProxy ? $"{LauncherRepository.Web}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(name)}"
            : TextField(asset, "browser_download_url") ?? "";
        long size = asset.TryGetProperty("size", out var bytes) && bytes.ValueKind == JsonValueKind.Number && bytes.TryGetInt64(out var count)
            ? count : 0;

        return new ReleaseAsset(name, url, size, TextField(asset, "digest"));
    }

    /// <summary>
    /// A JSON string field when the release API supplies it.
    /// </summary>
    static string? TextField(JsonElement entry, string field) =>
        entry.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    #endregion

    #region Versions

    /// <summary>
    /// A nightly's version, <c>0.15.1-nightly.20261020</c> or a same-day second build <c>….20261020.2</c> (nightly.yml): its number, build date and
    /// that day's build (1 for the plain date).
    /// </summary>
    public static (string Number, DateOnly? Nightly, int Build) ParseVersion(string version)
    {
        int at = version.IndexOf("-nightly.", StringComparison.Ordinal);
        if (at < 0) return (version, null, 0);
        var stamp = version[(at + "-nightly.".Length)..].Split('.');
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        int build = stamp.Length > 1 && int.TryParse(stamp[1], System.Globalization.NumberStyles.None, invariant, out int n) ? n : 1;
        return (version[..at], DateOnly.TryParseExact(stamp[0], "yyyyMMdd", out var date) ? date : null, build);
    }

    /// <summary>
    /// "v0.15.0", a nightly "v0.15.1 nightly".
    /// </summary>
    public static string Display(string version) =>
        version.Contains("-nightly.", StringComparison.Ordinal) ? $"v{ParseVersion(version).Number} nightly" : $"v{version}";

    /// <summary>
    /// Orders versions oldest first: by number, a release after its own pre-releases, nightlies by date, then that day's build.
    /// </summary>
    public static int CompareVersions(string a, string b)
    {
        static Version Number(string v) => Version.TryParse(v.Split('-')[0], out var n) ? n : new Version();
        int c = Number(a).CompareTo(Number(b));
        if (c == 0) c = b.Contains('-').CompareTo(a.Contains('-'));
        if (c == 0) c = Nullable.Compare(ParseVersion(a).Nightly, ParseVersion(b).Nightly);
        if (c == 0) c = ParseVersion(a).Build.CompareTo(ParseVersion(b).Build);
        return c != 0 ? c : StringComparer.Ordinal.Compare(a, b);
    }

    #endregion

    #region Installed versions

    /// <summary>
    /// The game's executable paths in a version's folder, newest layout first: on macOS the executable in the <c>MeitouClient.app</c> bundle,
    /// which Game Mode needs (docs/macos-port.md "App bundle"); <c>MeitouClient</c> beside the version's files in older builds and on the other
    /// systems since 0.15, <c>meitou</c> before (<c>.exe</c> on Windows).
    /// </summary>
    internal static readonly string[] GameExecutables =
        OperatingSystem.IsWindows() ? ["MeitouClient.exe", "meitou.exe"]
        : OperatingSystem.IsMacOS() ? ["MeitouClient.app/Contents/MacOS/MeitouClient", "MeitouClient", "meitou"]
        : ["MeitouClient", "meitou"];

    /// <summary>
    /// Newest version first: a release before its own pre-releases (<c>0.15.0</c> before <c>0.15.0-nightly.20261020</c>), nightlies of one version
    /// newest date first, then that day's newest build.
    /// </summary>
    static readonly Comparer<string> NewestFirst = Comparer<string>.Create((a, b) => CompareVersions(b, a));

    /// <summary>
    /// The folder holding one folder per installed version.
    /// </summary>
    static string VersionsDirectory => Path.Combine(LauncherConfig.InstallDirectory, LegacyMac ? "versions-legacy" : "versions");

    /// <summary>
    /// The game's executable in <paramref name="directory"/>, or null.
    /// </summary>
    public static string? FindGame(string directory) =>
        GameExecutables.Select(name => Path.Combine(directory, name)).FirstOrDefault(File.Exists);

    /// <summary>
    /// Installed game versions (folders of <c>versions/</c> holding the game), <see cref="NewestFirst"/>. An Intel game on Apple silicon
    /// (<see cref="IsIntelGame"/>) does not count: its version is offered as the ARM build, which replaces it.
    /// </summary>
    public static List<string> Installed()
    {
        if (!Directory.Exists(VersionsDirectory)) return [];
        return [.. Directory.EnumerateDirectories(VersionsDirectory)
            .Where(d => FindGame(d) is not null && !IsIntelGame(d))
            .Select(Path.GetFileName).OfType<string>()
            .Order(NewestFirst)];
    }

    /// <summary>
    /// The folders of the Intel games on Apple silicon (<see cref="IsIntelGame"/>), <see cref="NewestFirst"/>: installed versions and the Benchmark
    /// page's builds.
    /// </summary>
    public static List<string> IntelGames()
    {
        if (!MacSupport.AppleSilicon) return [];

        return [.. new[] { VersionsDirectory, Benchmarks.BenchmarkFolders.Builds }
            .Where(Directory.Exists)
            .SelectMany(folder => Directory.EnumerateDirectories(folder))
            .Where(IsIntelGame)
            .OrderBy(folder => Path.GetFileName(folder), NewestFirst)];
    }

    /// <summary>
    /// Whether a game runs on this machine, also one this launcher did not start.
    /// </summary>
    public static bool GameRuns() =>
        GameExecutables.Any(path => Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)).Length > 0);

    /// <summary>
    /// The installed versions that are not among <paramref name="listed"/> (GitHub's releases) as local releases, newest version first: the build
    /// made from source, which the Versions and Benchmark pages offer beside the published ones.
    /// </summary>
    public static List<Release> LocalReleases(IEnumerable<Release> listed)
    {
        var known = listed.Where(r => r.Kind == ReleaseKind.Game).Select(r => r.Version).ToHashSet(StringComparer.Ordinal);
        return [.. Installed().Where(version => !known.Contains(version))
            .Select(version => Release.Local(version, Directory.GetLastWriteTimeUtc(VersionDirectory(version))))];
    }

    /// <summary>
    /// The folder <paramref name="version"/> is installed in, whether it is there or not.
    /// </summary>
    public static string VersionDirectory(string version) => Path.Combine(VersionsDirectory, version);

    /// <summary>
    /// Whether <paramref name="folder"/> holds an installed version, standard or legacy.
    /// </summary>
    public static bool HasInstalled(string folder) =>
        new[] { "versions", "versions-legacy" }
            .Select(family => Path.Combine(folder, family))
            .Where(Directory.Exists)
            .Any(family => Directory.EnumerateDirectories(family).Any(d => FindGame(d) is not null));

    /// <summary>
    /// Moves standard and legacy installed versions from <paramref name="from"/> to <paramref name="to"/>, copying across drives.
    /// A version already in the target is left where it was.
    /// </summary>
    public static void MoveInstalled(string from, string to)
    {
        MoveVersionFolder(from, to, "versions");
        MoveVersionFolder(from, to, "versions-legacy");
    }

    /// <summary>
    /// Whether <paramref name="directory"/> holds an Intel game on Apple silicon, from the time the launcher was the Intel build: it starts only ARM
    /// games there.
    /// </summary>
    static bool IsIntelGame(string directory) =>
        MacSupport.AppleSilicon && FindGame(directory) is { } exe && MacSupport.IsIntelProgram(exe);

    /// <summary>
    /// Moves one build family's installed versions when the shared install folder changes.
    /// </summary>
    static void MoveVersionFolder(string from, string to, string folder)
    {
        var source = Path.Combine(from, folder);
        if (!Directory.Exists(source) || Path.GetFullPath(from) == Path.GetFullPath(to)) return;

        var target = Path.Combine(to, folder);
        Directory.CreateDirectory(target);

        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            var dest = Path.Combine(target, Path.GetFileName(dir));
            if (Directory.Exists(dest)) continue;

            try
            {
                Directory.Move(dir, dest);
            }
            catch (IOException) when (Path.GetPathRoot(Path.GetFullPath(dir)) != Path.GetPathRoot(Path.GetFullPath(dest)))
            {
                CopyDirectory(dir, dest);
                Directory.Delete(dir, recursive: true);
            }
        }

        if (!Directory.EnumerateFileSystemEntries(source).Any()) Directory.Delete(source);
    }

    /// <summary>
    /// Copies <paramref name="from"/> and everything below it to <paramref name="to"/>.
    /// </summary>
    static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (var dir in Directory.EnumerateDirectories(from))
            CopyDirectory(dir, Path.Combine(to, Path.GetFileName(dir)));
    }

    #endregion
}
