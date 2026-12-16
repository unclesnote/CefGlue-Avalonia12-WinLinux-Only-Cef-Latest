# CefGlue (Avalonia 12 · Windows & Linux x64)

A fork of [`Deon-Berlin/CefGlue`](https://github.com/Deon-Berlin/CefGlue) focused strictly on **Avalonia 12** on **Windows and Linux x64**.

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

Plays AAC radio and H.264 live video (HLS) that official CEF builds cannot decode. Both are off by default; set them before creating the first browser. Verified on Linux; not yet tried on a Windows PC.

```csharp
using Xilium.CefGlue.Common;
using Xilium.CefGlue.Common.MediaTranscoding;

CefRuntimeLoader.MediaTranscode.Audio.Enabled = true;                 // AAC radio
CefRuntimeLoader.MediaTranscode.Video.Enabled = true;                 // H.264 video with its sound
CefRuntimeLoader.MediaTranscode.Video.Quality = VideoQuality.Eco;     // Low, Eco, Balanced (default), High, Original
CefRuntimeLoader.MediaTranscode.Video.MaxConcurrentStreams = 2;       // default: 1
CefRuntimeLoader.MediaTranscode.Preference = MediaBackendPreference.OsCodecThenFfmpeg; // default; OsCodecOnly disables FFmpeg

// FFmpeg bundled with the app. Without this setting, only the PATH is searched.
CefRuntimeLoader.MediaTranscode.FfmpegSource = FfmpegBinarySource.FromFilePath(
    Path.Combine(AppContext.BaseDirectory, "ffmpeg", OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg"));
```

The table shows the library defaults. The Avalonia demo uses `FfmpegThenOsCodec` and looks for its bundle before searching the `PATH`.

To prepare the demo bundle, run `python3 download_ffmpeg.py` on Linux x64 or `py -3 download_ffmpeg.py` on Windows x64 with Python 3.10 or later. Build or publish the demo to copy the target platform's files into `ffmpeg/`. For your own app, copy the contents of `Resources/ffmpeg/<platform>/` into your app's `ffmpeg/` directory and set `FfmpegSource` as above. Git ignores `Resources/ffmpeg/`. [FFmpeg setup guide](download_ffmpeg.md)

| Platform | First | Fallback | Install for the first choice |
| --- | --- | --- | --- |
| Windows | Media Foundation | FFmpeg | Built in (Windows N needs the Media Feature Pack) |
| Ubuntu: radio | GStreamer | FFmpeg | `sudo apt install gstreamer1.0-tools gstreamer1.0-plugins-base gstreamer1.0-plugins-good gstreamer1.0-libav` |
| Ubuntu: video | GStreamer | FFmpeg | The above and `sudo apt install gstreamer1.0-plugins-bad` |

Restart the app after installing packages.

See the [guide (Korean)](docs/unclesnote/media-transcoding-guide.md) for setup, all options, diagrams and troubleshooting, and the [design background (Korean)](docs/unclesnote/media-transcoding-design.md).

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
| FFmpeg for the demo | None | `download_ffmpeg.py` creates the Windows or Linux x64 app bundle |
| `.gitignore` | Ignores `NuGet/output/` and `*.nupkg` | Allows packages one level under `Nuget/output/*/*.nupkg` and ignores `GPUCache/` and `DawnCache/` |

## Fork Commands

```bash
# Build all 5 NuGet packages into Nuget/output/<YYYYMMDD>_<HHMM>/
./publish.sh

# Run the Avalonia demo (choose y to rebuild an existing binary)
./run_demo.sh

# Run tests on Linux x64
dotnet test CefGlue.Tests/CefGlue.Tests.csproj -c Release -r linux-x64

# Test media playback and cleanup. Video fixtures use FFmpeg on the PATH or the bundle from download_ffmpeg.py.
dotnet test CefGlue.Tests/CefGlue.Tests.csproj -c Release -r linux-x64 --filter 'FullyQualifiedName~MediaTranscoding|FullyQualifiedName~CrashPipe'

# Run the [Explicit] live X11 + IBus Hangul E2E test on Linux
dotnet test CefGlue.Tests/CefGlue.Tests.csproj -c Release -r linux-x64 -- NUnit.Where="method == EnglishAndKoreanIBusInputWorkInBrowser"
```
