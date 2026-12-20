using System.Text.Json;

namespace DeckAgent.Core;

public sealed record Release(string Version, string Url);

/// <summary>Asks GitHub at most once a day whether there is a newer release. It only tells: nothing is downloaded.</summary>
public sealed class NewerVersion(Version current, HttpMessageHandler? handler = null)
{
    private const string Api = "https://api.github.com/repos/teamnils/DeskPanel/releases?per_page=30";
    private const string Pages = "https://github.com/teamnils/DeskPanel/releases/";
    private static readonly TimeSpan Fresh = TimeSpan.FromDays(1), Retry = TimeSpan.FromHours(1);

    private readonly HttpClient _http = new(handler ?? new HttpClientHandler())
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 4_000_000,
    };
    private readonly SemaphoreSlim _one = new(1);
    private Release? _found;
    private DateTime _next;

    public async Task<Release?> FindAsync(CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            if (DateTime.UtcNow < _next) return _found;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, Api);
                // GitHub wants a name; it says nothing about this PC.
                request.Headers.UserAgent.ParseAdd("DeskPanel");
                using var response = await _http.SendAsync(request, ct);
                response.EnsureSuccessStatusCode();
                _found = Newest(await response.Content.ReadAsStringAsync(ct), current);
                _next = DateTime.UtcNow + Fresh;
            }
            catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException
                or KeyNotFoundException || (e is TaskCanceledException && !ct.IsCancellationRequested))
            {
                Log.Write($"update check failed: {e.Message}");
                _next = DateTime.UtcNow + Retry;
            }
            return _found;
        }
        finally { _one.Release(); }
    }

    /// <summary>Stable releases count. Pre-releases only for someone who already runs one.</summary>
    internal static Release? Newest(string json, Version current)
    {
        using var document = JsonDocument.Parse(json);
        var releases = new List<(Version Version, bool Pre, string Url)>();
        foreach (var r in document.RootElement.EnumerateArray())
        {
            var url = r.GetProperty("html_url").GetString() ?? "";
            if (r.GetProperty("draft").GetBoolean() || !url.StartsWith(Pages, StringComparison.Ordinal)) continue;
            if (!Version.TryParse((r.GetProperty("tag_name").GetString() ?? "").TrimStart('v'), out var version)) continue;
            releases.Add((Three(version), r.GetProperty("prerelease").GetBoolean(), url));
        }
        var mine = Three(current);
        var onPre = releases.Any(r => r.Version == mine && r.Pre);
        var best = releases.Where(r => r.Version > mine && (onPre || !r.Pre)).OrderByDescending(r => r.Version).FirstOrDefault();
        return best.Url is null ? null : new Release(best.Version.ToString(), best.Url);
    }

    private static Version Three(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));
}
