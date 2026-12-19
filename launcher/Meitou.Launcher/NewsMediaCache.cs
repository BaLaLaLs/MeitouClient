using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Meitou.Content;

namespace Meitou.Launcher;

/// <summary>
/// The pictures and videos of news posts and release notes: downloaded once and kept in <c>news-cache/</c> by a hash of their URL, so they
/// show offline; a local post's files (Debug) are read where they are.
/// </summary>
public sealed class NewsMediaCache(HttpClient http)
{
    /// <summary>
    /// The cache file of <paramref name="url"/>: the first 32 hex digits of the URL's SHA-256, then <paramref name="extension"/>.
    /// </summary>
    static string CacheFile(string directory, string url, string extension) =>
        Path.Combine(directory, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..32] + extension);

    /// <summary>
    /// A file's first <paramref name="length"/> bytes (a video's poster frame), fetched with a Range request and cached apart from the
    /// whole file; the whole file when it is already cached or the server sends all of it. Null when it cannot be had.
    /// </summary>
    public Task<byte[]?> HeadAsync(string url, int length, CancellationToken ct = default) => ReadAsync(url, length, ct);

    /// <summary>
    /// An image's bytes, from the disk cache or downloaded once; null when it cannot be had.
    /// </summary>
    public Task<byte[]?> ImageAsync(string url, CancellationToken ct = default) => ReadAsync(url, null, ct);

    /// <summary>
    /// Local files stay local. Only supported GitHub hosts may switch routes, and only in smart mode.
    /// </summary>
    async Task<byte[]?> ReadAsync(string url, int? length, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        if (uri.IsFile) return await ReadLocalAsync(uri.LocalPath, length, ct);
        if (uri.Scheme is not ("https" or "http")) return null;

        GitHubProxy.Mirror[] routes = GitHubProxy.CanRoute(url) ? GitHubProxy.InfoRoutes() : [GitHubProxy.Active];
        foreach (var mirror in routes)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await ReadMirrorAsync(mirror, url, length, ct);
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or UnauthorizedAccessException)
            {
                ct.ThrowIfCancellationRequested();
            }
        }

        return null;
    }

    /// <summary>
    /// A local post's picture or video (Debug), optionally just the start of a video for its poster frame.
    /// </summary>
    static async Task<byte[]?> ReadLocalAsync(string path, int? length, CancellationToken ct)
    {
        try
        {
            if (length is null) return await File.ReadAllBytesAsync(path, ct);

            await using var stream = File.OpenRead(path);
            var head = new byte[Math.Min(length.Value, stream.Length)];
            await stream.ReadExactlyAsync(head, ct);

            return head;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The selected route's cache first, then its server. A server may satisfy a range request with the complete video.
    /// </summary>
    async Task<byte[]> ReadMirrorAsync(GitHubProxy.Mirror mirror, string url, int? length, CancellationToken ct)
    {
        var directory = NewsFeed.CacheDirectory(mirror);
        var whole = CacheFile(directory, url, ".img");
        var head = CacheFile(directory, url, ".head");
        if (File.Exists(whole)) return await File.ReadAllBytesAsync(whole, ct);
        if (length is not null && File.Exists(head)) return await File.ReadAllBytesAsync(head, ct);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(NewsFeed.RouteTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, mirror.Route(url));
        if (length.HasValue) request.Headers.Range = new RangeHeaderValue(0, length.Value - 1);

        using var response = await http.SendAsync(request, timeout.Token);
        NewsFeed.EnsureRawResponse(response);
        bool partial = response.StatusCode == HttpStatusCode.PartialContent;
        if (partial && !length.HasValue) throw new HttpRequestException();

        var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
        if (bytes.Length == 0) throw new HttpRequestException();

        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        AtomicFile.WriteAllBytes(partial ? head : whole, bytes);

        return bytes;
    }
}
