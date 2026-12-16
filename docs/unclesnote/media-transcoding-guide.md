# 오디오·비디오 트랜스코딩

공식 CEF는 특허 코덱인 **AAC와 H.264를 재생하지 못한다.** 이 기능은 페이지가 그런 라디오나 영상을 열 때만 CEF가 재생할 수 있는 형식으로 바꿔 준다. 사이트의 재생 버튼과 음량 조절은 그대로 동작한다.

[한눈에 보기](#overview) · [시작하기](#start) · [옵션](#options) · [사용 예시 1~7](#examples) · [영상 품질](#quality) · [백엔드 선택](#preference) · [FFmpeg](#ffmpeg) · [클래스 구조](#classes) · [동작 순서](#sequences) · [문제 해결](#troubleshooting) · [테스트](#tests)

<a id="overview"></a>
## 1. 한눈에 보기

```mermaid
flowchart LR
    page["페이지의 플레이어<br/>audio · video · Hls.js"]
    script["주입된 스크립트<br/>MediaPlayback.js"]
    service["요청 검사<br/>MediaTranscodeService"]
    handler["응답 스트리밍<br/>MediaTranscodeResourceHandler"]
    os["OS 코덱<br/>Windows: Media Foundation<br/>Linux: GStreamer"]
    ffmpeg["FFmpeg<br/>(마지막 수단)"]
    server[("방송 서버<br/>HLS")]

    page -->|"재생 요청"| script
    script -->|"/__cefglue_media_stream"| service
    service --> handler
    handler -->|"1순위"| os
    handler -.->|"1순위를 쓸 수 없을 때"| ffmpeg
    os & ffmpeg -->|"원본 다운로드"| server
    handler ==>|"재생 가능한 형식"| page
```

| 항목 | 내용 |
| --- | --- |
| 대상 | AAC 라디오, H.264와 AAC가 함께 든 HLS 영상(MPEG-TS) |
| 기본값 | 오디오와 비디오 모두 꺼짐. 앱에서 켜야 동작한다. |
| 변환 순서 | 기본은 OS 코덱 → FFmpeg. 첫 데이터가 나오기 전에만 다음 변환기로 넘어간다. |
| 지원하지 않는 영상 | 일반 MP4, fMP4, 암호화된 HLS와 DRM, 음성이 별도 목록인 HLS |
| 네트워크 포트 | 열지 않는다. CEF가 요청을 프로세스 안에서 처리한다. |

왜 이 방식을 골랐는지는 [코덱 문제와 설계 배경](media-transcoding-design.md)에, Windows 초기 재생 지연과 Media Foundation 소리 끊김 개선 내역은 [지연·소리 끊김 분석 및 개선](media-transcoding-latency-analysis.md)에 있다.

<a id="start"></a>
## 2. 시작하기

첫 WebView를 만들기 전에 두 줄을 실행한다.

```csharp
using Xilium.CefGlue.Common;

CefRuntimeLoader.MediaTranscode.Audio.Enabled = true; // 일반 라디오
CefRuntimeLoader.MediaTranscode.Video.Enabled = true; // 보이는 라디오
```

### Linux: GStreamer 준비

**보이는 라디오에는 `gstreamer1.0-plugins-bad`가 필요하다.** 영상과 음성을 나누는 `tsdemux`와 H.264를 해석하는 `h264parse`가 이 패키지에 들어 있다. 일반 라디오에는 필요 없으므로, 이 패키지가 없으면 라디오는 나오는데 영상만 나오지 않는다.

```bash
sudo apt install gstreamer1.0-tools gstreamer1.0-plugins-base gstreamer1.0-plugins-good \
    gstreamer1.0-plugins-bad gstreamer1.0-libav

# 빠진 요소 확인. 아무것도 출력되지 않으면 준비가 끝난 것이다.
for e in fdsrc fdsink tsdemux h264parse aacparse avdec_h264 avdec_aac audioconvert audioresample \
         opusenc queue videoconvert videoscale videorate webmmux vp8enc; do
    gst-inspect-1.0 --exists "$e" || echo "missing $e"
done
```

앱은 GStreamer 요소 목록을 처음 필요할 때 한 번만 읽는다. **패키지를 설치한 뒤에는 앱을 다시 시작한다.**

### Windows

Media Foundation이 기본으로 들어 있다. Windows N에는 미디어 기능 팩이 필요하다.

### FFmpeg(선택)

Avalonia 데모는 앱에 포함한 FFmpeg를 먼저 찾고 시스템 `PATH`도 검색한다. FFmpeg로 재생을 시작할 수 없으면 OS 코덱을 시도한다. Python 3.10 이상에서 현재 OS용 번들을 만든 뒤 데모를 빌드하거나 퍼블리시한다.

```bash
python3 download_ffmpeg.py  # Linux x64 (dpkg-deb 필요)
py -3 download_ffmpeg.py    # Windows x64 (Windows 기본 tar.exe 사용)
```

| 운영체제 | 받는 곳 | FFmpeg 라이선스 |
| --- | --- | --- |
| Windows | [gyan.dev](https://www.gyan.dev/ffmpeg/builds/)의 git `essentials` | GPLv3 |
| Linux | [BtbN](https://github.com/FFmpeg-Builds/FFmpeg-Builds)의 GPL 9.1 빌드와 Debian trixie glibc | GPLv3 |

받은 파일을 앱과 함께 배포할 때는 위 라이선스를 확인한다. 앱에 포함하는 방법은 [FFmpeg 실행 파일 선택](#ffmpeg)을 참고한다.

<a id="options"></a>
## 3. 옵션과 기본값

아래 속성은 모두 `CefRuntimeLoader.MediaTranscode`를 기준으로 한다.

| 속성 | 형식 | 기본값 | 동작 |
| --- | --- | --- | --- |
| `Audio.Enabled` | `bool` | `false` | 오디오 전용 스트림의 변환을 허용한다. |
| `Audio.Preference` | `MediaBackendPreference?` | `null` | 오디오 전용 백엔드 우선순위다. `null`이면 `Preference`를 따른다. |
| `Video.Enabled` | `bool` | `false` | 지원하는 HLS 영상과 해당 영상에 포함된 소리를 함께 변환한다. |
| `Video.Preference` | `MediaBackendPreference?` | `null` | 비디오 전용 백엔드 우선순위다. `null`이면 `Preference`를 따른다. |
| `Video.Quality` | `VideoQuality` | `Balanced` | 영상의 해상도와 FPS 상한을 정한다. WebM 출력에는 목표 비트레이트도 적용한다. |
| `Video.PreferHardwareEncoding` | `bool` | `true` | Linux GStreamer에서 하드웨어 VP9 인코딩을 우선 시도한다. |
| `Video.MaxConcurrentStreams` | `int` | `1` | 프로세스 전체에서 동시에 변환할 수 있는 영상 수를 제한한다. |
| `Preference` | `MediaBackendPreference` | `OsCodecThenFfmpeg` | 오디오와 비디오에 공통으로 적용할 백엔드 우선순위를 정한다. |
| `FfmpegSource` | `IFfmpegExecutableProvider?` | `null` | FFmpeg 실행 파일을 찾는 방법을 지정한다. 생략하면 시스템 `PATH`를 검색한다. |
| `CustomBackends` | `IReadOnlyList<IMediaTranscodeBackend>?` | `null` | 앱에서 구현한 변환기를 기본 후보에 추가한다. |
| `Enabled` | `bool`, 읽기 전용 | `false` | `Audio.Enabled`와 `Video.Enabled` 중 하나라도 켜져 있으면 `true`다. |

### 오디오와 비디오 선택

| 원하는 동작 | `Audio.Enabled` | `Video.Enabled` |
| --- | :---: | :---: |
| 브라우저 자체 재생만 사용 | `false` | `false` |
| AAC 라디오만 변환 | `true` | `false` |
| 소리가 포함된 HLS 영상만 변환 | `false` | `true` |
| 일반 라디오와 보이는 라디오 사이를 전환 | `true` | `true` |

**`Audio.Enabled = false`로 설정해도 영상의 소리는 유지된다.** `Audio.Enabled`는 별도 `<audio>` 요소에만 적용된다. `<video>`에 포함된 음성은 영상 백엔드가 처리한다.

| 변환기 | 오디오만 재생할 때 | 영상과 함께 재생할 때 |
| --- | --- | --- |
| Windows Media Foundation | WAV에 담은 16비트 PCM | NV12 영상과 16비트 PCM 음성을 `MediaStream`으로 전달 |
| Linux GStreamer | Ogg/FLAC 우선, 인코더에 따라 Ogg/Opus 또는 MP3 | WebM에 VP9 또는 VP8 영상과 Opus 128 kbps 스테레오 음성을 담아 전달 |
| FFmpeg | Ogg/FLAC | WebM에 VP8 영상과 Opus 128 kbps 스테레오 음성을 담아 전달 |

오디오 전용 설정인 `AudioTranscodeSettings`에는 현재 `Enabled`만 있다. 기본 변환기에는 오디오 코덱, 비트레이트, 채널 수를 직접 지정하는 옵션이 없다.

<a id="examples"></a>
## 4. 사용 예시

아래 예시는 **필요한 번호 하나를 골라** 적용한다. 예시 1은 기존 설정 중 오디오만 켠다. 예시 2부터는 설정 객체를 교체하므로 생략한 속성은 기본값으로 돌아간다.

| 목적 | 예시 번호 |
| --- | --- |
| AAC 라디오만 켜기 | 1 |
| 앱에 포함한 FFmpeg를 시스템 코덱 실패 시 사용하기 | 2 |
| FFmpeg를 우선 사용하고 실행 파일을 두 곳에서 찾기 | 3 |
| Windows Media Foundation 또는 Linux GStreamer만 사용하기 | 4 |
| 일반 라디오와 보이는 라디오를 전환하면서 CPU 부담 줄이기 | 5 |
| 영상에만 FFmpeg를 사용하고 동시 변환을 2개까지 허용하기 | 6 |
| Avalonia 리소스에서 FFmpeg 추출하기 | 7 |

```csharp
using System;
using System.IO;
using Xilium.CefGlue.Common;
using Xilium.CefGlue.Common.MediaTranscoding;

// 예시 1. 오디오 활성화 (기본 정책, 시스템 PATH의 FFmpeg로 폴백)
CefRuntimeLoader.MediaTranscode.Audio.Enabled = true;

// 예시 2. 오디오와 비디오 활성화, 시스템 코덱 실패 시 앱의 tools 폴더에서 FFmpeg 실행
CefRuntimeLoader.MediaTranscode = new MediaTranscodeOptions
{
    Audio = { Enabled = true },
    Video = { Enabled = true },
    Preference = MediaBackendPreference.OsCodecThenFfmpeg,
    FfmpegSource = FfmpegBinarySource.FromFilePath(
        Path.Combine(AppContext.BaseDirectory, "tools",
            OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg"))
};

// 예시 3. FFmpeg 우선, PATH에 없으면 어셈블리의 EmbeddedResource에서 추출
CefRuntimeLoader.MediaTranscode = new MediaTranscodeOptions
{
    Audio = { Enabled = true },
    Video = { Enabled = true },
    Preference = MediaBackendPreference.FfmpegThenOsCodec,
    FfmpegSource = FfmpegBinarySource.Chain(
        FfmpegBinarySource.FromSystemPath(),
        FfmpegBinarySource.FromEmbeddedResource(
            typeof(Program).Assembly,
            OperatingSystem.IsWindows() ? "MyApp.Tools.ffmpeg.exe" : "MyApp.Tools.ffmpeg"))
};

// 예시 4. 오디오와 비디오에 시스템 코덱만 허용 (Windows Media Foundation 또는 Linux GStreamer)
CefRuntimeLoader.MediaTranscode = new MediaTranscodeOptions
{
    Audio = { Enabled = true },
    Video = { Enabled = true, Quality = VideoQuality.Eco },
    Preference = MediaBackendPreference.OsCodecOnly
};

// 예시 5. 일반 라디오와 보이는 라디오 전환, CPU 부담을 줄이는 설정
CefRuntimeLoader.MediaTranscode = new MediaTranscodeOptions
{
    Audio = { Enabled = true },
    Video =
    {
        Enabled = true,
        Quality = VideoQuality.Eco,       // 최대 854×480, 15 fps
        PreferHardwareEncoding = true,    // Linux GStreamer에서 VP9 하드웨어 인코딩 우선
        MaxConcurrentStreams = 1          // 모든 WebView를 합쳐 영상 1개까지
    }
};

// 예시 6. 영상만 변환하고 영상에 포함된 소리는 유지, FFmpeg만 사용
CefRuntimeLoader.MediaTranscode = new MediaTranscodeOptions
{
    Audio = { Enabled = false },
    Video = { Enabled = true, Quality = VideoQuality.High, MaxConcurrentStreams = 2 },
    Preference = MediaBackendPreference.FfmpegOnly
};

// 예시 7. Avalonia 리소스에서 FFmpeg를 추출하고 운영체제와 버전별로 캐시
CefRuntimeLoader.MediaTranscode = new MediaTranscodeOptions
{
    Audio = { Enabled = true },
    Video = { Enabled = true },
    FfmpegSource = FfmpegBinarySource.FromStream(
        () => Avalonia.Platform.AssetLoader.Open(new Uri(OperatingSystem.IsWindows()
            ? "avares://MyApp/Assets/Tools/ffmpeg.exe"
            : "avares://MyApp/Assets/Tools/ffmpeg")),
        cacheKey: OperatingSystem.IsWindows() ? "ffmpeg-win-x64-v1" : "ffmpeg-linux-x64-v1")
};
```

예시 3의 `typeof(Program).Assembly`와 리소스 이름, 예시 7의 `avares://` 주소는 앱에 맞게 바꾼다. 예시 7에서 실행 파일을 교체하면 `cacheKey`의 버전도 바꾼다.

<a id="quality"></a>
## 5. 영상 품질과 리소스

### `Video.Quality`

| `VideoQuality` | 최대 해상도 | 최대 FPS | WebM 영상 목표 비트레이트 | 선택 기준 |
| --- | --- | ---: | ---: | --- |
| `Low` | 640×360 | 15 | 500 kbps | 작은 창 또는 저사양 장치 |
| `Eco` | 854×480 | 15 | 700 kbps | 움직임이 적은 보이는 라디오 |
| `Balanced` | 854×480 | 24 | 900 kbps | 기본값. 일반적인 영상 재생 |
| `High` | 1280×720 | 30 | 2,000 kbps | 큰 화면 또는 움직임이 많은 영상 |
| `Original` | 원본 크기 | 원본 FPS | 3,000 kbps | 크기와 FPS에 별도 상한을 두지 않을 때 |

해상도와 FPS는 상한이며 실제 출력은 입력에 따라 달라진다. 목표 비트레이트는 GStreamer와 FFmpeg가 WebM으로 인코딩할 때 적용한다. 두 경로 모두 `Original`에서도 영상을 다시 인코딩한다.

Windows Media Foundation은 영상을 다시 압축하지 않고 프레임을 전달한다. 최대 해상도와 FPS로 계산한 NV12 영상 데이터 전송량은 `Balanced`에서 초당 약 14.1 MiB, `Eco`에서 약 8.8 MiB다. 이 수치는 브라우저 내부에서 초당 전달하는 영상의 크기다. 실제 메모리 점유량은 버퍼와 디코더에 따라 달라지며 네트워크 사용량은 원본 HLS에 따라 달라진다.

CPU 부담을 줄이려면 먼저 `Balanced`에서 `Eco`로 낮춰 본다. 해상도도 낮추려면 `Low`를 선택한다. 아래는 Linux x64(Intel Core i7-8750H)에서 15초짜리 1280×720 30 fps 신호를 FFmpeg로 변환한 비용이다. CPU는 논리 코어 하나를 100%로 환산했고, 변환 프로세스만 포함한다.

| 설정 | CPU | 최대 메모리(RSS) |
| --- | ---: | ---: |
| `Low` | 16.7% | 74.5 MiB |
| `Eco` | 21.7% | 81.4 MiB |
| `Balanced` | 30.9% | 81.7 MiB |
| `High` | 58.4% | 98.1 MiB |

각 설정을 한 번씩 측정했다. 입력의 움직임과 장치에 따라 달라지므로 설정 간 상대 비교에만 쓴다.

### `Video.PreferHardwareEncoding`

- `true`이면 Linux GStreamer에서 `vavp9enc`를 먼저 시도한다. 사용할 수 없거나 출력이 시작되기 전에 실패하면 가능한 경우 소프트웨어 VP8로 전환한다.
- `false`이면 하드웨어 인코더 탐색을 생략하고 소프트웨어 VP8을 사용한다.
- Windows Media Foundation은 영상 인코더를 사용하지 않는다. FFmpeg는 두 운영체제 모두 소프트웨어 인코딩을 사용한다. 이 설정은 영상 디코딩이나 브라우저 화면 렌더링의 GPU 사용 여부를 바꾸지 않는다.

### `Video.MaxConcurrentStreams`

`1` 이상의 정수만 허용한다. `0` 또는 음수는 `ArgumentOutOfRangeException`을 발생시킨다. 영상 변환을 끄려면 `Video.Enabled = false`를 사용한다.

두 WebView에서 영상을 하나씩 동시에 변환하려면 `Video.MaxConcurrentStreams = 2`로 설정한다. 한도에 도달하면 새 요청은 기존 변환이 끝나기를 최대 750 ms 기다린다. 자리가 없으면 HTTP 503을 반환한다. 오디오 전용 스트림과 브라우저가 직접 재생하는 영상은 이 한도에 포함되지 않는다.

<a id="preference"></a>
## 6. 백엔드 선택과 자동 폴백

`Preference`는 앱 전체에 하나만 지정한다. 실제 변환기는 요청 종류와 운영체제에 따라 별도로 선택한다. 아래 표는 사용자 정의 변환기를 등록하지 않았을 때의 시도 순서다.

| `MediaBackendPreference` | Windows 오디오 | Windows 영상 | Linux 오디오 및 영상 |
| --- | --- | --- | --- |
| `OsCodecThenFfmpeg` (기본) | Media Foundation → FFmpeg | Media Foundation → FFmpeg | GStreamer → FFmpeg |
| `FfmpegThenOsCodec` | FFmpeg → Media Foundation | FFmpeg → Media Foundation | FFmpeg → GStreamer |
| `OsCodecOnly` | Media Foundation | Media Foundation | GStreamer |
| `FfmpegOnly` | FFmpeg | FFmpeg | FFmpeg |

**Windows**에서 기본 정책은 Media Foundation을 먼저 시도한다. Windows에서는 GStreamer를 사용하지 않는다.

- Windows에 MPEG-TS 리더와 H.264 및 AAC 디코더가 있고 페이지에서 `MediaStreamTrackGenerator`, `VideoFrame`, `AudioData`를 쓸 수 있어야 한다. 일반적으로 HTTPS 또는 localhost 환경에서 사용할 수 있다.
- Media Foundation 영상 경로는 입력 가로·세로가 모두 짝수이고 최대 4096×2160이어야 한다. 각 TS 세그먼트는 독립적으로 디코딩할 수 있어야 하며 크기는 16 MiB 이하다. `Original`을 선택해도 이 입력 제한은 유지된다.
- 기본 정책에서는 필요한 기능이 없거나 초기 디코딩이 실패하면 FFmpeg의 WebM 출력을 시도한다. 이때는 `ffmpeg.exe`가 필요하다.
- `OsCodecOnly`는 FFmpeg를 실행하지 않는다. 지원 조건을 충족하지 못하면 영상 재생에 실패한다. 이 설정은 [예시 4](#examples)에서 확인할 수 있다.

**Linux**에서는 영상용 GStreamer 플러그인이 부족하면 기본 정책이 해당 요청만 FFmpeg로 넘긴다. 일반 라디오는 계속 GStreamer를 사용할 수 있다.

재생이 시작된 뒤 변환기가 종료되면 플레이어에서 스트림을 새로 열어야 한다.

<a id="ffmpeg"></a>
## 7. FFmpeg 실행 파일 선택

`FfmpegSource`는 FFmpeg의 위치를 지정한다. FFmpeg를 우선 사용하려면 `Preference`도 `FfmpegThenOsCodec` 또는 `FfmpegOnly`로 설정한다.

| `FfmpegBinarySource` 메서드 | 동작 |
| --- | --- |
| `FromSystemPath()` | 앱 프로세스의 `PATH`에서 실행 파일을 찾는다. |
| `FromFilePath(filePath)` | 지정한 실행 파일을 사용한다. |
| `FromEmbeddedResource(assembly, resourceName)` | 어셈블리에 포함된 실행 파일을 추출한다. |
| `FromStream(streamFactory, cacheKey)` | 스트림에서 파일을 추출하고 키별로 캐시한다. 바이너리를 교체하면 키도 바꾼다. |
| `Chain(...)` | 지정한 순서로 공급자를 조회해 처음 찾은 파일을 사용한다. |

[사용 예시](#examples)에서 파일 경로 지정은 2번, 시스템 경로와 어셈블리 리소스 조합은 3번, Avalonia 리소스 스트림은 7번을 참고한다.

`Chain`은 실행 파일을 찾는 단계에서만 동작한다. 선택된 파일의 실행 권한이나 코덱이 부족해도 다음 파일을 다시 시도하지 않는다.

<a id="custom"></a>
## 8. 사용자 정의 변환기

`CustomBackends`에 `IMediaTranscodeBackend` 구현을 등록한다. 같은 종류(`Type`) 안에서는 사용자 구현을 내장 변환기보다 먼저 시도한다.

| 멤버 | 의미 |
| --- | --- |
| `Kind` | `Audio` 또는 `Video`. 영상에는 그 안의 음성도 포함된다. |
| `Type` | `OsCodec` 또는 `Ffmpeg`. `Preference`가 이 값으로 순서를 정한다. |
| `OutputContentType` | 응답의 MIME 형식. 예: `audio/ogg`, `video/webm` |
| `IsAvailable()` | 이 PC에서 쓸 수 있는지 확인한다. 차례가 왔을 때만 호출한다. |
| `StreamAsync(request, output, token)` | 변환한 데이터를 `output`에 순서대로 쓴다. |

- **첫 바이트를 쓰기 전에 예외를 던지면** 다음 변환기를 시도한다. 한 바이트라도 쓴 뒤에는 바꾸지 않는다.
- `output` 쓰기는 플레이어가 느리거나 일시정지하면 오래 멈출 수 있다. 정상 동작이다.
- `token`이 취소되면 바로 끝내야 한다. WebView를 닫거나 채널을 바꿀 때 취소된다.

<a id="classes"></a>
## 9. 클래스 구조

### 설정과 요청 처리

```mermaid
classDiagram
    direction LR
    class CefRuntimeLoader {
        <<static>>
        +MediaTranscode : MediaTranscodeOptions
    }
    class MediaTranscodeOptions {
        +Audio : AudioTranscodeSettings
        +Video : VideoTranscodeSettings
        +Preference : MediaBackendPreference
        +FfmpegSource : IFfmpegExecutableProvider
        +CustomBackends : IMediaTranscodeBackend[]
    }
    class CommonCefClient {
        ~Media : MediaTranscodeService
    }
    class MediaTranscodeDelegatingRequestHandler {
        변환 요청만 가로채고 나머지는 앱에 전달
    }
    class MediaTranscodeService {
        ~Token : string
        +TryCreateHandler(request)
        ~GetBackends(options, kind, windows)
        +ResetDocument()
        +Dispose()
    }
    class MediaTranscodeResourceHandler {
        -Pipe 1 MiB
        ~RunAsync(opened)
        ~ReadAvailable(destination, maxBytes)
        #Cancel()
    }
    class IMediaTranscodeBackend {
        <<interface>>
    }

    CefRuntimeLoader --> MediaTranscodeOptions
    CommonCefClient *-- MediaTranscodeService : WebView마다 1개
    CommonCefClient *-- MediaTranscodeDelegatingRequestHandler
    MediaTranscodeDelegatingRequestHandler --> MediaTranscodeService
    MediaTranscodeService ..> MediaTranscodeOptions : 요청마다 읽음
    MediaTranscodeService ..> MediaTranscodeResourceHandler : 요청마다 생성
    MediaTranscodeResourceHandler --> IMediaTranscodeBackend : 순서대로 시도
```

### 변환기

```mermaid
classDiagram
    class IMediaTranscodeBackend {
        <<interface>>
        +Kind
        +Type
        +OutputContentType
        +IsAvailable()
        +StreamAsync(request, output, token)
    }
    class WebMVideoBackend {
        <<abstract>>
        #Profile : VideoProfile
        #RunAsync(...)
    }
    class GStreamerAudioBackend { Linux · Ogg FLAC }
    class FfmpegAudioBackend { 공통 · Ogg FLAC }
    class MediaFoundationAudioBackend { Windows · WAV }
    class GStreamerVideoBackend { Linux · WebM }
    class FfmpegVideoBackend { 공통 · WebM }
    class MediaFoundationVideoBackend { Windows · NV12 + PCM }
    class HlsStreamReader {
        <<static>>
        +ReadAudioAsync()
        +ReadVideoAsync()
    }
    class MediaProcess {
        <<static>>
        +RunAsync()
    }
    class MediaFoundationReader {
        +ReadAudio()
        +ReadVideo()
    }

    IMediaTranscodeBackend <|.. GStreamerAudioBackend
    IMediaTranscodeBackend <|.. FfmpegAudioBackend
    IMediaTranscodeBackend <|.. WebMVideoBackend
    IMediaTranscodeBackend <|.. MediaFoundationAudioBackend
    IMediaTranscodeBackend <|.. MediaFoundationVideoBackend
    WebMVideoBackend <|-- GStreamerVideoBackend
    WebMVideoBackend <|-- FfmpegVideoBackend
    GStreamerAudioBackend ..> HlsStreamReader
    GStreamerAudioBackend ..> MediaProcess
    FfmpegAudioBackend ..> MediaProcess
    WebMVideoBackend ..> HlsStreamReader
    WebMVideoBackend ..> MediaProcess
    MediaFoundationAudioBackend ..> HlsStreamReader
    MediaFoundationAudioBackend ..> MediaFoundationReader
    MediaFoundationVideoBackend ..> HlsStreamReader
    MediaFoundationVideoBackend ..> MediaFoundationReader
```

### 파일별 역할

브라우저 쪽은 `CefGlue.Common/MediaTranscoding`, 페이지에 주입하는 쪽은 `CefGlue.Common.Shared/MediaTranscoding`에 있다.

| 파일 | 역할 |
| --- | --- |
| [MediaTranscodeConfiguration.cs](../../CefGlue.Common/MediaTranscoding/MediaTranscodeConfiguration.cs) | 공개 옵션과 인터페이스 |
| [FfmpegBinarySource.cs](../../CefGlue.Common/MediaTranscoding/FfmpegBinarySource.cs) | FFmpeg 실행 파일 찾기와 추출 |
| [MediaTranscodeRequestHandler.cs](../../CefGlue.Common/MediaTranscoding/MediaTranscodeRequestHandler.cs) | CEF 요청 가로채기 |
| [MediaTranscodeService.cs](../../CefGlue.Common/MediaTranscoding/MediaTranscodeService.cs) | 요청 검사, 변환기 순서 결정, WebView 단위 종료 |
| [MediaTranscodeResourceHandler.cs](../../CefGlue.Common/MediaTranscoding/MediaTranscodeResourceHandler.cs) | 폴백, 버퍼, CEF 응답 |
| [GStreamerBackends.cs](../../CefGlue.Common/MediaTranscoding/GStreamerBackends.cs) · [FfmpegBackends.cs](../../CefGlue.Common/MediaTranscoding/FfmpegBackends.cs) · [MediaFoundationBackends.cs](../../CefGlue.Common/MediaTranscoding/MediaFoundationBackends.cs) | 변환기별 오디오·영상 구현 |
| [VideoTranscodeBackend.cs](../../CefGlue.Common/MediaTranscoding/VideoTranscodeBackend.cs) | 품질 프로필, WebM 출력 공통 처리 |
| [MediaProcess.cs](../../CefGlue.Common/MediaTranscoding/MediaProcess.cs) | 외부 프로세스 실행과 확실한 종료 |
| [MediaFoundationReader.cs](../../CefGlue.Common/MediaTranscoding/MediaFoundationReader.cs) · [MediaFoundationNative.cs](../../CefGlue.Common/MediaTranscoding/MediaFoundationNative.cs) | Windows 디코더 호출 |
| [HlsStreamReader.cs](../../CefGlue.Common/MediaTranscoding/HlsStreamReader.cs) · [HlsPlaylist.cs](../../CefGlue.Common/MediaTranscoding/HlsPlaylist.cs) · [TransportStream.cs](../../CefGlue.Common/MediaTranscoding/TransportStream.cs) | HLS 다운로드, 목록 해석, TS에서 AAC 추출 |
| [MediaPlayback.js](../../CefGlue.Common.Shared/MediaTranscoding/MediaPlayback.js) · [MediaTranscodeRenderSide.cs](../../CefGlue.Common.Shared/MediaTranscoding/MediaTranscodeRenderSide.cs) | 페이지에 주입하는 스크립트와 주입 시점 |

<a id="sequences"></a>
## 10. 동작 순서

### 10.1 WebView 생성과 스크립트 주입

```mermaid
sequenceDiagram
    participant App as 앱
    participant Client as CommonCefClient
    participant Service as MediaTranscodeService
    participant Renderer as 렌더러 프로세스
    participant Page as 페이지

    App->>Client: WebView 생성
    opt 오디오나 비디오가 켜져 있음
        Client->>Service: 생성 (WebView 전용 토큰 발급)
        Service->>Renderer: 토큰, 오디오·비디오 사용 여부 전달
    end
    Renderer->>Page: 페이지 스크립트보다 먼저 MediaPlayback.js 실행
    Page->>Page: 이 CEF가 AAC·H.264를 지원하는지 확인
    Note over Page: 지원하지 않는 형식만 가로챈다.<br/>Hls.js 연결과 미디어 오류를 감시한다.
```

### 10.2 일반 라디오(Linux GStreamer)

```mermaid
sequenceDiagram
    participant Page as 페이지 audio
    participant Service as MediaTranscodeService
    participant Handler as ResourceHandler
    participant Backend as GStreamerAudioBackend
    participant Gst as gst-launch-1.0
    participant Server as 방송 서버

    Page->>Service: GET /__cefglue_media_stream (media=audio)
    Service->>Service: 토큰, URL, 켜진 종류 검사
    Service->>Handler: 시도할 변환기 목록과 함께 생성
    Handler->>Backend: IsAvailable 후 StreamAsync
    Backend->>Gst: 프로세스 시작
    loop 세그먼트마다
        Backend->>Server: 다운로드
        Server-->>Backend: AAC 또는 TS
        Backend->>Gst: AAC만 추출해 stdin으로 전달
        Gst-->>Handler: Ogg/FLAC
        Handler-->>Page: 첫 데이터가 나오면 200으로 응답 시작
    end
```

### 10.3 보이는 라디오(Linux: GStreamer, 실패하면 FFmpeg)

```mermaid
sequenceDiagram
    participant Page as 페이지 video
    participant Handler as ResourceHandler
    participant Gst as GStreamerVideoBackend
    participant FF as FfmpegVideoBackend
    participant Server as 방송 서버

    Page->>Handler: GET /__cefglue_media_stream (media=video)
    Handler->>Handler: 영상 자리 확보 (최대 750 ms 대기)
    break 자리가 없음
        Handler-->>Page: 503, 여기서 끝
    end
    Handler->>Gst: IsAvailable
    alt 필요한 플러그인이 모두 있음
        Handler->>Gst: StreamAsync
        Gst->>Server: TS 세그먼트 다운로드
        Gst-->>Handler: WebM (VP8 또는 VP9 + Opus)
    else 플러그인이 없거나 출력 전에 실패
        Handler->>FF: IsAvailable 후 StreamAsync
        FF->>Server: TS 세그먼트 다운로드
        FF-->>Handler: WebM (VP8 + Opus)
    end
    Handler-->>Page: 200 video/webm
    Page->>Page: video.src로 재생
```

### 10.4 보이는 라디오(Windows: 디코딩한 프레임 전달)

Windows에는 WebM 인코더가 없으므로 다시 압축하지 않고 프레임을 그대로 보낸다.

```mermaid
sequenceDiagram
    participant Script as MediaPlayback.js
    participant Handler as ResourceHandler
    participant MF as MediaFoundationVideoBackend
    participant Video as video 요소

    Script->>Handler: fetch (transport=auto)
    alt 첫 순서가 Media Foundation
        Handler->>MF: StreamAsync
        loop 세그먼트마다
            MF->>MF: H.264와 AAC를 NV12와 PCM으로 디코딩
            MF-->>Handler: 20바이트 헤더와 데이터
            Handler-->>Script: 200 application/x-cefglue-frames
            Script->>Video: 같은 시계에 맞춰 VideoFrame, AudioData 전달
        end
        Note over Script,Video: MediaStream을 video.srcObject에 연결
    else 첫 순서가 WebM 변환기
        Handler-->>Script: 204
        Script->>Video: video.src로 일반 재생
        opt WebM도 실패하고 프레임 변환기가 남아 있음
            Script->>Handler: fetch (transport=frames)
        end
    end
```

### 10.5 종료와 채널 전환

```mermaid
sequenceDiagram
    participant Trigger as 종료 원인
    participant Service as MediaTranscodeService
    participant Handler as ResourceHandler
    participant Backend as 변환기
    participant Process as 외부 프로세스

    alt 플레이어 종료 또는 채널 변경
        Trigger->>Handler: CEF가 요청 취소
    else 페이지 이동, 렌더러 종료
        Trigger->>Service: ResetDocument
        Service->>Handler: 이 WebView의 요청 모두 취소
    else WebView 닫기
        Trigger->>Service: Dispose
        Service->>Handler: 취소, 이후 요청도 거부
    end
    Handler->>Backend: 취소 토큰
    Backend->>Process: 강제 종료 후 끝날 때까지 대기
    Backend-->>Handler: 완료
    Handler->>Handler: 영상 자리 반납
```

다른 WebView의 재생에는 영향을 주지 않는다. 앱이 끝날 때도 남은 변환 프로세스를 모두 종료한다.

### 10.6 응답 코드와 버퍼

| 응답 | 의미 |
| ---: | --- |
| 200 | 변환기가 첫 데이터를 내보냈다. |
| 204 | Windows에서 프레임 대신 일반 URL로 재생하라는 뜻이다. 오류가 아니다. |
| 400 | 원본 URL이 없거나 HTTP(S)가 아니다. |
| 405 | GET 요청이 아니다. |
| 415 | 꺼져 있는 종류이거나 지원하지 않는 영상 URL이다. |
| 502 | 변환기가 있지만 모두 시작에 실패했다. |
| 503 | 쓸 수 있는 변환기가 없거나 동시 영상 한도에 도달했다. |

| 위치 | 한도 |
| --- | --- |
| HLS 목록 / 세그먼트 | 2 MiB / 16 MiB. 다운로드마다 30초 제한 |
| 라이브 시작 위치 | 최신에서 두 번째 세그먼트 |
| CEF로 보내는 버퍼 | 1 MiB. 가득 차면 변환기가 기다린다. |
| 변환기 무응답 | 시작 20초, 재생 중 30초 동안 출력이 없으면 종료. 일시정지로 기다리는 시간은 세지 않는다. |

<a id="troubleshooting"></a>
## 11. 문제 해결

| 증상 | 원인과 해결 |
| --- | --- |
| **라디오는 나오는데 보이는 라디오만 안 나온다** (Linux) | 대부분 `gstreamer1.0-plugins-bad`가 없는 경우다. [설치하고](#start) 앱을 다시 시작한다. |
| 패키지를 설치했는데 그대로다 | 앱을 완전히 종료했다가 다시 실행한다. 새로고침으로는 반영되지 않는다. |
| 아무것도 변환되지 않는다 | 첫 WebView를 만들기 **전에** `Audio.Enabled`와 `Video.Enabled`를 켰는지 확인한다. |
| Windows에서 `OsCodecOnly`일 때만 실패한다 | Windows 디코더나 페이지의 프레임 API(HTTPS 또는 localhost 필요)가 없다. `OsCodecThenFfmpeg`로 바꾸고 FFmpeg를 준비한다. |
| 두 번째 WebView의 영상이 503이다 | `Video.MaxConcurrentStreams`를 늘린다. 일시정지한 영상도 자리를 차지한다. |
| CPU 사용량이 높다 | `Quality`를 `Eco`나 `Low`로 낮춘다. |
| 재생 중 변환기가 끊겼다 | 자동으로 바꾸지 않는다. 플레이어에서 다시 재생한다. |

개발자 도구의 네트워크 탭에서 `__cefglue_media_stream` 요청을 찾으면 [응답 코드](#sequences)와 이유를 볼 수 있다.

페이지의 플레이어를 직접 관리한다면 끝낼 때 `hls.destroy()`를 호출한다. 미디어 요소를 직접 쓴 경우에는 `pause()`, `removeAttribute('src')`, `load()` 순으로 호출한다.

<a id="tests"></a>
## 12. 테스트와 검증

```bash
# 미디어 테스트. 없는 도구가 필요한 테스트는 건너뛴다.
dotnet test CefGlue.Tests/CefGlue.Tests.csproj -c Release -r linux-x64 --filter 'FullyQualifiedName~MediaTranscoding'

# 실제 KBS 1라디오: 일반 → 보이는 라디오 10초 → 일반 (방송 중일 때만)
CEFGLUE_LIVE_SECONDS=10 dotnet test CefGlue.Tests/CefGlue.Tests.csproj -c Release -r linux-x64 \
    --logger 'console;verbosity=detailed' -- NUnit.Where="method == LiveKbs1Radio_SwitchToVideoAndBack"

# WebView를 32번 만들고 닫으며 누수 확인
CEFGLUE_DISPOSE_ITERATIONS=32 dotnet test CefGlue.Tests/CefGlue.Tests.csproj -c Release -r linux-x64 --filter 'FullyQualifiedName~DisposingViews'
```

영상 테스트는 입력 신호를 만들 때 FFmpeg를 쓴다. 시스템 `PATH`나 `download_ffmpeg.py`로 준비한 앱 번들을 사용할 수 있다.

2026-12-16 Linux x64에서 전체 테스트를 실행한 결과다.

| 환경 | 통과 | 실패 | 건너뜀 |
| --- | ---: | ---: | ---: |
| GStreamer 영상 플러그인과 FFmpeg 있음 | 222 | 0 | 1 |
| FFmpeg만 있고 `plugins-bad` 없음 | 219 | 0 | 4 |
| 변환 도구 없음(미디어 테스트만) | 51 | 0 | 15 |

- KBS 1라디오 실방송은 GStreamer와 FFmpeg 각각 일반 라디오와 보이는 라디오를 오가며 확인했다.
- GStreamer로 실방송을 240초 재생하는 동안 5,760프레임(24 fps)이 끊김 없이 나왔다. 관리 메모리는 2.97~3.27 MiB로 일정했고, 테스트 프로세스 전체 메모리는 480 MiB에서 493 MiB로 늘었다.
- GStreamer로 75초 일시정지한 뒤 재개해도 이어서 재생됐다.

**아직 확인하지 않은 것**

- Windows 실기기 재생. 빌드와 프레임 전달 경로는 Linux에서 검증했지만 실제 Media Foundation 디코딩은 실행하지 않았다.
- Linux VP9 하드웨어 인코딩(`vavp9enc`).
- 4분을 넘는 연속 재생. FFmpeg 경로의 실방송은 5초씩만 확인했다.
