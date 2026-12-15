using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.Json.Serialization;
using SciFile.App.Presentation;

namespace SciFile.App.Services;

internal enum UpdateStatus { Current, Available, Offline, TimedOut, RateLimited, Unavailable, Failed }

internal sealed record UpdateResult(UpdateStatus Status, string? Tag = null, string? Notes = null)
{
    public string Page => Tag is null ? ReleaseInfo.Releases : ReleaseInfo.TagPrefix + Tag;
}

internal sealed class UpdateService(HttpClient client, Func<bool> networkAvailable)
{
    private sealed record Release([property: JsonPropertyName("tag_name")] string? Tag,
        bool? Draft, bool? Prerelease, string? Body);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly HttpClient PublicApi = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ActivityHeadersPropagator = null,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { MaxResponseContentBufferSize = 4 * 1024 * 1024 };

    public static Task<UpdateResult> CheckCurrentAsync(CancellationToken token) =>
        Task.Run(() => new UpdateService(PublicApi, NetworkInterface.GetIsNetworkAvailable)
            .CheckAsync(ReleaseInfo.Version, token), token);

    public async Task<UpdateResult> CheckAsync(string installed, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (ReleaseVersion.Parse(installed) is not { } current) return new(UpdateStatus.Failed);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            if (!networkAvailable()) return new(UpdateStatus.Offline);
            ReleaseVersion? best = null;
            Release? newest = null;
            // Never follow a server-provided URL. Only advance the page on the same fixed endpoint.
            for (int page = 1; page <= 10; page++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{ReleaseInfo.Api}?per_page=100&page={page}");
                request.Headers.UserAgent.ParseAdd("SciFile");
                request.Headers.Accept.ParseAdd("application/vnd.github+json");
                request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
                using var response = await client.SendAsync(request, deadline.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.TooManyRequests ||
                    response.StatusCode == HttpStatusCode.Forbidden &&
                    (response.Headers.Contains("Retry-After") ||
                     response.Headers.TryGetValues("X-RateLimit-Remaining", out var counts) && counts.Contains("0")))
                    return new(UpdateStatus.RateLimited);
                if (response.StatusCode == HttpStatusCode.NotFound) return new(UpdateStatus.Unavailable);
                if (response.StatusCode != HttpStatusCode.OK) return new(UpdateStatus.Failed);

                await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                var entries = await JsonSerializer.DeserializeAsync<Release?[]>(stream, JsonOptions, deadline.Token)
                    .ConfigureAwait(false);
                if (entries is null) return new(UpdateStatus.Failed);
                foreach (var release in entries)
                {
                    if (release is not { Draft: false, Prerelease: bool prerelease } ||
                        ReleaseVersion.ParseTag(release.Tag) is not { } version) continue;
                    if (current.Beta is null && (prerelease || version.Beta is not null)) continue;
                    if (version.CompareTo(best) <= 0) continue;
                    best = version;
                    newest = release;
                }

                if (response.Headers.TryGetValues("Link", out var links) &&
                    links.Any(value => value.Contains("rel=\"next\"", StringComparison.OrdinalIgnoreCase)))
                    continue;

                if (newest is null || best is null) return new(UpdateStatus.Unavailable);
                return best.CompareTo(current) > 0
                    ? new(UpdateStatus.Available, newest.Tag, newest.Body)
                    : new(UpdateStatus.Current);
            }
            return new(UpdateStatus.Failed); // An incomplete list cannot establish that the app is current.
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new(UpdateStatus.TimedOut); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or NetworkInformationException)
        {
            return new(UpdateStatus.Failed);
        }
    }
}
