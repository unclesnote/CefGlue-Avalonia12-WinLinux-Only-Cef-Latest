#nullable enable
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using Xilium.CefGlue.Common.MediaTranscoding;

namespace CefGlue.Tests.MediaTranscoding;

/// <summary>Plays AAC in Chromium through the injected script with only audio enabled.</summary>
public class AudioBrowserTests : MediaBrowserTestBase
{
    private const string Playing = "a.readyState >= 3 && a.buffered.length && a.buffered.end(0) > 0 && a.currentTime > 0 && !a.error";

    protected override MediaTranscodeOptions CreateOptions() => new() { Audio = { Enabled = true } };

    private static async Task<LocalHttpServer> StartServerAsync()
    {
        var segment = ("audio/aac", MediaFixture.WithId3(await MediaFixture.AdtsAsync()));
        return new(new()
        {
            ["/page.html"] = ("text/html", Encoding.UTF8.GetBytes(PlayerHtml)),
            ["/live.m3u8"] = MediaFixture.Playlist("#EXT-X-TARGETDURATION:3\n#EXTINF:2.7,\n0.aac\n#EXTINF:2.7,\ndirect.aac\n#EXT-X-ENDLIST\n"),
            ["/0.aac"] = segment,
            ["/direct.aac"] = segment
        });
    }

    [TestCase("h.loadSource('/live.m3u8'); h.attachMedia(a);")]
    [TestCase("h.attachMedia(a); h.loadSource('/live.m3u8');")]
    [Requires(MediaTool.GStreamerAudio)]
    public async Task Hls_PlaysInEitherCallOrderAndCleansUp(string connect)
    {
        using var server = await StartServerAsync();
        await LoadHttpUrlAsync(server.BaseUrl + "/page.html");
        Assert.AreEqual("ok", await PlayAsync($$"""
            let parsed = false;
            h.on(Hls.Events.MANIFEST_PARSED, (_, data) => { parsed = Array.isArray(data.levels); a.play(); });
            {{connect}}
            """, $"parsed && {Playing}", """
            (() => {
              const proxied = a.src.startsWith(location.origin + '/__cefglue_media_stream?token=');
              h.destroy();
              return proxied && !a.hasAttribute('src') && !h.origLoadCalled && !h.origAttachCalled && h.destroyed ? 'ok' : 'not cleaned up';
            })()
            """));
    }

    [Test, Requires(MediaTool.GStreamerAudio)]
    public async Task DirectAudio_FallsBackToTheProxy()
    {
        using var server = await StartServerAsync();
        await LoadHttpUrlAsync(server.BaseUrl + "/page.html");
        StringAssert.Contains("/__cefglue_media_stream?token=",
            await PlayAsync("a.src = '/direct.aac'; a.play().catch(() => {});", Playing, "a.src"));
    }

    [Test, Requires(MediaTool.GStreamerAudio)]
    public async Task PageWithoutHttpOrigin_UsesTheVirtualHost()
    {
        using var server = await StartServerAsync();
        await Browser.LoadContent(PlayerHtml);
        StringAssert.StartsWith("https://cefglue-media.localhost/__cefglue_media_stream?token=", await PlayAsync($$"""
            h.on(Hls.Events.MANIFEST_PARSED, () => a.play());
            h.loadSource('{{server.BaseUrl}}/live.m3u8');
            h.attachMedia(a);
            """, Playing, "a.src"));
    }

    [Test]
    public async Task Video_IsLeftAloneWhenDisabled()
    {
        using var server = new LocalHttpServer(new() { ["/page.html"] = ("text/html", Encoding.UTF8.GetBytes(PlayerHtml)) });
        await LoadHttpUrlAsync(server.BaseUrl + "/page.html");
        Assert.AreEqual("ok", await PlayAsync("h.loadSource('/live.m3u8'); h.attachMedia(v);",
            "h.origLoadCalled && h.origAttachCalled && !v.hasAttribute('src')"));
    }
}
