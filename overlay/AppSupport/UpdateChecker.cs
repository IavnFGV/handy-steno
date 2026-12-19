using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace AppSupport;

public enum UpdateState { NotChecked, Checking, Latest, Available, NoReleases, Failed }

/// <param name="Page">Page of the release, built from the checked tag and never taken from the answer.</param>
public sealed record Release(BuildVersion Version, string Notes, DateTimeOffset? Published, Uri Page, Uri Download);

/// <summary>
/// Looks for a newer release on GitHub. Links are built from the checked tag.
/// </summary>
public sealed class UpdateChecker(AppInfo app, HttpMessageHandler? handler = null)
{
    private const int MaxAnswer = 4 * 1024 * 1024;
    private readonly HttpClient http = Support.Http(app, handler, TimeSpan.FromSeconds(20));

    public UpdateState State { get; private set; }
    public Release? Newest { get; private set; }

    public void UseDemoRelease()
    {
        var version = app.Version with { Build = app.Version.Build + 1 };
        Newest = new Release(version, "", null,
            new Uri($"https://github.com/{app.Repo}/releases/tag/{version.Tag}"), DownloadAddress(app, version));
        State = UpdateState.Available;
    }

    public async Task CheckAsync()
    {
        if (State == UpdateState.Checking) return;
        State = UpdateState.Checking;
        Newest = null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{app.Repo}/releases?per_page=100");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var response = await http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                State = UpdateState.NoReleases; // No such repository for an outside reader: it is private or has no releases.
                return;
            }
            response.EnsureSuccessStatusCode();
            using var answer = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
            Newest = answer.RootElement.EnumerateArray().Select(Read).OfType<Release>().MaxBy(release => release.Version);
            State = Newest == null ? UpdateState.NoReleases
                : Newest.Version.CompareTo(app.Version) > 0 ? UpdateState.Available : UpdateState.Latest;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException
                                          or InvalidOperationException or KeyNotFoundException)
        {
            State = UpdateState.Failed;
        }
    }

    private Release? Read(JsonElement release)
    {
        try { return ReadChecked(release); }
        catch (Exception error) when (error is InvalidOperationException or KeyNotFoundException) { return null; } // Others may be fine.
    }

    private Release? ReadChecked(JsonElement release)
    {
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean() ||
            BuildVersion.Parse(release.GetProperty("tag_name").GetString()) is not { } version)
            return null;
        var file = FileName(app, version);
        if (!release.GetProperty("assets").EnumerateArray().Any(asset =>
                asset.GetProperty("name").GetString() == file && asset.GetProperty("state").GetString() == "uploaded"))
            return null; // The release is still being published.
        var notes = release.GetProperty("body").GetString()?.Trim() ?? "";
        return new Release(version, notes.Length > 4000 ? notes[..4000] + "…" : notes,
            release.GetProperty("published_at") is { ValueKind: JsonValueKind.String } published && published.TryGetDateTimeOffset(out var date) ? date : null,
            new Uri($"https://github.com/{app.Repo}/releases/tag/{version.Tag}"),
            DownloadAddress(app, version));
    }

    internal static long AnswerLimit => MaxAnswer;
    internal static string FileName(AppInfo app, BuildVersion version) => $"{app.Asset}-{version.Tag[1..]}-win-x64-setup.exe";
    public static Uri DownloadAddress(AppInfo app, BuildVersion version) =>
        new($"https://github.com/{app.Repo}/releases/download/{version.Tag}/{FileName(app, version)}");
}

internal static class Support
{
    public static HttpClient Http(AppInfo app, HttpMessageHandler? handler, TimeSpan timeout)
    {
        // A redirect could carry the request, and with it the key, to another address.
        var http = new HttpClient(handler ?? new SocketsHttpHandler
            { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(15) })
            { Timeout = timeout, MaxResponseContentBufferSize = UpdateChecker.AnswerLimit };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(app.Id, app.Version.Product));
        return http;
    }
}
