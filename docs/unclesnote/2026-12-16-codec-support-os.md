# OS 내장 코덱 + FFmpeg 폴백 기반 무손실 오디오 스트리밍 브리지 설계 및 구현

Status: implemented & verified on `main` (CEF 156.0.15 / Avalonia 12.2.0)
Date: 2026-12-16
Branch: `main`

> 배경 및 대안 비교 문서: [2026-12-16-codec-support.md](2026-12-16-codec-support.md)

## 1. 목표 및 핵심 특징

공식 CEF(`proprietary_codecs=false`)를 그대로 유지하면서 `https://k-iradio.dhal.kr/` 같은 **외부 HLS + AAC(및 직접 AAC) 웹사이트를 웹 UI 수정 없이 재생**하고, 대용량 `ffmpeg`(132–140 MB) 동봉 없이 **각 OS 내장 코덱을 우선 활용**하는 구현 명세입니다.

- **추가 배포 용량 0 바이트**: 독점 코덱 바이너리 및 외부 NuGet 패키지 **0개** 추가
- **재인코딩 음질 손실 0% + 원본 스펙 100% 보존**:
  - Linux GStreamer / FFmpeg: **무손실 `Ogg/FLAC`** (`quality=0` / `-compression_level 0`, 리샘플링 없음, 원본 채널 수·샘플레이트 그대로 유지)
  - Windows Media Foundation: 원본 `IMFMediaType`의 채널 수·샘플레이트를 그대로 읽는 **무손실 16-bit `PCM WAV`**
- **100% Lazy 초기화 + 로컬 TCP 포트 0개**:
  - 웹뷰 생성 시에는 랜덤 32바이트 `token` 문자열만 전달하며, **소켓 바인딩·백그라운드 스레드·코덱 프로브를 전혀 실행하지 않습니다.**
  - 실제로 미지원 오디오 재생 요청이 처음 들어올 때만 리졸버를 초기화하고 `CefResourceHandler`로 인메모리 직접 스트리밍합니다.
- **업스트림 체리픽 친화적 최소 침투**:
  - 부모 포크(`Deon-Berlin/CefGlue`)의 기존 C# 파일 수정량을 **6개 파일 총 `+7 / -3`줄**(UTF-8 BOM 보존, `using` 무수정)로 억제했습니다.
- **오디오(라디오) 전용 스코프 + 비디오 확장 슬롯 분리**:
  - `<audio>` 요소만 가로채며 `<video>` 요소는 건드리지 않습니다. (`MediaTranscodeKind.Video` 및 `AudioTranscodeOptions.EnableVideo`로 향후 확장 슬롯만 예약·비활성화)

---

## 2. 전체 아키텍처

```text
[CEF 렌더러 프로세스 (RenderProcessHandler.OnContextCreated)]
   │  페이지 스크립트 실행 전 동기 V8 JS 훅 주입 (AudioTranscodeRenderSide)
   │  - http(s):// 페이지:  window.location.origin + "/__cefglue_audio_stream?token=...&url=..."
   │  - data:/file: 페이지: "https://cefglue-audio.localhost/__cefglue_audio_stream?token=...&url=..."
   ▼
[CEF 브라우저 프로세스 (AudioTranscodeDelegatingRequestHandler)]
   │  네트워크 진입 전 GetResourceRequestHandler 가로채기 (상수시간 토큰 검증)
   │  첫 유효 요청 시에만 AudioTranscodeBackendResolver 1회 Lazy 초기화
   ▼
[AudioTranscodeResourceHandler (비동기 스트리밍 CefResourceHandler, TCP 포트 0개)]
   │  첫 청크 출력 전 1순위 실패 시 2순위 백엔드로 1회 자동 폴백
   │  정지·채널 변경·탭 종료 시 Cancel() → CancellationToken 즉시 취소 및 자식 프로세스 트리 종료
   ▼
[IAudioTranscodeBackend]
   ├─► WindowsMediaFoundationBackend  (Windows: HlsAudioStreamReader + OS MFT → 무손실 PCM WAV)
   ├─► LinuxGStreamerBackend          (Linux:   HlsAudioStreamReader + gst-launch-1.0 → 무손실 Ogg/FLAC)
   └─► FfmpegAudioTranscodeBackend    (공통:    IFfmpegExecutableProvider + ffmpeg → 무손실 Ogg/FLAC)
```

### 2.1 왜 로컬 TCP(`127.0.0.1:<port>`) 대신 `CefResourceHandler` 인메모리 브리지인가?

실제 **CEF 156 (Chromium 156)** 환경에서 검증한 결과, 공인 HTTPS 페이지(`https://k-iradio.dhal.kr/`)가 `http://127.0.0.1:<port>`로 미디어 요청을 보내면 다음 문제가 발생합니다:
1. **Chromium 156 Local Network Access(LNA) 보류**: 공인 출처 → 루프백(`127.0.0.1`) 요청이 권한 프롬프트 대기로 멈춰(`networkState: 2`) 로컬 서버에 패킷조차 도달하지 않음.
2. **Mixed Content 경고 및 엄격한 CSP(`media-src 'self'`) 차단**.
3. **포트 선점 문제**: `data:`/`file:` 페이지를 위해 미리 포트를 열면 Lazy 초기화가 깨짐.

이를 **동일 출처 경로(`/__cefglue_audio_stream`) + 고정 가상 호스트(`https://cefglue-audio.localhost/__cefglue_audio_stream`) + `CefResourceHandler` 직접 스트리밍**으로 해결해 **Mixed Content 0건, LNA 차단 0건, CSP `'self'` 통과, 리스닝 포트 0개, `data:`/`file:` 완벽 지원**을 동시에 달성했습니다.

### 2.2 클래스 다이어그램

```mermaid
classDiagram
    direction TB

    class AudioTranscodeOptions {
        +bool Enabled
        +AudioBackendPreference Preference
        +IFfmpegExecutableProvider FfmpegSource
        +bool EnableVideo
        +IReadOnlyList~IAudioTranscodeBackend~ CustomBackends
    }

    class AudioBackendPreference {
        <<enumeration>>
        OsCodecThenFfmpeg
        OsCodecOnly
        FfmpegThenOsCodec
        FfmpegOnly
    }

    class AudioBackendPlatform {
        <<enumeration>>
        Any
        Windows
        Linux
    }

    class MediaTranscodeKind {
        <<enumeration>>
        Audio
        Video
    }

    class AudioTranscodeRequest {
        +Uri SourceUrl
        +IReadOnlyDictionary~string,string~ Headers
        +string RequestedCodecHint
        +MediaTranscodeKind MediaKind
    }

    class IFfmpegExecutableProvider {
        <<interface>>
        +ResolveExecutablePath() string
    }

    class FfmpegBinarySource {
        <<static>>
        +FromFilePath(string filePath) IFfmpegExecutableProvider
        +FromEmbeddedResource(Assembly assembly, string resourceName, string extractionDirectory) IFfmpegExecutableProvider
        +FromStream(Func~Stream~ streamFactory, string cacheKey, string extractionDirectory) IFfmpegExecutableProvider
        +FromSystemPath() IFfmpegExecutableProvider
        +Chain(IFfmpegExecutableProvider[] providers) IFfmpegExecutableProvider
    }

    class IAudioTranscodeBackend {
        <<interface>>
        +string Id
        +AudioBackendPlatform Platform
        +string OutputContentType
        +IsAvailable() bool
        +CanHandle(AudioTranscodeRequest request) bool
        +StreamAsync(AudioTranscodeRequest request, Stream output, CancellationToken ct) Task
    }

    class IAudioTranscodeBackendResolver {
        <<interface>>
        +Resolve(AudioTranscodeRequest request) IAudioTranscodeBackend
        +ResolveCandidates(AudioTranscodeRequest request) IReadOnlyList~IAudioTranscodeBackend~
    }

    class AudioTranscodeBackendResolver {
        +Resolve(AudioTranscodeRequest request) IAudioTranscodeBackend
        +ResolveCandidates(AudioTranscodeRequest request) IReadOnlyList~IAudioTranscodeBackend~
    }

    class WindowsMediaFoundationBackend {
        +string Id
        +AudioBackendPlatform Platform
        +string OutputContentType
        +IsAvailable() bool
        +CanHandle(AudioTranscodeRequest request) bool
        +StreamAsync(AudioTranscodeRequest request, Stream output, CancellationToken ct) Task
    }

    class LinuxGStreamerBackend {
        +string Id
        +AudioBackendPlatform Platform
        +string OutputContentType
        +IsAvailable() bool
        +CanHandle(AudioTranscodeRequest request) bool
        +StreamAsync(AudioTranscodeRequest request, Stream output, CancellationToken ct) Task
    }

    class FfmpegAudioTranscodeBackend {
        +string Id
        +AudioBackendPlatform Platform
        +string OutputContentType
        +IsAvailable() bool
        +CanHandle(AudioTranscodeRequest request, Stream output, CancellationToken ct) bool
        +StreamAsync(AudioTranscodeRequest request, Stream output, CancellationToken ct) Task
    }

    class HlsAudioStreamReader {
        +StreamAudioBytesAsync(AudioTranscodeRequest request, Func onAudioChunk, CancellationToken ct) Task
    }

    class AudioTranscodeProcessHelper {
        <<static>>
        +CanHandleHttpAudio(AudioTranscodeRequest request) bool
        +FindExecutableInPath(string executableName) string
        +PumpStdoutAsync(Stream stdout, Stream output, CancellationToken ct) Task
        +DrainStderrAsync(StreamReader stderr) Task
        +TryKillProcess(Process process) void
    }

    class AudioTranscodeService {
        <<static>>
        +ConfigureBrowserExtraInfo(CefDictionaryValue extraInfo) void
        +GetRequestHandler(ICefBrowserHost owner) CefRequestHandler
        +TryGetActiveToken(out string token) bool
        +TryCreateResourceHandler(CefRequest request, out CefResourceHandler handler) bool
        +CreateResolver(AudioTranscodeOptions options) IAudioTranscodeBackendResolver
        +Shutdown() void
    }

    class AudioTranscodeDelegatingRequestHandler {
        #GetResourceRequestHandler(...) CefResourceRequestHandler
    }

    class AudioTranscodeResourceRequestHandler {
        #GetResourceHandler(...) CefResourceHandler
    }

    class AudioTranscodeResourceHandler {
        #Open(CefRequest request, out bool handleRequest, CefCallback callback) bool
        #GetResponseHeaders(CefResponse response, out long responseLength, out string redirectUrl) void
        #ReadResponse(Stream response, int bytesToRead, out int bytesRead, CefCallback callback) bool
        #Cancel() void
    }

    class AudioTranscodeRenderSide {
        <<static>>
        +OnBrowserCreated(CefBrowser browser, CefDictionaryValue extraInfo) void
        +OnContextCreated(CefBrowser browser, CefV8Context context) void
        +BuildHookScript(string token) string
    }

    AudioTranscodeOptions --> AudioBackendPreference
    AudioTranscodeOptions o-- IFfmpegExecutableProvider
    AudioTranscodeOptions o-- IAudioTranscodeBackend
    AudioTranscodeRequest --> MediaTranscodeKind
    IAudioTranscodeBackend --> AudioBackendPlatform
    IAudioTranscodeBackend ..> AudioTranscodeRequest

    FfmpegBinarySource ..> IFfmpegExecutableProvider : creates
    FfmpegBinarySource ..> AudioTranscodeProcessHelper : uses

    IAudioTranscodeBackendResolver <|.. AudioTranscodeBackendResolver
    AudioTranscodeBackendResolver o-- IAudioTranscodeBackend

    IAudioTranscodeBackend <|.. WindowsMediaFoundationBackend
    IAudioTranscodeBackend <|.. LinuxGStreamerBackend
    IAudioTranscodeBackend <|.. FfmpegAudioTranscodeBackend

    WindowsMediaFoundationBackend --> HlsAudioStreamReader
    LinuxGStreamerBackend --> HlsAudioStreamReader
    FfmpegAudioTranscodeBackend --> IFfmpegExecutableProvider

    WindowsMediaFoundationBackend ..> AudioTranscodeProcessHelper : uses
    LinuxGStreamerBackend ..> AudioTranscodeProcessHelper : uses
    FfmpegAudioTranscodeBackend ..> AudioTranscodeProcessHelper : uses

    AudioTranscodeService --> AudioTranscodeOptions : reads global config
    AudioTranscodeService --> IAudioTranscodeBackendResolver : lazy init
    AudioTranscodeService ..> AudioTranscodeDelegatingRequestHandler : provides
    AudioTranscodeService ..> AudioTranscodeResourceHandler : creates
    AudioTranscodeService ..> AudioTranscodeRenderSide : shares token key

    AudioTranscodeDelegatingRequestHandler ..> AudioTranscodeService : intercepts stream path
    AudioTranscodeDelegatingRequestHandler ..> AudioTranscodeResourceRequestHandler : returns
    AudioTranscodeResourceRequestHandler --> AudioTranscodeResourceHandler
    AudioTranscodeResourceHandler --> IAudioTranscodeBackendResolver
    AudioTranscodeResourceHandler --> AudioTranscodeRequest
```

---

## 3. 공개 API 및 글로벌 초기화 설정

`AudioTranscodeOptions`와 `FfmpegSource`는 웹뷰별 설정이 아니라 **프로세스 전역 1회 설정**(`CefRuntimeLoader.AudioTranscode`)입니다. 앱 내에서 여러 웹뷰를 띄워 동시에 각각 다른 라디오를 재생해도 요청마다 독립된 `AudioTranscodeResourceHandler`와 백엔드 인스턴스/프로세스로 병렬 스트리밍됩니다.

### 3.1 공개 타입 (`Xilium.CefGlue.Common.AudioTranscoding`)

```csharp
public enum AudioBackendPlatform { Any, Windows, Linux }

public enum AudioBackendPreference
{
    OsCodecThenFfmpeg, // 기본값: OS 내장 코덱 우선 → 불가/실패 시 FFmpeg 폴백
    OsCodecOnly,       // OS 내장 코덱만 사용 (FFmpeg 비활성화)
    FfmpegThenOsCodec, // FFmpeg 우선 → 불가/실패 시 OS 내장 코덱 폴백
    FfmpegOnly         // FFmpeg만 사용 (OS 내장 코덱 미사용)
}

public enum MediaTranscodeKind
{
    Audio, // 지원됨 (라디오 / 오디오 스트림)
    Video  // 향후 확장용 예약 슬롯 (현재 비활성화)
}

public sealed class AudioTranscodeOptions
{
    public bool Enabled { get; set; } = false;
    public AudioBackendPreference Preference { get; set; } = AudioBackendPreference.OsCodecThenFfmpeg;
    public IFfmpegExecutableProvider? FfmpegSource { get; set; } // 미지정 시 FromSystemPath()
    public bool EnableVideo { get; set; } = false;               // 예약 슬롯 (현재 비활성화)
    public IReadOnlyList<IAudioTranscodeBackend>? CustomBackends { get; set; }
}
```

### 3.2 백엔드 선택 및 폴백 매트릭스

| OS | `OsCodecThenFfmpeg` (기본) | `OsCodecOnly` | `FfmpegThenOsCodec` | `FfmpegOnly` |
| --- | --- | --- | --- | --- |
| **Windows** | `Media Foundation` → `FFmpeg` | `Media Foundation` | `FFmpeg` → `Media Foundation` | `FFmpeg` |
| **Ubuntu / Linux** | `GStreamer` → `FFmpeg` | `GStreamer` | `FFmpeg` → `GStreamer` | `FFmpeg` |

### 3.3 소비자 앱 초기화 예시

```csharp
// 예시 1: 가장 간단한 활성화 (OS 내장 코덱 우선, 없으면 시스템 PATH의 ffmpeg 폴백)
CefRuntimeLoader.AudioTranscode.Enabled = true;

// 예시 2: OS 내장 코덱 우선, 없으면 앱이 지정한 파일/리소스 ffmpeg로 폴백
CefRuntimeLoader.AudioTranscode = new AudioTranscodeOptions
{
    Enabled = true,
    Preference = AudioBackendPreference.OsCodecThenFfmpeg,
    FfmpegSource = FfmpegBinarySource.FromFilePath(
        Path.Combine(AppContext.BaseDirectory, "tools", OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg"))
};

// 예시 3: 어셈블리 EmbeddedResource 또는 Avalonia AssetLoader 스트림에서 1회 추출·캐시
CefRuntimeLoader.AudioTranscode = new AudioTranscodeOptions
{
    Enabled = true,
    Preference = AudioBackendPreference.FfmpegThenOsCodec,
    FfmpegSource = FfmpegBinarySource.Chain(
        FfmpegBinarySource.FromSystemPath(),
        FfmpegBinarySource.FromEmbeddedResource(
            typeof(Program).Assembly,
            OperatingSystem.IsWindows() ? "MyApp.Tools.ffmpeg.exe" : "MyApp.Tools.ffmpeg"))
};

// 예시 4: FFmpeg 완전 비활성화 정책 (OS 내장 코덱만 허용)
CefRuntimeLoader.AudioTranscode = new AudioTranscodeOptions
{
    Enabled = true,
    Preference = AudioBackendPreference.OsCodecOnly
};
```

---

## 4. 플랫폼별 백엔드 구현 상세

### 4.1 공통 순수 C# HLS / ID3v2 / MPEG-TS 리더 (`HlsAudioStreamReader`)
Windows(`Media Foundation`)와 Linux(`GStreamer`) 백엔드가 공통으로 사용합니다.
- **마스터 플레이리스트(`#EXT-X-STREAM-INF` / `#EXT-X-MEDIA:TYPE=AUDIO`)**: 오디오 전용 트랙을 최우선 선택하고, 없으면 최저 대역폭 변형을 자동 추적(최대 3단계).
- **라이브 & VOD 미디어 플레이리스트**: 라이브 스트림은 지연 최소화를 위해 최신 2개 세그먼트부터 시작하고 `#EXT-X-MEDIA-SEQUENCE`로 중복을 제거하며, `#EXT-X-ENDLIST`가 있는 VOD는 처음부터 끝까지 전달 후 정상 종료.
- **ID3v2 타임스탬프 헤더 제거**: RFC 8216 HLS `.aac` 세그먼트(KBS 1라디오 등 실측 확인) 앞단의 `ID3` 태그(synchsafe 길이 + 선택적 footer)를 제거해 순수 ADTS 프레임을 추출.
- **순수 C# 188바이트 MPEG-TS 디먹서**: `.ts` 세그먼트에서 PAT(`0x0000`) → PMT → AAC/MPEG 오디오 PID(`0x0F`, `0x11`, `0x03`, `0x04` 및 PES `0xC0..0xDF` 폴백)를 찾아 TS 헤더·Adaptation Field·PES 헤더를 벗겨내고 순수 ADTS 오디오만 추출.

### 4.2 Linux (`LinuxGStreamerBackend`)
- **특징**: 기본 Ubuntu Desktop(24.04 실측)에는 `gstreamer1.0-plugins-bad`(`tsdemux`)가 기본 설치되어 있지 않고 `hlsdemux2`가 raw `.aac` 세그먼트에서 오류를 내는 문제가 있습니다. `HlsAudioStreamReader`가 정제한 ADTS 바이트를 `fdsrc fd=0`으로 주입함으로써 **추가 패키지 설치 없이 기본 Ubuntu GStreamer만으로 `.aac` HLS·`.ts` HLS·직접 `.aac` 스트림을 모두 재생**합니다.
- **실행 파이프라인 (1순위 무손실 Ogg/FLAC)**:
  ```bash
  gst-launch-1.0 -q fdsrc fd=0 ! aacparse ! avdec_aac ! audioconvert ! \
    flacenc quality=0 ! oggmux max-delay=100000000 max-page-delay=100000000 ! fdsink fd=1
  ```
  - `audioresample`을 거치지 않아 원본 샘플레이트(예: 44.1 kHz)와 채널 수(1ch/2ch)가 `FLAC STREAMINFO`에 비트 단위로 그대로 유지됩니다.
  - `flacenc`가 없는 환경에서는 `opusenc` (`audio/ogg`) → `lamemp3enc` (`audio/mpeg`) 순으로 자동 폴백합니다.

### 4.3 Windows (`WindowsMediaFoundationBackend`)
- **특징**: 외부 NuGet 패키지(`NAudio`, `Concentus` 등)를 1개도 추가하지 않고 Windows 10/11 기본 내장 `mfplat.dll` / `mfreadwrite.dll` COM 인터페이스를 직접 호출합니다. (유럽판 `Windows N` 등 미지원 환경에서는 `MFTEnumEx` 프로브가 `false`를 반환해 FFmpeg로 자동 폴백)
- **처리 흐름**:
  - `HlsAudioStreamReader`가 추출한 ADTS 세그먼트를 인메모리 `IStream` → `MFCreateMFByteStreamOnStream`(`MF_BYTESTREAM_CONTENT_TYPE = "audio/aac"`) → `MFCreateSourceReaderFromByteStream`에 전달.
  - 첫 세그먼트의 `GetNativeMediaType` / `GetCurrentMediaType`에서 **원본 샘플레이트와 원본 채널 수**를 그대로 읽어 16-bit PCM으로 디코딩하고, 44바이트 스트리밍 RIFF/WAVE 헤더(`0xFFFFFFFF`)와 함께 `audio/wav`로 전달합니다.

### 4.4 공통 FFmpeg (`FfmpegAudioTranscodeBackend`)
- `IFfmpegExecutableProvider`로 해석된 실행 파일에 `ArgumentList`로 안전하게 인자를 전달하고, 전달 헤더(`User-Agent`, `Referer`, `Origin`, `Cookie`)에서 `\r`/`\n`/`\0`을 제거해 헤더 인젝션을 방지합니다.
- `-vn -c:a flac -compression_level 0 -page_duration 100000 -flush_packets 1 -f ogg pipe:1`로 무손실 Ogg/FLAC을 실시간 출력합니다.

---

## 5. 파일 구성 및 업스트림 체리픽 최소화 현황

### 5.1 기존 업스트림 파일 변경 (`+7 / -3`줄, UTF-8 BOM 보존, `using` 무수정)

| 파일 | 변경 내용 |
| --- | --- |
| `CefGlue.Common/CefRuntimeLoader.cs` | `partial` 키워드 1단어 추가 |
| `CefGlue.Common/Handlers/Handlers.cs` | `RequestHandler`에 `partial` 키워드 1단어 추가 |
| `CefGlue.Common/CommonBrowserAdapter.cs` | `AudioTranscoding.AudioTranscodeService.ConfigureBrowserExtraInfo(extraInfo);` 1줄 |
| `CefGlue.Common/CommonCefClient.cs` | `return AudioTranscoding.AudioTranscodeService.GetRequestHandler(_owner);` 1줄 교체 |
| `CefGlue.BrowserProcess.Core/Handlers/RenderProcessHandler.cs` | `OnBrowserCreated` / `OnContextCreated` 위임 호출 총 2줄 |
| `CefGlue.Demo.Avalonia/Program.cs` | `CefRuntimeLoader.AudioTranscode.Enabled = true;` 1줄 |

### 5.2 신규 추가 파일 (프로덕션 7개 + 테스트 2개)

| 파일 | 역할 |
| --- | --- |
| `CefGlue.Common/AudioTranscoding/AudioTranscodeConfiguration.cs` | 공개 옵션/인터페이스, `CefRuntimeLoader.AudioTranscode` partial, `FfmpegBinarySource`, `AudioTranscodeBackendResolver`, 공통 프로세스 유틸 |
| `CefGlue.Common/AudioTranscoding/HlsAudioStreamReader.cs` | 순수 C# HLS / ID3v2 / 188B MPEG-TS 오디오 추출기 |
| `CefGlue.Common/AudioTranscoding/WindowsMediaFoundationBackend.cs` | Windows Media Foundation COM 무손실 PCM WAV 백엔드 |
| `CefGlue.Common/AudioTranscoding/LinuxGStreamerBackend.cs` | Linux 시스템 GStreamer 무손실 Ogg/FLAC 백엔드 (Opus/MP3 자동 폴백) |
| `CefGlue.Common/AudioTranscoding/FfmpegAudioTranscodeBackend.cs` | Windows / Linux 공통 FFmpeg 무손실 Ogg/FLAC 백엔드 |
| `CefGlue.Common/AudioTranscoding/AudioTranscodeCefBridge.cs` | Lazy `AudioTranscodeService`, `AudioTranscodeResourceHandler`, `RequestHandler` partial 위임 |
| `CefGlue.Common.Shared/AudioTranscoding/AudioTranscodeRenderSide.cs` | 렌더러 V8 훅 관리 및 `<audio>` 전용 JS 스크립트 빌더 |
| `CefGlue.Tests/AudioTranscoding/AudioTranscodeUnitTests.cs` | 리졸버·`FfmpegBinarySource`·HLS/ID3/TS·CEF 브리지 보안/폴백/취소 단위 테스트 |
| `CefGlue.Tests/AudioTranscoding/AudioTranscodeIntegrationTests.cs` | GStreamer/FFmpeg 실백엔드·FLAC `STREAMINFO` 무손실 검증·실제 CEF 156 브라우저 통합 및 `k-iradio.dhal.kr` KBS 1라디오 E2E 테스트 |

---

## 6. 알려진 현실적 한계 및 검증 현황

### 6.1 현실적 한계
1. **번들 내부 비공개 `hls.js`**: `window.Hls`를 전역에 노출하는 사이트(`k-iradio.dhal.kr` 등)는 자동 가로채기가 동작하지만, ES Module 번들 클로저 내부에만 `hls.js`를 감춘 SPA는 `window.Hls` 훅에 잡히지 않습니다. (직접 `<audio src="*.aac">` 재생 실패 폴백은 별도 동작)
2. **Service Worker 간섭 가능성**: 동일 출처 `/__cefglue_audio_stream` 경로는 사이트에 모든 경로를 가로채는 Service Worker가 있을 경우 영향을 받을 수 있습니다.
3. **`HttpOnly` 세션 쿠키 필수 스트림 및 DRM**: 공개 라디오 CDN(URL 서명 토큰 방식)은 즉시 동작하지만, 브라우저 `HttpOnly` 로그인 쿠키가 필수인 폐쇄형 스트림은 CEF 쿠키 저장소 연동이 추가로 필요하며, Widevine 등 DRM 암호화 스트림은 대상이 아닙니다.
4. **Windows 실기 검증**: Ubuntu 24.04 + CEF 156 환경에서 GStreamer/FFmpeg 및 실시간 KBS 1라디오 E2E 검증을 완료했으며, `WindowsMediaFoundationBackend`는 Windows 10/11 실기에서 추가 런타임 확인이 권장됩니다.

### 6.2 테스트 검증 결과
- `AudioTranscoding` 자동화 테스트 **34/34 통과** (Lazy 초기화, 44.1 kHz / 1ch 모노 FLAC `STREAMINFO` 무손실 검증, `loadSource`↔`attachMedia` 양방향 호출 순서, `<video>` 미간섭, 직접 `<audio>` AAC 폴백, `data:` 페이지 가상 호스트 재생, 1순위 실패→2순위 폴백, `Cancel()` 즉시 종료 포함)
- `[Explicit]` 실시간 `https://k-iradio.dhal.kr/` KBS 1라디오 CEF 156 E2E 테스트 **1/1 통과** (`readyState: 4`, 콘솔 경고 0건)
- 전체 `CefGlue.Tests` **189/189 통과**
