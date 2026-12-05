using System.Security.Cryptography;
using DeckAgent.Core;
using DeckAgent.Core.Actions;
using DeckAgent.TestClient;

namespace DeckAgent.Tests;

/// <summary>Skipped on machines without an APK signed with the published certificate (own builds, fresh clones).</summary>
public sealed class ReleaseApkFactAttribute : FactAttribute
{
    public ReleaseApkFactAttribute()
    {
        if (UpdateTests.Apk() is not { } apk || !ApkSignature.IsSignedWith(apk, ApkSignature.ReleaseCertificate))
            Skip = "needs android/app/build/outputs/apk/release/app-release.apk signed with the published certificate";
    }
}

public class UpdateTests
{
    /// <summary>The release APK of the last build.</summary>
    internal static byte[]? Apk()
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(repo!.FullName, "DeskPanel.slnx"))) repo = repo.Parent;
        var path = Path.Combine(repo.FullName, "android", "app", "build", "outputs", "apk", "release", "app-release.apk");
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    [Fact]
    public void Another_certificate_can_be_trusted_by_a_file_next_to_the_agent()
    {
        using var dir = new TempDir();
        Assert.Equal(ApkSignature.ReleaseCertificate, ApkSignature.TrustedCertificate(dir.Path));
        var file = Path.Combine(dir.Path, ApkSignature.CertificateFile);
        File.WriteAllText(file, string.Join(":", Enumerable.Repeat("AB", 32)) + "\r\n");
        Assert.Equal(string.Concat(Enumerable.Repeat("ab", 32)), ApkSignature.TrustedCertificate(dir.Path));
        File.WriteAllText(file, "not a fingerprint");
        Assert.Equal("", ApkSignature.TrustedCertificate(dir.Path));
    }

    [ReleaseApkFact]
    public void Only_the_untouched_release_build_is_accepted()
    {
        var apk = Apk();
        Assert.NotNull(apk);
        Assert.True(ApkSignature.IsSignedWith(apk, ApkSignature.ReleaseCertificate));
        Assert.False(ApkSignature.IsSignedWith(apk, new string('0', 64)));
        foreach (var at in new[] { 100, apk.Length / 2, apk.Length - 30 })
        {
            var changed = (byte[])apk.Clone();
            changed[at] ^= 1;
            Assert.False(ApkSignature.IsSignedWith(changed, ApkSignature.ReleaseCertificate), $"change at {at} accepted");
        }
        Assert.False(ApkSignature.IsSignedWith("not an apk at all, just some text"u8.ToArray(), ApkSignature.ReleaseCertificate));
        Assert.False(ApkSignature.IsSignedWith([], ApkSignature.ReleaseCertificate));
    }

    [ReleaseApkFact]
    public async Task A_logged_in_phone_downloads_the_app_and_a_foreign_file_is_refused()
    {
        var apk = Apk()!;
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "DeskPanel.apk");
        File.WriteAllBytes(path, apk);
        var store = new ConfigStore(dir.Path);
        store.LoadOrCreate();
        await using var server = new DeckServer(store, new ActionExecutor(new FakeSystem()), null, _ => false,
            new ServerOptions { LoopbackOnly = true, Port = 0, ApkPath = path });
        await server.StartAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var phone = new DeckClient();
        await phone.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws"), limit.Token);
        Assert.True(await phone.AuthenticateAsync(store.Current.Token, limit.Token));

        await phone.SendAsync(new { type = "update" }, limit.Token);
        var info = await phone.WaitForAsync("updateInfo", limit.Token);
        var received = new MemoryStream();
        for (var i = 0; i < info.GetProperty("chunks").GetInt32(); i++)
        {
            var chunk = await phone.WaitForAsync("updateChunk", limit.Token);
            Assert.Equal(i, chunk.GetProperty("index").GetInt32());
            received.Write(Convert.FromBase64String(chunk.GetProperty("data").GetString()!));
        }
        Assert.Equal(apk, received.ToArray());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(apk)), info.GetProperty("sha256").GetString());

        await Task.Delay(200);
        File.WriteAllText(path, "something else");
        await phone.SendAsync(new { type = "update" }, limit.Token);
        Assert.True((await phone.WaitForAsync("updateInfo", limit.Token)).TryGetProperty("error", out _));
    }
}
