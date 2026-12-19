using System.Security.Cryptography;

namespace Meitou.Launcher;

/// <summary>
/// Downloads one game ZIP. A retry starts at byte zero so neither data nor the digest can span mirrors.
/// </summary>
sealed class ReleaseDownload(HttpClient http, ReleaseAsset asset, string zip, IProgress<(long Done, long Total)> progress)
{
    /// <summary>
    /// A limit on waiting for headers or more bytes, independent of the size of the download.
    /// </summary>
    static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The transfer buffer, reused across attempts.
    /// </summary>
    readonly byte[] _buffer = new byte[1 << 16];

    /// <summary>
    /// The first local file header of a game ZIP. A mirror can return an HTML page with a successful HTTP status.
    /// </summary>
    internal static bool HasZipHeader(ReadOnlySpan<byte> data) => data.StartsWith("PK\u0003\u0004"u8);

    /// <summary>
    /// Tries the selected routes once each. Cancellation, local file errors and installation failures never switch routes.
    /// </summary>
    internal async Task FetchAsync(CancellationToken ct)
    {
        GitHubProxy.Mirror[] routes = GitHubProxy.CanRoute(asset.Url) ? GitHubProxy.DownloadRoutes() : [GitHubProxy.Direct];
        for (int i = 0; i < routes.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var mirror = routes[i];
            try
            {
                await FetchFromAsync(mirror.Route(asset.Url), ct);
                if (routes.Length > 1) GitHubProxy.UseAutomaticDownloadMirror(mirror);

                return;
            }
            catch (Exception e) when (i + 1 < routes.Length && !ct.IsCancellationRequested &&
                e is HttpRequestException or InvalidDataException or OperationCanceledException)
            {
                progress.Report((0, asset.Size));
            }
            catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
            {
                throw new HttpRequestException(LauncherText.Translate("The download timed out."), e);
            }
        }
    }

    /// <summary>
    /// Requests a single download and checks the advertised size against the release before writing anything.
    /// </summary>
    async Task FetchFromAsync(string url, CancellationToken ct)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(IdleTimeout);

        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, idle.Token);
        response.EnsureSuccessStatusCode();
        long total = response.Content.Headers.ContentLength ?? asset.Size;
        if (asset.Size > 0 && total != asset.Size) throw Damaged();

        await using var source = await response.Content.ReadAsStreamAsync(idle.Token);
        idle.CancelAfter(Timeout.InfiniteTimeSpan);
        await CopyAsync(source, total, idle, ct);
    }

    /// <summary>
    /// Truncates any previous attempt, hashes the bytes as they arrive and reports completion only after verification.
    /// </summary>
    async Task CopyAsync(Stream source, long total, CancellationTokenSource idle, CancellationToken ct)
    {
        await using var file = File.Create(zip);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long done = 0, reported = 0;
        while (true)
        {
            int n = await ReadAsync(source, idle, done == 0);
            if (done == 0 && !HasZipHeader(_buffer.AsSpan(0, n))) throw Damaged();
            if (n == 0) break;
            if (total > 0 && done + n > total) throw Damaged();

            await file.WriteAsync(_buffer.AsMemory(0, n), ct);
            sha.AppendData(_buffer, 0, n);
            done += n;
            if (done == total || Environment.TickCount64 - reported < 100) continue;

            progress.Report((done, total));
            reported = Environment.TickCount64;
        }

        if (total > 0 && done != total) throw Damaged();
        if (asset.Digest is { } digest && digest.StartsWith("sha256:", StringComparison.Ordinal) &&
            !digest.AsSpan(7).Equals(Convert.ToHexStringLower(sha.GetHashAndReset()), StringComparison.OrdinalIgnoreCase))
            throw Damaged();

        progress.Report((done, total));
    }

    /// <summary>
    /// Waits for at least the signature on the first read. Only an I/O failure reading the network stream is retryable.
    /// </summary>
    async ValueTask<int> ReadAsync(Stream source, CancellationTokenSource idle, bool first)
    {
        idle.CancelAfter(IdleTimeout);
        try
        {
            return await source.ReadAtLeastAsync(_buffer, first ? 4 : 1, throwOnEndOfStream: false, idle.Token);
        }
        catch (IOException e)
        {
            throw new HttpRequestException(e.Message, e);
        }
        finally
        {
            idle.CancelAfter(Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// A response other than the expected game archive.
    /// </summary>
    static InvalidDataException Damaged() => new(LauncherText.Translate("The downloaded file is incomplete or damaged."));
}
