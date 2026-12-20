using System.Net;
using DeckAgent.Core;

namespace DeckAgent.Tests;

public class NewerVersionTests
{
    private static string Releases(params (string Tag, bool Pre, bool Draft, string? Url)[] list) => "[" + string.Join(",", list.Select(r =>
        $$"""{"tag_name":"{{r.Tag}}","prerelease":{{(r.Pre ? "true" : "false")}},"draft":{{(r.Draft ? "true" : "false")}},"html_url":"{{r.Url ?? $"https://github.com/teamnils/DeskPanel/releases/tag/{r.Tag}"}}"}""")) + "]";

    private sealed class Fake(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        public int Asked;
        public string? Agent;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked++;
            Agent = request.Headers.UserAgent.ToString();
            return Task.FromResult(answer());
        }
    }

    [Fact]
    public void A_stable_user_sees_stable_releases_only()
    {
        var json = Releases(("v2.0.0", false, false, null), ("v2.1.0", false, false, null), ("v2.2.0", true, false, null), ("v2.3.0", false, true, null));
        Assert.Equal("2.1.0", NewerVersion.Newest(json, new Version("2.0.0.0"))!.Version);
        Assert.Null(NewerVersion.Newest(json, new Version("2.1.0")));
    }

    [Fact]
    public void Someone_on_a_pre_release_also_sees_newer_pre_releases()
    {
        var json = Releases(("v2.0.0", true, false, null), ("v2.0.1", true, false, null), ("v1.10.1", false, false, null));
        Assert.Equal("2.0.1", NewerVersion.Newest(json, new Version("2.0.0"))!.Version);
    }

    [Fact]
    public void Only_links_to_the_own_release_pages_are_offered()
    {
        var json = Releases(("v9.0.0", false, false, "https://example.com/setup.exe"), ("not-a-version", false, false, null));
        Assert.Null(NewerVersion.Newest(json, new Version("2.0.0")));
    }

    [Fact]
    public async Task It_asks_once_and_stays_quiet_on_errors()
    {
        var fake = new Fake(() => new HttpResponseMessage { Content = new StringContent(Releases(("v3.0.0", false, false, null))) });
        var check = new NewerVersion(new Version("2.0.0"), fake);
        Assert.Equal("3.0.0", (await check.FindAsync(default))!.Version);
        Assert.Equal("3.0.0", (await check.FindAsync(default))!.Version);
        Assert.Equal((1, "DeskPanel"), (fake.Asked, fake.Agent));

        var broken = new Fake(() => new HttpResponseMessage(HttpStatusCode.Forbidden));
        var failing = new NewerVersion(new Version("2.0.0"), broken);
        Assert.Null(await failing.FindAsync(default));
        Assert.Null(await failing.FindAsync(default));
        Assert.Equal(1, broken.Asked);
    }
}
