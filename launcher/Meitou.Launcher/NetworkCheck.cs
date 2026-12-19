using System.Text.Json;

namespace Meitou.Launcher;

/// <summary>
/// A live check of a draft route. Reads bypass the repository cache and never change the launcher's current routes.
/// </summary>
sealed class NetworkCheck(HttpClient http, Releases releases, NewsFeed news, bool includePrereleases)
{
    /// <summary>
    /// Outcome of one channel. The metadata check can supply the package for a cold start.
    /// </summary>
    internal sealed record Result(string Message, bool Available, ReleaseAsset? Package = null);

    /// <summary>
    /// Checks the complete release list, news directory and newest article.
    /// </summary>
    internal async Task<Result> InfoAsync(GitHubProxy.Mirror mirror, CancellationToken ct)
    {
        var listing = RunAsync(CheckReleasesAsync, mirror, ct);
        var articles = RunAsync(CheckNewsAsync, mirror, ct);
        var results = await Task.WhenAll(listing, articles);

        // A failed news request must not hide the package needed by the independent download check on first start.
        if (!results[0].Available) return results[0];

        return results[1] with { Package = results[0].Package };
    }

    /// <summary>
    /// Fetches the available package even if the independent news request fails.
    /// </summary>
    async Task<Result> CheckReleasesAsync(GitHubProxy.Mirror mirror, CancellationToken ct)
    {
        var package = await releases.CheckAsync(mirror, includePrereleases, ct);
        return new(LauncherText.Translate("Route available"), true, package);
    }

    /// <summary>
    /// Checks the current news feed without falling back to cached articles.
    /// </summary>
    async Task<Result> CheckNewsAsync(GitHubProxy.Mirror mirror, CancellationToken ct)
    {
        await news.CheckAsync(mirror, ct);
        return new(LauncherText.Translate("Route available"), true);
    }

    /// <summary>
    /// Reads only the ZIP signature from the normal game download endpoint. This is a reachability check, not a digest check.
    /// </summary>
    internal Task<Result> DownloadAsync(GitHubProxy.Mirror mirror, ReleaseAsset? asset, CancellationToken ct)
    {
        if (asset is null || !GitHubProxy.CanRoute(asset.Url))
            return Task.FromResult(new Result(LauncherText.Translate("No package"), false));

        return RunAsync(CheckDownload, mirror, ct);

        async Task<Result> CheckDownload(GitHubProxy.Mirror route, CancellationToken token)
        {
            using var response = await http.GetAsync(route.Route(asset.Url), HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(token);
            var header = new byte[4];
            await stream.ReadExactlyAsync(header, token);
            if (!ReleaseDownload.HasZipHeader(header)) throw new InvalidDataException();

            return new(LauncherText.Translate("Download reachable"), true);
        }
    }

    /// <summary>
    /// Times out each task separately. Cancelling the dialog leaves the replacement check in charge of its own labels.
    /// </summary>
    static async Task<Result> RunAsync(Func<GitHubProxy.Mirror, CancellationToken, Task<Result>> check, GitHubProxy.Mirror mirror,
        CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            return await check(mirror, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(LauncherText.Translate("Timed out"), false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or JsonException)
        {
            return new(LauncherText.Translate("Unavailable"), false);
        }
    }
}
