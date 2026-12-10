using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Velopack;
using Velopack.Logging;
using Velopack.Sources;

namespace Meitou.Launcher;

/// <summary>
/// Reads and verifies the fork's channel feed and packages through the selected public GitHub mirror.
/// </summary>
sealed class ForkReleaseSource(string repository) : IUpdateSource
{
    /// <summary>
    /// The package ID assigned by the fork's Windows packaging workflow.
    /// </summary>
    internal const string PackageId = "MeitouMirrorLauncher";

    /// <summary>
    /// The public key that verifies the workflow's detached signatures.
    /// </summary>
    const string PublicKeyResource = "Meitou.ForkUpdatePublicKey.pem";

    /// <summary>
    /// Time limits per mirror. Packages may need longer than the small release feed.
    /// </summary>
    static readonly TimeSpan FeedTimeout = TimeSpan.FromSeconds(10), PackageTimeout = TimeSpan.FromMinutes(3);

    /// <summary>
    /// The shared HTTP client. Each operation supplies its own timeout.
    /// </summary>
    static readonly HttpClient Http = CreateClient();

    /// <summary>
    /// The fork's release page for portable launchers.
    /// </summary>
    internal string ReleasePage => $"{repository}/releases/latest";

    /// <inheritdoc />
    public Task<VelopackAssetFeed> GetReleaseFeed(IVelopackLogger logger, string? appId, string channel,
        Guid? stagingId = null, VelopackAsset? latestLocalRelease = null)
    {
        string file = $"{ReleasePage}/download/releases.{channel}.json";
        return TryMirrorsAsync(logger, FeedTimeout, (mirror, ct) => ReadFeedAsync(mirror, file, ct), default);
    }

    /// <inheritdoc />
    public Task DownloadReleaseEntry(IVelopackLogger logger, VelopackAsset releaseEntry, string localFile, Action<int> progress,
        CancellationToken cancelToken = default)
    {
        if (!IsForkPackage(releaseEntry)) throw new InvalidDataException("Invalid fork update package.");

        string file = $"{repository}/releases/download/launcher-v{releaseEntry.Version}/{Uri.EscapeDataString(releaseEntry.FileName)}";
        return TryMirrorsAsync(logger, PackageTimeout,
            (mirror, ct) => DownloadPackageAsync(mirror.Route(file), releaseEntry, localFile, progress, ct), cancelToken);
    }

    /// <summary>
    /// Limits buffered feed and signature responses. Packages are streamed separately.
    /// </summary>
    static HttpClient CreateClient()
    {
        var client = Releases.CreateClient();
        client.MaxResponseContentBufferSize = 1024 * 1024;
        return client;
    }

    /// <summary>
    /// Reads the exact feed bytes and checks their signature before Velopack parses any package metadata.
    /// </summary>
    static async Task<VelopackAssetFeed> ReadFeedAsync(GitHubProxy.Mirror mirror, string url, CancellationToken ct)
    {
        var bytes = await Http.GetByteArrayAsync(mirror.Route(url), ct).ConfigureAwait(false);
        var signature = await Http.GetByteArrayAsync(mirror.Route(url + ".sig"), ct).ConfigureAwait(false);
        using var keyStream = Assembly.GetExecutingAssembly().GetManifestResourceStream(PublicKeyResource)
            ?? throw new InvalidOperationException("Missing fork update public key.");
        using var keyReader = new StreamReader(keyStream);
        using var key = RSA.Create();
        key.ImportFromPem(keyReader.ReadToEnd());

        if (!key.VerifyData(bytes, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new InvalidDataException("Invalid fork update feed signature.");

        var feed = VelopackAssetFeed.FromJson(Encoding.UTF8.GetString(bytes));
        var assets = feed.Assets.Where(IsForkPackage).ToArray();
        if (!assets.Any(asset => asset.Type == VelopackAssetType.Full))
            throw new InvalidDataException("The signed fork update feed has no usable full package.");

        return feed with { Assets = assets };
    }

    /// <summary>
    /// Downloads a package to Velopack's temporary path and validates it before reporting success.
    /// </summary>
    static async Task<bool> DownloadPackageAsync(string url, VelopackAsset asset, string path, Action<int> progress, CancellationToken ct)
    {
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var output = File.Create(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long downloaded = 0;
        int previousProgress = -1;

        while (true)
        {
            int count = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (count == 0) break;

            downloaded += count;
            if (downloaded > asset.Size) throw new InvalidDataException("Fork update package exceeds its signed size.");

            await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            hash.AppendData(buffer, 0, count);
            int percent = (int)(100.0 * downloaded / asset.Size);
            if (percent == previousProgress) continue;

            progress(percent);
            previousProgress = percent;
        }

        if (downloaded != asset.Size || !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), asset.SHA256,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Fork update package does not match its signed feed.");

        return true;
    }

    /// <summary>
    /// Manual choices use one route. Automatic tries the other mirrors if a request or its verification fails.
    /// </summary>
    static async Task<T> TryMirrorsAsync<T>(IVelopackLogger logger, TimeSpan timeout,
        Func<GitHubProxy.Mirror, CancellationToken, Task<T>> request, CancellationToken ct)
    {
        var routes = GitHubProxy.IsAutomatic ? GitHubProxy.AutomaticRoutes() : [GitHubProxy.Active];
        for (int index = 0; ; index++)
        {
            ct.ThrowIfCancellationRequested();
            var mirror = routes[index];
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(timeout);
            logger.Info(LauncherText.Translate("Checking {1} for releases...", LauncherRepository.SourceName(mirror)));

            try
            {
                return await request(mirror, attempt.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (index < routes.Length - 1 && !ct.IsCancellationRequested
                && ex is HttpRequestException or HttpIOException or OperationCanceledException or InvalidDataException or JsonException)
            {
                logger.Warn(LauncherText.Translate("{2} not reachable ({1})", ex.Message, LauncherRepository.SourceName(mirror)));
            }
        }
    }

    /// <summary>
    /// Stable fork packages must have a SHA-256 digest and a leaf filename.
    /// </summary>
    static bool IsForkPackage(VelopackAsset asset) => string.Equals(asset.PackageId, PackageId, StringComparison.OrdinalIgnoreCase)
        && asset.Version is { IsPrerelease: false } && asset.Type is VelopackAssetType.Full or VelopackAssetType.Delta
        && asset.Size > 0 && asset.SHA256 is { Length: 64 } digest && digest.All(char.IsAsciiHexDigit)
        && asset.FileName is { } file && file.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase)
        && file.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+');
}
