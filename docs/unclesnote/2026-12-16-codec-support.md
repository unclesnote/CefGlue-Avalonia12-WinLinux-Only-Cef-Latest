# CEF 코덱 지원 정리 (AAC / H.264 재생 및 우회 방안)

Status: implemented on `main` (Option 2-2 OS-native + FFmpeg fallback, audio-only)
Date: 2026-12-16
Branch: `main`

> OS 내장 코덱 우선 + FFmpeg 폴백 최종 구현 상세 문서: [2026-12-16-codec-support-os.md](2026-12-16-codec-support-os.md)

## 1. 배경: 왜 YouTube는 재생되고 KBS 라디오(AAC)는 안 되는가?

이 레포가 참조하는 `cef.runtime.*` 패키지는 Spotify CDN의 공식 CEF 바이너리를 사용합니다.\
공식 CEF 바이너리는 특허 라이선스 문제로 `proprietary_codecs=false`, `ffmpeg_branding="Chromium"`으로 빌드되어 **AAC, H.264, HEVC 디코더가 제외**되어 있습니다.

| 서비스 | 사용 코덱 | 공식 CEF 기본 지원 여부 |
| --- | --- | :---: |
| **YouTube** | H.264/AAC 외에도 **VP9·AV1(영상) + Opus(오디오) / WebM** 동시 제공 → 브라우저가 AAC 미지원이면 자동으로 Opus로 전환 | 가능 |
| **KBS 1라디오 (`k-iradio` 등)** | **HLS + AAC (`.aac` / `mp4a.40.2`) 단일 포맷만 송출** (Opus·MP3·FLAC 대체 스트림 없음) | 불가 (우회 필요) |

- **공식 CEF 기본 지원**: Opus, Vorbis, MP3, FLAC, PCM WAV, VP8, VP9, AV1, WebM, Ogg
- **공식 CEF 미지원 (독점 코덱)**: AAC, H.264, HEVC, MP4(H.264/AAC)

---

## 2. 대안 요약

1. **방법 1 — 독점 코덱 포함 CEF 바이너리로 교체**: `proprietary_codecs=true`, `ffmpeg_branding="Chrome"`으로 빌드된 동일 버전 CEF 바이너리로 교체. 모든 사이트가 Chrome처럼 재생되지만 CEF 버전 업그레이드마다 대규모 커스텀 빌드 유지 필요 + 상용 배포 시 특허 라이선스 검토 필요.
2. **방법 2 — 공식 CEF 유지 + 오디오만 별도 엔진 처리**:
   - **2-1**: .NET 네이티브 플레이어(`LibVLCSharp` 등)로 직접 재생
   - **2-2 (채택)**: OS 내장 코덱(Windows Media Foundation / Linux GStreamer) 및 선택적 `ffmpeg`로 디코딩·무손실 변환 후 CEF `<audio>`로 직접 스트리밍
3. **방법 3 — OS 내장 웹뷰로 엔진 교체**: Windows(WebView2 / Edge), Linux(WebKitGTK / GStreamer). CefGlue 기반 구조(단일 Chromium 엔진, JS 바인딩, Linux IBus IME 등)를 포기해야 함.

---

## 3. 방법 2-1 vs 2-2 상세 비교

| 관점 | 2-1. 네이티브 플레이어 (`LibVLCSharp`) | 2-2. 로컬 트랜스코딩 브리지 (→ CEF `<audio>`, 채택) |
| --- | --- | --- |
| **배포 크기 / 구성** | Windows `LibVLC` 번들 시 **약 100 MB+** 증가 / Linux는 시스템 `libvlc` 패키지 의존 | **OS 내장 코덱 또는 시스템 `ffmpeg` 연동 시 앱 용량 증가 0 MB** (동봉 시에만 범용 LGPL 정적 빌드 기준 Linux 140 MB, Windows 132 MB) |
| **소프트웨어 라이선스** | **LGPL-2.1** (동적 링크·고지·라이브러리 교체 가능성 유지 시 상용 앱 사용 가능) | OS 컴포넌트/별도 프로세스 호출이라 GPL 전염 없음. **OS 내장 코덱·시스템 `ffmpeg` 사용 시 앱 자체 라이선스 부담 없음** |
| **코덱 특허 (AAC/H.264)** | LibVLC 바이너리를 앱에 동봉하면 AAC/H.264 디코더 직접 배포에 해당 | **OS 내장 코덱·시스템 `ffmpeg` 호출 시 앱이 독점 코덱을 배포하지 않아 가장 안전** |
| **음질 및 원본 스펙** | AAC → PCM 직접 재생 (손실 없음) | AAC → **무손실 `Ogg/FLAC`(압축 레벨 0) 또는 무손실 `PCM WAV`** → **재인코딩 음질 손실 0%, 원본 채널 수·샘플레이트 100% 유지** |
| **CPU 사용량** | AAC → PCM 1단계 디코딩 (**약 0.5–1%**) | AAC → 무손실 FLAC(레벨 0)/PCM + CEF 디코딩 (**약 0.5–2%**, 오디오 1채널 기준) |
| **메모리 사용량** | `libvlc` 로드 시 프로세스 내 **약 30–60 MB** 상주 | **100% Lazy**: 미재생 시 **0 MB**, 재생 중에만 **약 10–30 MB**, 정지 시 자식 프로세스 즉시 종료로 **전액 회수(잔여 0 MB)** |
| **UI / UX 통합** | 웹 UI와 **분리됨**. 외부 사이트(`k-iradio`)의 재생·정지·볼륨·음소거 버튼과 맞추려면 사이트별 JS 연동 필요 | **웹 페이지 UI 100% 그대로 동작**. `<audio>`가 직접 재생하므로 버튼·볼륨·음소거가 수정 없이 유지됨 |
| **오디오 제어 일원화** | CEF 탭 음소거(`SetAudioMuted`)와 별도 오디오 채널로 동작 | CEF 오디오 파이프라인에 통합 → 탭 음소거·브라우저 볼륨 제어가 일원화됨 |
| **아키텍처 적합성** | **자체 Avalonia 플레이어 UI**를 직접 만들 때 적합 | **외부 웹사이트를 브라우저 창 그대로** 열어 재생할 때 최적 |

---

## 4. 방법 2-2 채택 배경 및 최종 진화 구조

### 4.1 이 접근방식을 선택한 이유

1. **부모 포크(`Deon-Berlin/CefGlue`) 체리픽 및 공식 `cef.runtime.*` 의존성 유지**
   - 이 레포는 CEF 업그레이드를 부모 포크에서 주기적으로 체리픽하고 공식 `cef.runtime.win-x64` / `cef.runtime.linux-x64` 패키지를 그대로 쓰는 방향을 유지합니다.
   - `proprietary_codecs=true` 커스텀 CEF 빌드를 직접 유지하지 않고도 라디오(HLS + AAC) 재생 문제를 해결할 수 있습니다.
2. **외부 배포 시 코덱 특허·바이너리 용량 부담 회피**
   - 범용 정적 `ffmpeg`(132–140 MB)를 기본 동봉하지 않고, 각 OS의 기본 내장 코덱(Windows Media Foundation / Ubuntu 기본 GStreamer)을 1순위로 활용하며 필요 시에만 소비자 앱이 `ffmpeg` 경로/리소스를 전역 주입하거나 시스템 `PATH`로 폴백합니다.
3. **외부 웹사이트 UI 100% 보존 및 완전 Lazy 리소스 관리**
   - 외부 사이트(`k-iradio.dhal.kr` 등)의 `<audio>` 엘리먼트가 그대로 재생을 담당하므로 사이트 UI가 깨지지 않으며, 오디오를 실제로 재생하기 전에는 포트·스레드·코덱 프로브를 전혀 실행하지 않습니다.

### 4.2 초기 로컬 HTTP 프록시 구상에서 최종 CEF 인메모리 브리지로의 개선

초기 설계에서는 `http://127.0.0.1:<port>/stream` 로컬 HTTP 서버 방식을 검토했으나, 실제 **CEF 156 (Chromium 156)** 환경에서 `https://k-iradio.dhal.kr/` 실검증을 통해 다음 3가지를 개선해 최종 반영했습니다:

1. **로컬 TCP 포트 제거 → `CefResourceHandler` 직접 인메모리 스트리밍**:
   - Chromium 156의 **Local Network Access(LNA)** 정책이 공인 HTTPS 사이트(`https://k-iradio.dhal.kr/`)에서 `http://127.0.0.1:<port>`로 가는 요청을 보류시키는 문제와 HTTPS→HTTP Mixed Content 경고를 원천 차단했습니다.
   - 일반 `http(s)://` 페이지는 동일 출처(`https://<origin>/__cefglue_audio_stream?token=...`), `data:`/`file:` 등 특수 페이지는 고정 가상 호스트(`https://cefglue-audio.localhost/__cefglue_audio_stream?token=...`)를 사용해 **리스닝 TCP 포트 0개 + `media-src 'self'` CSP 통과 + 100% Lazy 초기화**를 달성했습니다.
2. **손실 재인코딩(MP3/Opus) → 무손실 `Ogg/FLAC` & 원본 스펙 `PCM WAV` 전환**:
   - 같은 PC 내 인메모리 전달이라 대역폭 제약이 없으므로 Linux GStreamer·FFmpeg는 **`Ogg/FLAC`(압축 레벨 0)**, Windows Media Foundation은 **원본 샘플레이트·채널 수 그대로 16-bit `PCM WAV`**로 전달해 **재인코딩 음질 손실 0%**를 달성했습니다.
3. **오디오 전용 스코프 + 비디오 확장 슬롯 분리**:
   - 실시간 H.264 영상 재인코딩의 CPU 부하를 피해 **오디오(`<audio>`) 전용**으로 동작하며, `<video>`는 건드리지 않습니다(`MediaTranscodeKind.Video` 슬롯만 예약·비활성화).

```text
[외부 웹사이트 (k-iradio.dhal.kr 등) 또는 data:/file: 페이지]
   │  V8 OnContextCreated 동기 JS 훅 (<audio> 전용, <video> 미간섭)
   │  hls.js loadSource/attachMedia 또는 <audio> AAC 에러 폴백
   ▼
[<audio src="https://<동일출처 또는 cefglue-audio.localhost>/__cefglue_audio_stream?token=...&url=<m3u8>">]
   │  CEF 내부 네트워크 진입 전 GetResourceRequestHandler 가로채기 (TCP 포트 0개)
   ▼
[AudioTranscodeService (100% Lazy) ──► AudioTranscodeResourceHandler (비동기 스트리밍)]
   │  IAudioTranscodeBackendResolver (1순위 초기화 실패 시 2순위 1회 자동 폴백)
   ▼
   ├─► Windows: WindowsMediaFoundationBackend (OS 내장 MFT → 원본 채널·샘플레이트 무손실 PCM WAV)
   ├─► Linux:   LinuxGStreamerBackend         (시스템 gst-launch-1.0 → 무손실 Ogg/FLAC, 폴백 Opus/MP3)
   └─► 공통:    FfmpegAudioTranscodeBackend   (IFfmpegExecutableProvider → 무손실 Ogg/FLAC)
```

---

## 5. 참고: `ffmpeg` LGPL 정적 빌드 실측 정보 (BtbN `n9.1-lgpl` 기준)

소비자 앱이 OS 코덱 미지원 환경(예: Windows N 에디션, 최소 설치 Linux 컨테이너)을 위해 `FfmpegBinarySource`로 `ffmpeg`를 선택 동봉·주입할 때의 참고 수치입니다.

| 항목 | 실측 결과 |
| --- | --- |
| **Linux x64 단일 실행 파일 (`ffmpeg`)** | **140 MB** (`.tar.xz` 아카이브 55.9 MB) |
| **Windows x64 단일 실행 파일 (`ffmpeg.exe`)** | **132 MB** (`.zip` 아카이브 169.7 MB) |
| **오디오 전용 최소 커스텀 빌드 시 (참고)** | HLS + AAC → FLAC/Opus만 활성화하면 **약 3–6 MB** 수준 |
| **LGPL 기본 포함 코덱** | 디코더: `aac`, `aac_fixed`, `aac_latm`, `h264`, `libopenh264` 등 / 인코더: `flac`, `aac`, `libmp3lame`, `libopus`, `libopenh264` *(GPL 전용 `libx264`만 제외)* |
