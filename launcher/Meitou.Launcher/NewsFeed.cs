using System.Net;
using System.Text.Json;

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

        var mirror = GitHubProxy.Active;
        var directory = CacheDirectory(mirror);
        Directory.CreateDirectory(directory);
        var listFile = Path.Combine(directory, "list.json");
        var etagFile = Path.Combine(directory, "list.etag");
        string? listJson = File.Exists(listFile) ? await File.ReadAllTextAsync(listFile, ct) : null;
        var (json, problem) = await FetchListAsync(listJson, listFile, etagFile, mirror, ct);
        if (json is null) return ([], problem);

        return await ParsePostsAsync(json, problem, directory, mirror, ct);
    }

    /// <summary>
    /// Asks for the article list, conditionally on the saved ETag, and keeps a fresh copy. A failure keeps the list read before (null when
    /// there was none) with a problem line.
    /// </summary>
    async Task<(string? Json, string? Problem)> FetchListAsync(string? listJson, string listFile, string etagFile, GitHubProxy.Mirror mirror,
        CancellationToken ct)
    {
        string? problem = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            using var request = LauncherRepository.ApiRequest($"/contents/{Folder}?ref={Branch}", mirror);
            if (listJson is not null && File.Exists(etagFile))
                request.Headers.TryAddWithoutValidation("If-None-Match", await File.ReadAllTextAsync(etagFile, ct));
            using var response = await http.SendAsync(request, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotModified) { }
            else if (response.IsSuccessStatusCode)
            {
                var fresh = await response.Content.ReadAsStringAsync(timeout.Token);
                using var doc = JsonDocument.Parse(fresh);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException();

                await File.WriteAllTextAsync(listFile, fresh, ct);
                await File.WriteAllTextAsync(etagFile, response.Headers.ETag?.ToString() ?? "", ct);
                listJson = fresh;
            }
            else if (response.StatusCode == HttpStatusCode.NotFound) listJson = "[]";
            else problem = LauncherText.Translate("News: {2} answered {1}", (int)response.StatusCode, LauncherRepository.SourceName(mirror));
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or JsonException)
        {
            problem = LauncherText.Translate("News: {1} not reachable", LauncherRepository.SourceName(mirror))
                + (listJson is null ? "" : LauncherText.Translate("; showing what was read before"));
        }

        return (listJson, problem);
    }

    /// <summary>
    /// The posts of the article list, newest first: each article's post is read from the cache, or downloaded once per tree hash.
    /// </summary>
    async Task<(List<NewsPost> Posts, string? Problem)> ParsePostsAsync(string listJson, string? problem, string directory,
        GitHubProxy.Mirror mirror, CancellationToken ct)
    {
        var posts = new List<NewsPost>();
        using var doc = JsonDocument.Parse(listJson);
        var folders = ArticleFolders(doc);
        foreach (var (name, sha) in folders)
        {
            var baseUrl = $"{LauncherRepository.Raw(Branch)}/{Folder}/{Uri.EscapeDataString(name)}/";
            var cached = Path.Combine(directory, sha + ".md");
            try
            {
                if (!File.Exists(cached))
                {
                    using var response = await http.GetAsync(mirror.Route(baseUrl + PostFile), ct);
                    if (response.StatusCode == HttpStatusCode.NotFound) continue; // a folder without a post yet
                    response.EnsureSuccessStatusCode();
                    await File.WriteAllTextAsync(cached, await response.Content.ReadAsStringAsync(ct), ct);
                }

                posts.Add(Parse(name, await File.ReadAllTextAsync(cached, ct), baseUrl));
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException)
            {
                problem ??= $"News: {name} could not be read";
            }
        }

        return (posts, problem);
    }

    /// <summary>
    /// The article folders of the list (named by date, newest first, at most <see cref="MaxPosts"/>): their name and tree hash, which changes
    /// whenever anything in them does.
    /// </summary>
    static List<(string Name, string Sha)> ArticleFolders(JsonDocument doc) =>
        doc.RootElement.ValueKind == JsonValueKind.Array
            ? doc.RootElement.EnumerateArray()
                .Where(IsArticleFolder)
                .Select(f => (Name: f.GetProperty("name").GetString()!, Sha: f.GetProperty("sha").GetString()!))
                .OrderByDescending(f => f.Name, StringComparer.Ordinal)
                .Take(MaxPosts)
                .ToList()
            : [];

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
