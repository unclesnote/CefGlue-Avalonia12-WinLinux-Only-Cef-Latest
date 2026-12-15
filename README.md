# CefGlue (Avalonia 12 · Windows & Linux x64)

A fork of [`Deon-Berlin/CefGlue`](https://github.com/Deon-Berlin/CefGlue) focused strictly on **Avalonia 12** on **Windows and Linux x64**.

## Optional AAC and HLS video playback

**[Setup, options, diagrams and troubleshooting (Korean)](docs/unclesnote/media-transcoding-guide.md)** · [C# examples 1–7](docs/unclesnote/media-transcoding-guide.md#examples) · [Design background (Korean)](docs/unclesnote/media-transcoding-design.md)

Both switches default to **off** in the library. The demo enables both. Set these options before creating the first browser. For audio only, leave `Video.Enabled` off.

```csharp
using Xilium.CefGlue.Common;

CefRuntimeLoader.MediaTranscode.Audio.Enabled = true;
CefRuntimeLoader.MediaTranscode.Video.Enabled = true;
```

Open the page normally. For example, at [k-iradio](https://k-iradio.dhal.kr/) select **KBS 1라디오**, then **보이는 라디오** during a video broadcast. Playback uses the page's audio and video controls.

| Platform | AAC audio | H.264 + AAC HLS video |
| --- | --- | --- |
| Windows x64 | Media Foundation → FFmpeg | Media Foundation → FFmpeg |
| Linux x64 | GStreamer → FFmpeg | GStreamer → FFmpeg |

**Windows** uses Media Foundation for both audio and video. For HLS video, it decodes H.264 and AAC into NV12 and PCM and sends them to the page as a live `MediaStream`. This requires a supported MPEG-TS source and decoders on Windows and the frame APIs in CEF (normally HTTPS or localhost). If unavailable, the default policy falls back to FFmpeg for WebM. `OsCodecOnly` disables this fallback. Windows never probes or launches GStreamer.

**Linux** tries GStreamer first under the default `OsCodecThenFfmpeg` policy. Video needs `gstreamer1.0-plugins-bad` (`sudo apt install gstreamer1.0-plugins-bad`, then restart the app). Missing plugins trigger automatic FFmpeg fallback for the affected stream. Audio and video can use different backends. Switching backends is possible only before the response starts.

FFmpeg is a separate executable. Install it on Ubuntu with `sudo apt install ffmpeg`, put `ffmpeg.exe` on the Windows app's `PATH`, or [configure an app-local executable](docs/unclesnote/media-transcoding-guide.md#ffmpeg). For the Avalonia demo, `./download_ffmpeg.sh` (Linux x64) or `download_ffmpeg.bat` (Windows x64) saves a local copy to the repository root, and the next demo build picks it up. Run the demo with `./run_demo.sh`.

Video targets unencrypted HTTP(S) `.m3u8` or `.m3u` playlists with H.264 and AAC together in MPEG-TS segments. Direct MP4, fragmented MP4, separate audio playlists and DRM are outside this path. The default `Balanced` profile caps output at 854×480 and 24 fps, with one video transcode across all views. Use `VideoQuality.Eco` for 15 fps at the same size. See [all options and defaults](docs/unclesnote/media-transcoding-guide.md#options).

## Direction & Upstream Dependency

- **Target scope**: .NET 10 + Avalonia 12 on **Windows x64** and **Linux x64** only. macOS, WPF, and ARM64 are out of scope (upstream code is left untouched in the tree to avoid merge conflicts).
- **Parent dependency**: CEF upgrades and the `cef.runtime.win-x64` / `cef.runtime.linux-x64` NuGet packages come from the parent fork [`Deon-Berlin/CefGlue`](https://github.com/Deon-Berlin/CefGlue). Future CEF updates will be tracked by cherry-picking from the parent fork.

## Differences from Parent (`Deon-Berlin/CefGlue`)

Baseline: `Deon-Berlin/CefGlue` `main` (`f183183`, CEF 158.0.7).

### Framework & Scope

| Area | Parent (`Deon-Berlin/CefGlue`) | This Fork |
| --- | --- | --- |
| Avalonia | 11.3.17 | **12.2.0** (Avalonia 12 API migration + Wayland/X11 fixes from `OutSystems/CefGlue#249`: pointer-capture `PointerExited` guard and null-safe `VisibilityChanged` on detach) |
| Dependencies | `ReactiveUI.Avalonia`, `System.Reactive.Linq`, `Avalonia.Diagnostics`, unused `System.Runtime.Loader` | Removed; replaced with `System.Threading.Timer` + `Dispatcher.UIThread.Post` and `Avalonia.Reactive.AnonymousObserver` (`AvaloniaUI.DiagnosticsSupport` in demo only) |
| Runtime packages in `CefGlue.Next.Common` | Windows, macOS, Linux (x64 & ARM64 — 6 packages) | **Windows & Linux x64 only** (`CefGlue.WinLinuxOnly.targets` removes `cef.runtime.osx-*` and `*-arm64`) |
| WPF | Supported | Not targeted |
| AAC radio and H.264 live video (HLS) | Does not play | **Plays** when enabled ([API](#cefruntimeloadermediatranscode)) |

### Added Public API

#### `CefRuntimeLoader.MediaTranscode`

Plays AAC radio and H.264 live video (HLS) that official CEF builds cannot decode. Both are off by default. Verified on Linux; not yet tried on a Windows PC.

```csharp
CefRuntimeLoader.MediaTranscode.Audio.Enabled = true;                 // AAC radio
CefRuntimeLoader.MediaTranscode.Video.Enabled = true;                 // H.264 video with its sound
CefRuntimeLoader.MediaTranscode.Video.Quality = VideoQuality.Eco;     // Low, Eco, Balanced (default), High, Original
CefRuntimeLoader.MediaTranscode.Video.MaxConcurrentStreams = 2;       // default: 1
CefRuntimeLoader.MediaTranscode.Preference = MediaBackendPreference.OsCodecOnly; // default: OS codecs, then FFmpeg
```

`FfmpegSource` sets where FFmpeg comes from, and `CustomBackends` adds your own converter. See [all options](docs/unclesnote/media-transcoding-guide.md#options).

#### `RuntimeStyle` ([`2c29c63`](https://github.com/unclesnote/CefGlue-Avalonia12-WinLinux-Only-Cef-Latest/commit/2c29c63))

```csharp
// App-wide default (default: CefRuntimeStyle.Default)
AvaloniaCefBrowser.DefaultRuntimeStyle = CefRuntimeStyle.Alloy;

// Or per-instance
var browser = new AvaloniaCefBrowser { RuntimeStyle = CefRuntimeStyle.Alloy };
```

### Linux Behaviour (Linux-only; Windows unchanged)

All items below apply **only on Linux**. **Windows** keeps upstream behaviour unchanged (`MultiThreadedMessageLoop = true`, native Windows IME, no polling timer, no signal/HarfBuzz workarounds).

| Area | Windows | Linux (This Fork) |
| --- | --- | --- |
| CEF message loop | `MultiThreadedMessageLoop = true` (separate CEF thread, event-driven) | **Avalonia UI thread** (`MultiThreadedMessageLoop = false`, `ExternalMessagePump = false`), 60 Hz default timer (`CEFGLUE_MESSAGE_PUMP_INTERVAL_MS` overrides) |
| IME (e.g. Korean) | Native Windows IME (no extra handling needed) | **`LinuxImeEnvironment`** detects IBus / Fcitx / Fcitx5 and populates missing `GTK_IM_MODULE`, `XMODIFIERS`, and `IBUS_ENABLE_SYNC_MODE=1` via managed + native `libc setenv()` before CEF initializes (IBus verified end-to-end; Fcitx/Fcitx5 configured, live session unverified) |
| Signal handlers | Standard Windows SEH | **`LinuxSignalHandlerScope`** saves and restores POSIX signal handlers across `CefRuntime.Initialize()` (no-op on Windows) |
| HarfBuzz symbol clash | Not applicable | **`LinuxNativeLibraryLoader`** preloads `libHarfBuzzSharp.so` with `RTLD_NOW` and `RTLD_GLOBAL` |
| CEF resources (`icudtl.dat`, `*.pak`, `locales/`) | Already flat next to `libcef.dll` | **`FlattenLinuxCefResources`** in `CefGlue.Common.targets` copies `Resources/` next to `libcef.so` on Linux builds |

### Bug Fixes & Tests

| Area | Parent (`Deon-Berlin/CefGlue`) | This Fork |
| --- | --- | --- |
| Native object unregistration | Stale/orphaned bound queries on `UnregisterJavascriptObject` | Fixed (`OutSystems/CefGlue` `#253`, `#255`) in `JavascriptToNativeDispatcherRenderSide` + `NativeObjectUnregistrationTests` |
| Timezone & invalid URL tests | Local `DateTime` comparisons and `http://0.0.0.0` | UTC-aligned comparisons and `http://invalidurl` (`OutSystems/CefGlue#249`) |
| Closing a browser during creation or a crash report | Can stay in memory | Released |
| Media tests | None | Radio and video playback in a real browser, `[Explicit]` live KBS radio test |
| Linux tests | None | `LinuxImeEnvironmentTests` (10 unit tests), `LinuxSignalHandlerTests`, `[Explicit]` live X11 + IBus Hangul E2E test (`LinuxIBusEndToEndTests`) |

### Packaging & Tooling

| Area | Parent (`Deon-Berlin/CefGlue`) | This Fork |
| --- | --- | --- |
| Local NuGet build | CI publish to NuGet.org | `./publish.sh` cleans root `Nuget/output/*.nupkg`, packs all 5 `CefGlue.Next.*` packages into `Nuget/output/<YYYYMMDD>_<HHMM>/`, and writes `head.txt` (HEAD commit and all commits since the previous build) |
| Demo & IDE workflow | Single-browser demo | `./run_demo.sh` (Win/Linux x64), `.vscode/` (`tasks.json`, `launch.json`, `settings.json`), and Main (Reddit) / Google / Amazon multi-webview `IsVisible` switcher in `CefGlue.Demo.Avalonia` |
| FFmpeg for the demo | None | `./download_ffmpeg.sh` (Linux) and `download_ffmpeg.bat` (Windows) |
| `.gitignore` | Ignores `NuGet/output/` and `*.nupkg` | Allows packages one level under `Nuget/output/*/*.nupkg` and ignores `GPUCache/` and `DawnCache/` |

## Fork Commands

```bash
# Build all 5 NuGet packages into Nuget/output/<YYYYMMDD>_<HHMM>/
./publish.sh

# Run the Avalonia demo (choose y to rebuild an existing binary)
./run_demo.sh

# Run tests on Linux x64
dotnet test CefGlue.Tests/CefGlue.Tests.csproj -c Release -r linux-x64

# Test media playback and cleanup. Video fixtures need FFmpeg on the PATH or at the repository root (./download_ffmpeg.sh).
dotnet test CefGlue.Tests/CefGlue.Tests.csproj -c Release -r linux-x64 --filter 'FullyQualifiedName~MediaTranscoding|FullyQualifiedName~CrashPipe'

# Run the [Explicit] live X11 + IBus Hangul E2E test on Linux
dotnet test CefGlue.Tests/CefGlue.Tests.csproj -c Release -r linux-x64 -- NUnit.Where="method == EnglishAndKoreanIBusInputWorkInBrowser"
```
