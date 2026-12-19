using System.Net;
using System.Text.Json;
using Meitou.Content;

namespace Meitou.Launcher;

/// <summary>
/// A news post: <c>news/&lt;yyyy-mm-dd&gt;-&lt;slug&gt;/index.md</c> with an optional front matter block, its images beside it (docs/launcher.md,
/// "News"). <see cref="Video"/>: the full video's web page, opened from a video cover.
/// </summary>
public sealed record NewsPost(
    string File, string Title, DateOnly? Date, string? Author, string? Image, string Body, string BaseUrl, string? Video = null);

/// <summary>
/// The Home page's posts, from the repository's <c>news/</c> folder, one folder per article: listed through the contents API (one call, cached
/// with its ETag), each folder's <c>index.md</c> fetched from the repository's raw file URL and kept on disk by the folder's tree hash,
/// so only new or changed posts download. Images are fetched and cached by <see cref="NewsMediaCache"/>. Works offline from the cache.
/// </summary>
public sealed class NewsFeed(HttpClient http)
{
    /// <summary>
    /// The branch the posts are read from.
    /// </summary>
    public const string Branch = "master";

    /// <summary>
    /// The repository's news folder.
    /// </summary>
    const string Folder = "news";

    /// <summary>
    /// At most this many posts, the newest.
    /// </summary>
    const int MaxPosts = 20;

    /// <summary>
    /// An article folder's post.
    /// </summary>
    const string PostFile = "index.md";

    /// <summary>
    /// The time allowed for a route's list and uncached posts together, or a single media request.
    /// </summary>
    internal static readonly TimeSpan RouteTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Where the article list, the posts and (<see cref="NewsMediaCache"/>) their pictures are kept, in the launcher's data folder.
    /// </summary>
    internal static string CacheDirectory(GitHubProxy.Mirror mirror) => Path.Combine(LauncherRepository.CacheDirectory(mirror), "news-cache");

    /// <summary>
    /// Debug builds show the checkout's own <c>news/</c> (found above the executable, next to <c>MeitouClient.slnx</c>), so a post can be
    /// previewed before it is pushed; null in Release builds or outside a checkout.
    /// </summary>
    public static string? LocalFolder { get; } =
#if DEBUG
        FindCheckoutNews();
#else
        null;
#endif

    /// <summary>
    /// The checkout's <c>news/</c> above the executable, or null.
    /// </summary>
    static string? FindCheckoutNews()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "MeitouClient.slnx")) && Directory.Exists(Path.Combine(dir.FullName, Folder)))
                return Path.Combine(dir.FullName, Folder);
        }
        return null;
    }

    /// <summary>
    /// The posts, newest first, and a problem line when the remote repository could not be read; the local folder's in Debug builds.
    /// </summary>
    public async Task<(List<NewsPost> Posts, string? Problem)> FetchAsync(CancellationToken ct = default)
    {
        if (LocalFolder is { } local) return (await ReadLocalAsync(local, ct), null);

        (List<NewsPost> Posts, string? Problem)? fallback = null;
        foreach (var mirror in GitHubProxy.InfoRoutes())
        {
            ct.ThrowIfCancellationRequested();
            var result = await FetchMirrorAsync(mirror, ct);
            ct.ThrowIfCancellationRequested();
            if (result.Problem is null && result.Posts.Count > 0) return result;

            if (fallback is null || result.Posts.Count > fallback.Value.Posts.Count) fallback = result;
        }

        return fallback ?? ([], null);
    }

    /// <summary>
    /// Checks the live contents list and newest article without reading or updating any cache, including in Debug builds.
    /// </summary>
    internal async Task CheckAsync(GitHubProxy.Mirror mirror, CancellationToken ct)
    {
        using var response = await RequestListAsync(mirror, null, ct);
        response.EnsureSuccessStatusCode();
        var folders = ArticleFolders(await response.Content.ReadAsStringAsync(ct));
        if (folders.Count == 0) throw new JsonException();

        await DownloadPostAsync(PostUrl(folders[0].Name), mirror, ct);
    }

    /// <summary>
    /// Keeps each attempt's ETag, list, articles and time budget together. A timeout still allows reads from that mirror's disk cache.
    /// </summary>
    async Task<(List<NewsPost> Posts, string? Problem)> FetchMirrorAsync(GitHubProxy.Mirror mirror, CancellationToken ct)
    {
        var directory = CacheDirectory(mirror);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RouteTimeout);
        var (folders, problem) = await FetchListAsync(directory, mirror, timeout.Token, ct);

        return await ParsePostsAsync(folders, problem, directory, mirror, timeout.Token, ct);
    }

    /// <summary>
    /// The repository's article list, conditionally on the saved ETag when available.
    /// </summary>
    async Task<HttpResponseMessage> RequestListAsync(GitHubProxy.Mirror mirror, string? etag, CancellationToken ct)
    {
        using var request = LauncherRepository.ApiRequest($"/contents/{Folder}?ref={Branch}", mirror);
        if (!string.IsNullOrEmpty(etag)) request.Headers.TryAddWithoutValidation("If-None-Match", etag);

        return await http.SendAsync(request, ct);
    }

    /// <summary>
    /// An unreadable or incomplete cache cannot supply a list for a conditional request.
    /// </summary>
    static async Task<List<(string Name, string Sha)>?> ReadCachedListAsync(string path, CancellationToken ct)
    {
        try
        {
            return File.Exists(path) ? ArticleFolders(await File.ReadAllTextAsync(path, ct)) : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Validates a fresh list before replacing the saved one. A failed request can still provide offline articles.
    /// </summary>
    async Task<(List<(string Name, string Sha)> Folders, string? Problem)> FetchListAsync(string directory, GitHubProxy.Mirror mirror,
        CancellationToken network, CancellationToken ct)
    {
        var listFile = Path.Combine(directory, "list.json");
        var etagFile = Path.Combine(directory, "list.etag");
        var cached = await ReadCachedListAsync(listFile, ct);
        try
        {
            var etag = cached is not null && File.Exists(etagFile) ? await File.ReadAllTextAsync(etagFile, ct) : null;
            using var response = await RequestListAsync(mirror, etag, network);
            if (response.StatusCode == HttpStatusCode.NotModified && cached is not null) return (cached, null);
            if (response.StatusCode == HttpStatusCode.NotFound) return ([], null);
            if (!response.IsSuccessStatusCode)
            {
                var problem = LauncherText.Translate("News: {2} answered {1}", (int)response.StatusCode, LauncherRepository.SourceName(mirror));
                return (cached ?? [], problem);
            }

            var fresh = await response.Content.ReadAsStringAsync(network);
            var folders = ArticleFolders(fresh);
            ct.ThrowIfCancellationRequested();
            Directory.CreateDirectory(directory);
            AtomicFile.WriteAllText(listFile, fresh);
            AtomicFile.WriteAllText(etagFile, response.Headers.ETag?.ToString() ?? "");

            return (folders, null);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or JsonException or UnauthorizedAccessException)
        {
            ct.ThrowIfCancellationRequested();
            var problem = LauncherText.Translate("News: {1} not reachable", LauncherRepository.SourceName(mirror))
                + (cached is null ? "" : LauncherText.Translate("; showing what was read before"));

            return (cached ?? [], problem);
        }
    }

    /// <summary>
    /// The original raw folder, also used for relative links from the article.
    /// </summary>
    static string PostUrl(string name) => $"{LauncherRepository.Raw(Branch)}/{Folder}/{Uri.EscapeDataString(name)}/";

    /// <summary>
    /// Rejects HTML error pages returned in place of an article, image or video even on a successful HTTP status.
    /// </summary>
    internal static void EnsureRawResponse(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        if (string.Equals(response.Content.Headers.ContentType?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase))
            throw new HttpRequestException();
    }

    /// <summary>
    /// Reads the raw article, rejecting empty responses.
    /// </summary>
    async Task<string> DownloadPostAsync(string baseUrl, GitHubProxy.Mirror mirror, CancellationToken ct)
    {
        using var response = await http.GetAsync(mirror.Route(baseUrl + PostFile), ct);
        EnsureRawResponse(response);
        string text = await response.Content.ReadAsStringAsync(ct);
        if (string.IsNullOrWhiteSpace(text)) throw new HttpRequestException();

        return text;
    }

    /// <summary>
    /// The posts of the article list, newest first: each article's post is read from the cache, or downloaded once per tree hash.
    /// </summary>
    async Task<(List<NewsPost> Posts, string? Problem)> ParsePostsAsync(List<(string Name, string Sha)> folders, string? problem,
        string directory, GitHubProxy.Mirror mirror, CancellationToken network, CancellationToken ct)
    {
        var posts = new List<NewsPost>();
        foreach (var (name, sha) in folders)
        {
            ct.ThrowIfCancellationRequested();
            var baseUrl = PostUrl(name);
            var cached = Path.Combine(directory, sha + ".md");
            try
            {
                string text;
                if (File.Exists(cached)) text = await File.ReadAllTextAsync(cached, ct);
                else
                {
                    text = await DownloadPostAsync(baseUrl, mirror, network);
                    ct.ThrowIfCancellationRequested();
                    AtomicFile.WriteAllText(cached, text);
                }

                posts.Add(Parse(name, text, baseUrl));
            }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                // A folder without a post yet.
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException)
            {
                ct.ThrowIfCancellationRequested();
                problem ??= $"News: {name} could not be read";
            }
        }

        return (posts, problem);
    }

    /// <summary>
    /// The article folders of the list (named by date, newest first, at most <see cref="MaxPosts"/>): their name and tree hash, which changes
    /// whenever anything in them does.
    /// </summary>
    static List<(string Name, string Sha)> ArticleFolders(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException();

        return doc.RootElement.EnumerateArray()
            .Where(IsArticleFolder)
            .Select(f => (Name: f.GetProperty("name").GetString()!, Sha: f.GetProperty("sha").GetString()!))
            .OrderByDescending(f => f.Name, StringComparer.Ordinal)
            .Take(MaxPosts)
            .ToList();
    }

    /// <summary>
    /// Whether a contents-list entry is a dated article folder with a Git tree hash safe to use as a cache file name.
    /// </summary>
    static bool IsArticleFolder(JsonElement f) =>
        f.ValueKind == JsonValueKind.Object && f.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
        && type.ValueEquals("dir")
        && f.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
        && name.GetString() is { Length: > 10 } folder && DateOnly.TryParse(folder[..10], out _)
        && f.TryGetProperty("sha", out var sha) && sha.ValueKind == JsonValueKind.String
        && sha.GetString() is { Length: 40 or 64 } hash && hash.All(char.IsAsciiHexDigit);

    /// <summary>
    /// The local folder's posts (Debug), newest first.
    /// </summary>
    static async Task<List<NewsPost>> ReadLocalAsync(string folder, CancellationToken ct)
    {
        var posts = new List<NewsPost>();
        foreach (var dir in Directory.EnumerateDirectories(folder).OrderByDescending(d => d, StringComparer.Ordinal).Take(MaxPosts))
        {
            var name = Path.GetFileName(dir);
            var file = Path.Combine(dir, PostFile);
            if (name.Length > 10 && DateOnly.TryParse(name[..10], out _) && File.Exists(file))
                posts.Add(Parse(name, await File.ReadAllTextAsync(file, ct), new Uri(dir + Path.DirectorySeparatorChar).ToString()));
        }
        return posts;
    }

    /// <summary>
    /// Front matter (<c>---</c> lines around <c>key: value</c> lines: title, date, image), then Markdown.
    /// </summary>
    static NewsPost Parse(string file, string text, string baseUrl)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int bodyStart = 0;
        if (lines.Length > 0 && lines[0].Trim() == "---")
        {
            int end = Array.FindIndex(lines, 1, l => l.Trim() == "---");
            if (end > 0)
            {
                foreach (var line in lines[1..end])
                {
                    if (line.IndexOf(':') is var colon and > 0)
                        meta[line[..colon].Trim()] = line[(colon + 1)..].Trim().Trim('"');
                }
                bodyStart = end + 1;
            }
        }
        DateOnly? date = meta.TryGetValue("date", out var d) && DateOnly.TryParse(d, out var parsed) ? parsed
            : file.Length >= 10 && DateOnly.TryParse(file[..10], out var fromName) ? fromName : null;
        var title = meta.GetValueOrDefault("title") ?? Path.GetFileNameWithoutExtension(file);
        string body = string.Join("\n", lines[bodyStart..]).Trim();
        return new NewsPost(file, title, date, meta.GetValueOrDefault("author"), meta.GetValueOrDefault("image"), body, baseUrl,
            meta.GetValueOrDefault("video"));
    }

    /// <summary>
    /// A link or image path in a post, made absolute against the post's folder. Only local posts can refer to local files.
    /// </summary>
    public static string Resolve(NewsPost post, string url)
    {
        Uri? target;
        bool resolved = Uri.TryCreate(post.BaseUrl, UriKind.Absolute, out var origin)
            ? Uri.TryCreate(origin, url, out target) : Uri.TryCreate(url, UriKind.Absolute, out target);

        if (!resolved || target is null) return "";
        if (target.IsFile && origin is not { IsFile: true }) return "";

        return target.ToString();
    }
}
