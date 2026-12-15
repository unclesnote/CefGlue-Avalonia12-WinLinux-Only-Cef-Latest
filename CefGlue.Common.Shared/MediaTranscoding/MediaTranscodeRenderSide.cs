#nullable enable
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;

namespace Xilium.CefGlue.Common.Shared.MediaTranscoding;

internal static class MediaTranscodeRenderSide
{
    public const string TokenExtraInfoKey = "MediaTranscodeToken";
    public const string AudioExtraInfoKey = "MediaTranscodeAudio";
    public const string VideoExtraInfoKey = "MediaTranscodeVideo";
    public const string FramesExtraInfoKey = "MediaTranscodeFrames";
    public const string StreamPath = "/__cefglue_media_stream";

    private static readonly ConcurrentDictionary<int, string> Scripts = new();
    private static readonly Lazy<string> PlaybackScript = new(() =>
    {
        using var stream = typeof(MediaTranscodeRenderSide).Assembly.GetManifestResourceStream("MediaPlayback.js")
            ?? throw new InvalidOperationException("Missing embedded media playback script.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    public static void OnBrowserCreated(CefBrowser browser, CefDictionaryValue? extraInfo)
    {
        var token = extraInfo?.GetString(TokenExtraInfoKey);
        if (string.IsNullOrEmpty(token)) return;

        var settings = JsonSerializer.Serialize(new
        {
            token,
            audio = extraInfo!.GetBool(AudioExtraInfoKey),
            video = extraInfo.GetBool(VideoExtraInfoKey),
            frames = extraInfo.GetBool(FramesExtraInfoKey),
            path = StreamPath
        });
        Scripts[browser.Identifier] = $"{PlaybackScript.Value}({settings});";
    }

    public static void OnBrowserDestroyed(CefBrowser browser) => Scripts.TryRemove(browser.Identifier, out _);

    public static void OnContextCreated(CefBrowser browser, CefV8Context context)
    {
        if (!Scripts.TryGetValue(browser.Identifier, out var script) || !context.Enter()) return;
        try { context.TryEval(script, "cefglue://media-playback.js", 1, out _, out _); }
        finally { context.Exit(); }
    }
}
