# Windows 재생 시작 지연 및 Media Foundation 소리 끊김 분석·개선

2026-12-17 · [사용법과 내부 구조](media-transcoding-guide.md) · [코덱 문제와 설계 배경](media-transcoding-design.md)

초기 로컬 측정 리포트(`analysis_cef_media_transcode_startup_latency.md`, 커밋 `ba2d10d`, 패키지 `158.8127.108`)의 가설을 바탕으로 실제 Windows·Linux 동작 차이를 재분석하고, **Windows FFmpeg 초기 재생·채널 전환 지연**과 **Windows Media Foundation 주기적 소리 튐(끊김)** 문제를 함께 해결한 기록이다.

---

## 1. 관찰된 현상과 핵심 요약

실제 방송 페이지(`https://k-iradio.dhal.kr/` 등) 테스트에서 확인된 현상은 두 가지였다.

1. **`FfmpegThenOsCodec`(FFmpeg 우선) 사용 시**: Linux에서는 오디오와 영상 모두 빠르게 재생되지만, **Windows에서는 첫 재생뿐 아니라 채널을 바꿀 때마다 매번 느리게 시작된다.**
2. **`OsCodecThenFfmpeg`(Windows Media Foundation 우선) 사용 시**: 재생 시작은 빠르지만 **재생 도중 주기적으로 소리가 튀거나 끊기는 현상이 발생한다.** (FFmpeg로 재생할 때는 시작만 느릴 뿐 재생 중 소리 튐은 없다.)

### 초기 리포트 가설 대조 및 최종 판정

| 구분 | 초기 리포트 항목 및 추가 발견 원인 | 최종 판정 | 분석 결과 및 조치 |
| --- | --- | --- | --- |
| 오디오 (핵심) | **추가 발견**: `FfmpegAudioBackend`만 `.NET` 연결 풀 대신 `ffmpeg.exe`가 직접 HTTPS URL을 열도록 분리되어 있음 | **Windows 지연 주원인 (반영)** | `.NET` `HlsStreamReader`(HTTP/2·TLS 풀 + Happy Eyeballs)에서 받은 ADTS를 `ffmpeg -i pipe:0`으로 직결, 비-ADTS만 URL 모드로 자동 폴백 |
| 오디오 | **A-1**: FFmpeg 오디오 인자에 `-probesize` / `-analyzeduration` 제한 없음 | **확인 (반영)** | 파이프 모드 `32KB / 0.2s`, URL 폴백 모드 `256KB / 0.5s` 적용 |
| 영상 (핵심) | **V-1 심화**: Windows `FfmpegThenOsCodec`에서 매번 불필요한 `fetch(transport=auto)` → `204` 협상 왕복 수행 | **Windows 지연 원인 (반영)** | `frames` 3단계 상태(`0`·`1`·`2`) 도입. 컨테이너 1순위(`frames=2`)일 때 협상 요청 없이 즉시 `<video src>` 1회 요청으로 시작(실패 시 프레임 폴백 유지) |
| 영상 | **V-2**: 첫 HLS MPEG-TS 조각을 끝까지 다운로드한 뒤에야 인코더 `stdin`에 전달 | **지연 원인 (반영)** | `CopyVideoAsync` 신설로 첫 세그먼트는 32KB 청크 즉시 스트리밍, 이후 세그먼트는 일시정지 안전성을 위해 버퍼 다운로드 유지 |
| 영상 | **AV-4**: FFmpeg 비디오 프로브 크기(`1MB / 1.5s`)와 WebM 클러스터 간격(`500ms`) | **지연 원인 (반영)** | `512KB / 0.5s` 및 `-cluster_time_limit 200`으로 축소 (첫 재생 가능 WebM 클러스터 `265.5ms` → `80.5ms`) |
| 영상 | **V-3 / AV-5**: 채널 전환 시 이전 인코더 슬롯 해제 대기 상한 `750ms` | **경합 가능 (반영)** | Windows `ffmpeg.exe` 종료·핸들 정리 시간을 고려해 `1200ms`로 상향 |
| 설정 | **AC-3**: 오디오와 비디오에 서로 다른 백엔드 우선순위를 줄 수 없음 | **구조 한계 (반영)** | `Audio.Preference`, `Video.Preference`(`MediaBackendPreference?`) 개별 오버라이드 추가 |
| Windows 소리 튐 | **추가 발견 M-1**: 매 HLS 세그먼트마다 `IMFSourceReader`(AAC 디코더)를 새로 열어 MDCT 50% 오버랩 버퍼가 0으로 초기화됨 | **소리 튐 주원인 (반영)** | `AdtsOverlapSplicer`로 직전 세그먼트 끝 6개 ADTS 프레임을 프리펜드해 디코더를 워밍업하고 중복 PCM을 정확히 스킵 (`maxSampleDiff = 0`) |
| Windows 소리 튐 | **추가 발견 M-2**: `MediaFoundationVideoBackend` 세그먼트 경계에서 `v.Time < a.Time`일 때 오디오 타임스탬프 공백·드리프트 발생 | **소리 튐 원인 (반영)** | 연속 오디오 샘플 클록 기준으로 세그먼트 타임스탬프를 리베이스하여 세그먼트 경계 공백 제거 |
| Windows 소리 튐 | **추가 발견 M-3**: `MediaPlayback.js` `pumpFrames`가 `0ms` 여유로 패킷을 밀어 넣어 Windows `15.6ms` 타이머 지터에 언더런 발생 | **소리 튐 원인 (반영)** | `pumpFrames`에 `60ms` 선행 지터 쿠션 추가 |
| 보류 | **B-1 / AC-1**: `<audio src>` 직접 요소를 `error` 전에 가로채기 | **보류 (안전망 유지)** | `hls.js` 사이트는 이미 즉시 가로채며, 일반 `src` 선제 개입은 정상 MP4/WebM 회귀 위험이 커 `error(3, 4)` 후킹 유지 |
| 보류 | **AV-2**: 라이브 합류 위치를 `TakeLast(2)`에서 `1`로 축소 | **보류** | 첫 조각 청크 스트리밍(`AV-1`)으로 시작 지연이 해결되므로 재생 중 버퍼 여유(`TakeLast(2)`)는 유지 |

---

## 2. 왜 Linux는 빠르고 Windows만 매번 느렸는가?

초기 리포트는 로컬 루프백(`http://127.0.0.1`)에 이미 생성된 HLS 목록을 열어 FFmpeg 자체 처리 시간을 쟀기 때문에 오디오 HLS 지연을 `0.06~0.10초`로 측정했다. 그러나 실제 외부 HTTPS 방송 서버에서 Linux와 Windows를 비교하면 네트워크·프로세스·협상 경로에 큰 차이가 있었다.

### 2.1 `FfmpegAudioBackend`의 콜드 네트워크 연결 (첫 재생 + 매 채널 전환)

- Linux 기본 오디오(`GStreamerAudioBackend`)와 모든 비디오 백엔드(`WebMVideoBackend`)는 `.NET`의 정적 `SocketsHttpHandler` 연결 풀(`HlsStreamReader`)로 재생 목록과 세그먼트를 받아 인코더의 `stdin`(`pipe:0`)에 넣는다.
  - `.NET` `SocketsHttpHandler`는 2분간 HTTP/2·TLS 세션을 재사용하고, **RFC 8305 Happy Eyeballs**(IPv6/IPv4 병렬 연결 경주)를 기본 지원한다.
- 반면 기존 `FfmpegAudioBackend`만 예외적으로 **채널을 바꿀 때마다 새 `ffmpeg.exe` 프로세스를 띄워 원본 `https://...` URL을 직접 열도록** 되어 있었다.
  - Windows `ffmpeg.exe`(Winsock + Schannel)는 프로세스가 새로 뜰 때마다 DNS 조회, 순차 IPv6 연결 타임아웃 대기(Happy Eyeballs 미적용 환경), 마스터 `.m3u8` → 변형 `.m3u8` → 세그먼트 CDN에 대한 콜드 Schannel TLS 핸드셰이크를 매번 처음부터 다시 수행한다.
  - 여기에 FFmpeg 내장 HLS 디먹서의 기본 `-live_start_index -3`(라이브 끝에서 3조각 뒤 합류)과 기본 분석 한도(`-probesize 5MB`, `-analyzeduration 5s`)가 겹치면서 첫 재생과 채널 전환 모두에서 체감 지연이 크게 발생했다.

### 2.2 Windows 전용 `fetch(&transport=auto)` → `204` 협상 왕복

```mermaid
sequenceDiagram
    participant P as MediaPlayback.js
    participant H as ResourceHandler
    participant F as FfmpegVideoBackend

    Note over P,F: 개선 전 (Windows + FfmpegThenOsCodec)
    P->>H: 1차 요청 fetch (transport=auto)
    Note right of H: 비디오 슬롯 획득 및 MF 가용성(MFTEnumEx) 확인
    H-->>P: 204 No Content (Retry-Frames=1)
    P->>H: 2차 요청 video.src 설정
    H->>F: WebM 인코딩 시작

    Note over P,F: 개선 후 (frames=2, 컨테이너 1순위 + 프레임 폴백)
    P->>H: 단일 요청 video.src 설정 (retryFrames=true)
    H->>F: 즉시 WebM 인코딩 시작
    opt WebM 실패 시에만 폴백
        P->>H: fetch (transport=frames)
    end
```

- 기존 `MediaTranscodeService.ConfigureBrowserExtraInfo`는 백엔드 목록 중 하나라도 프레임 백엔드가 있으면(`Any(MediaFrameWriter.IsUsedBy)`) `frames = true`를 전달했다.
- Linux에는 프레임 백엔드가 없으므로 항상 `frames = false`여서 즉시 `<video src>` 요청 1번만 보냈다.
- 반면 Windows에서는 `Preference = FfmpegThenOsCodec`(1순위가 WebM을 내보내는 FFmpeg)로 설정해도 2순위에 `MediaFoundationVideoBackend`가 존재한다는 이유만으로 `frames = true`가 켜졌다. 그 결과 매번 `fetch(&transport=auto)` → `MediaFoundationReader.VideoAvailable`(`MFStartup` + `MFTEnumEx` GPU/COM 디코더 열거) → `204` 응답을 받은 뒤에야 `<video src>`를 다시 여는 불필요한 왕복이 일어났다.

### 2.3 첫 비디오 세그먼트 전체 다운로드 대기 및 클러스터 지연

- `HlsStreamReader.ReadVideoAsync`는 일시정지 상태에서 CDN 소켓 타임아웃이 나지 않도록 세그먼트 하나(4~6초 분량, 약 1.5~4 MB)를 메모리에 **전부 받은 뒤** 반환한다.
- 재생 시작 시점에는 플레이어가 첫 데이터를 기다리고 있으므로 일시정지 상태가 될 수 없는데도, 첫 세그먼트 다운로드가 100% 끝날 때까지 FFmpeg `pipe:0`에 단 1바이트도 전달되지 않았다.
- 또한 FFmpeg 비디오 인자의 `-probesize 1048576 -analyzeduration 1500000`과 `-cluster_time_limit 500` 때문에 첫 WebM 미디어 클러스터(`ReadWebMHeaderAsync` 통과 조건)가 출력되기까지 추가 대기가 더해졌다.

---

## 3. Windows Media Foundation에서 소리가 주기적으로 튀던 원인

Windows 내장 코덱(`MediaFoundationAudioBackend`, `MediaFoundationVideoBackend`)의 주기적 소리 튐은 세그먼트 경계(4~6초 주기)와 렌더러 타이머 지터 두 층위에서 발생하고 있었다.

### 3.1 세그먼트마다 새 AAC 디코더를 열면서 발생하는 MDCT 오버랩 단절

- `MediaFoundationReader`는 네트워크 스트림 대신 메모리 내 단일 세그먼트(`SHCreateMemStream`)마다 새 `IMFSourceReader`(새 AAC MFT 디코더 인스턴스)를 열고 닫는다.
- AAC는 인접한 두 프레임(각 1024샘플)이 50%씩 겹쳐 더해지는 **MDCT(Modified Discrete Cosine Transform) + TDAC(Time-Domain Aliasing Cancellation)** 구조다. $k$번째 프레임의 앞 절반 시간 영역 파형은 반드시 $k-1$번째 프레임의 뒤 절반 IMDCT 출력과 더해져야 원래 파형이 복원된다.
- 세그먼트마다 디코더를 새로 만들면 새 세그먼트 첫 프레임의 이전 오버랩 버퍼가 `0`으로 초기화된 채 복원되어, 4~6초마다 급격한 파형 단절(클릭/팝 노이즈)이 발생한다.
- 실제로 48 kHz 440 Hz 연속 사인파 ADTS 스트림을 세그먼트로 잘라 세그먼트별 단독 디코딩을 수행하면, 연속 디코딩 대비 세그먼트 경계에서 **최대 샘플 오차 `3,846`(16비트 PCM 기준 약 12% 진폭 점프)**이 발생함을 확인했다.

### 3.2 비디오 재생 시 세그먼트 간 오디오 타임스탬프 공백

- 기존 `MediaFoundationVideoBackend`는 매 세그먼트의 시작 기준 시각을 `start = Math.Min(a.Value.Time, v.Value.Time)`으로 잡고, 다음 세그먼트의 `offset`을 직전 세그먼트 마지막 오디오 끝 시각(`end`)으로 설정했다.
- MPEG-TS HLS 세그먼트에서는 비디오 키프레임(IDR) PTS가 첫 오디오 PES PTS보다 1프레임(16~40ms) 앞서는(`v.Time < a.Time`) 경우가 흔하다. 이때 새 세그먼트의 첫 오디오 샘플 시각이 `offset + (a.Time - v.Time)`으로 계산되면서 **세그먼트 경계마다 16~40ms의 무음 타임스탬프 공백**이 삽입되고 A/V 싱크도 조금씩 밀렸다.

### 3.3 `MediaPlayback.js` `pumpFrames`의 Windows 타이머 해상도 지터

- `MediaFoundationVideoBackend`가 보낸 PCM 오디오 패킷 1개(1024샘플 @ 48kHz)의 재생 길이는 **`21.33ms`**다.
- 기존 `pumpFrames`는 선행 여유(`0ms`) 없이 `delay = start + timestamp / 1000 - now`만큼 `setTimeout`으로 대기한 뒤 `MediaStreamTrackGenerator({ kind: 'audio' })`에 패킷을 밀어 넣었다.
- Linux(`hrtimer`)와 달리 Windows의 기본 시스템 타이머 주기는 **`15.625ms`**이므로 `setTimeout(..., 21.3)`이 실제로는 2틱 뒤인 **`31.25ms`**에 깨어나는 일이 빈번하다. 그 사이 `~10ms` 동안 오디오 출력 버퍼가 완전히 비면서 언더런 끊김이 발생했다.

---

## 4. 반영 내용

### 4.1 ADTS 오버랩 프라이밍 (`AdtsOverlapSplicer`)

```mermaid
flowchart LR
    seg0["세그먼트 N<br/>(... + 마지막 6 ADTS 프레임 T)"]
    seg1["세그먼트 N+1<br/>(ADTS 프레임들)"]
    measure["T 단독 디코딩<br/>skipBytes 측정"]
    combined["T + 세그먼트 N+1 결합 디코딩<br/>(MDCT 오버랩 워밍업 완료)"]
    out["앞 skipBytes 바이트 제외 후<br/>연속 PCM 출력"]

    seg0 -->|"끝 6프레임(T) 저장"| measure
    seg0 -->|"T 프리펜드"| combined
    seg1 --> combined
    measure -->|"정확한 스킵 길이"| out
    combined --> out
```

- `TransportStream.cs`에 ADTS 헤더 검증(`IsAdts`), 완전한 프레임 길이 계산(`GetCompleteAdtsLength`), 마지막 $K$개(기본 6개, 약 2KB) 완전한 ADTS 프레임 추출(`GetAdtsTail`)을 추가했다.
- `MediaFoundationBackends.cs`에 `AdtsOverlapSplicer`를 구현하여 `MediaFoundationAudioBackend`와 `MediaFoundationVideoBackend` 양쪽에 모두 적용했다.
  - 직전 세그먼트 끝 6개 ADTS 프레임(`tail`)의 디코딩 PCM 바이트 길이(`skipBytes`)를 잰 뒤, `tail + 현재 세그먼트`를 한 디코더에서 연속 디코딩하고 앞의 `skipBytes`만 건너뛴다.
  - 새로운 COM 스트림 인터페이스나 무한 스트림의 EOF 탐색 교착 위험 없이, 단일 연속 디코더와 **비트 단위로 동일한(`maxSampleDiff = 0`)** PCM 파형을 이어 붙인다.
- `HlsStreamReader.ReadAudioAsync`에서 직접 `.aac` 스트림을 읽을 때도 TCP 청크 경계에서 ADTS 프레임이나 ID3v2 태그가 잘리지 않도록 완전한 ADTS 프레임 단위로 정렬해 반환한다.

### 4.2 비디오 A/V 타임스탬프 연속성 및 `60ms` 지터 쿠션

- `MediaFoundationVideoBackend`에서 첫 세그먼트 이후에는 `baseOffset = audioEnd - audioPts`로 오디오 샘플 클록에 정확히 맞물려 리베이스하고, 오버랩 프라이밍된 오디오 리더가 활성화되면 기존 TS 리더의 중복 오디오 디코딩(`MediaFoundationReader.DisableAudio()`)을 즉시 끈다.
- `MediaPlayback.js` `pumpFrames`에서 시작 기준 시각을 `start ??= now - 60`(`60ms` 선행 쿠션, 약 3개 AAC 프레임 = Windows 타이머 약 4틱 여유)으로 잡아 Chromium `MediaStream` 오디오 FIFO 오버플로 없이 Windows `setTimeout` 지터를 완전히 흡수한다.

### 4.3 FFmpeg 오디오 파이프 직결 및 비디오 시작 가속

- **`FfmpegAudioBackend`** (`FfmpegBackends.cs`):
  - `HlsStreamReader.ReadAudioAsync`로 받은 ADTS 오디오를 `ffmpeg -probesize 32768 -analyzeduration 200000 -f aac -i pipe:0`으로 즉시 전달한다. `.NET` HTTP/2·TLS 연결 풀과 프로세스 기동이 병렬로 진행되어 Windows의 콜드 TLS·Winsock 지연과 `-live_start_index -3` 지연을 모두 제거한다.
  - 입력이 ADTS가 아닌 경우(WAV, MP3, fMP4 HLS 등)에는 첫 출력(`"OggS"`) 커밋 전에 자동으로 FFmpeg URL 직접 디먹서(`-probesize 262144 -analyzeduration 500000`)로 폴백한다.
- **`CopyVideoAsync` 및 `FfmpegVideoBackend`** (`HlsStreamReader.cs`, `VideoTranscodeBackend.cs`, `FfmpegBackends.cs`):
  - 첫 MPEG-TS 비디오 세그먼트는 앞 376바이트로 TS 동기 바이트(`0x47`)만 확인한 뒤 32KB 청크 단위로 즉시 인코더 `stdin`에 흘려 보낸다. 두 번째 세그먼트부터는 기존처럼 버퍼 다운로드를 유지해 일시정지 중 CDN 타임아웃을 방지한다.
  - FFmpeg 비디오 인자를 `-probesize 524288 -analyzeduration 500000` 및 `-cluster_time_limit 200`으로 줄였다.
- **3단계 프레임 협상 및 슬롯 대기 상향** (`MediaTranscodeService.cs`, `MediaTranscodeRenderSide.cs`, `MediaPlayback.js`, `MediaTranscodeResourceHandler.cs`):
  - `MediaTranscodeFrames` 값을 `0`(프레임 백엔드 없음), `1`(1순위가 프레임 백엔드), `2`(1순위가 컨테이너 백엔드이고 폴백에 프레임 백엔드 존재)로 구분하여 `FfmpegThenOsCodec`에서 `204` 사전 협상 요청을 완전히 생략했다.
  - 채널 전환 시 비디오 슬롯 핸드오프 대기 시간을 `750ms`에서 `1200ms`로 늘렸다.
- **종류별 `Preference` 지원** (`MediaTranscodeConfiguration.cs`, `MediaTranscodeService.cs`):
  - `Audio.Preference`와 `Video.Preference`(`MediaBackendPreference?`)를 추가해 예를 들어 오디오는 `FfmpegThenOsCodec`, 비디오는 `OsCodecThenFfmpeg`처럼 독립 설정이 가능하도록 했다.

### 수정된 파일 요약

| 파일 | 변경 내용 |
| --- | --- |
| `CefGlue.Common/MediaTranscoding/MediaTranscodeConfiguration.cs` | `Audio.Preference`, `Video.Preference` 개별 우선순위 속성 추가 |
| `CefGlue.Common/MediaTranscoding/MediaTranscodeService.cs` | 종류별 유효 `Preference` 해석 및 3단계 `frames`(`0`·`1`·`2`) 전달 |
| `CefGlue.Common.Shared/MediaTranscoding/MediaTranscodeRenderSide.cs` | `MediaTranscodeFrames` 정수형(`GetInt`) 직렬화 |
| `CefGlue.Common.Shared/MediaTranscoding/MediaPlayback.js` | `frames === 2` 무협상 직행 + 실패 시 프레임 폴백, `pumpFrames` `60ms` 지터 쿠션 |
| `CefGlue.Common/MediaTranscoding/TransportStream.cs` | `IsAdts`, `GetCompleteAdtsLength`, `GetAdtsTail` 추가 |
| `CefGlue.Common/MediaTranscoding/HlsStreamReader.cs` | 직접 `.aac` ADTS 프레임 경계 정렬 및 첫 비디오 조각 청크 스트리밍(`CopyVideoAsync`) |
| `CefGlue.Common/MediaTranscoding/VideoTranscodeBackend.cs` | `WebMVideoBackend`에서 `CopyVideoAsync` 사용 |
| `CefGlue.Common/MediaTranscoding/FfmpegBackends.cs` | 오디오 `pipe:0` ADTS 직결 + 비-ADTS URL 폴백, 비디오 프로브·클러스터 한도 축소 |
| `CefGlue.Common/MediaTranscoding/MediaFoundationReader.cs` | 프라이밍 오디오 대체 시 TS 내장 오디오 스트림 비활성화(`DisableAudio`) |
| `CefGlue.Common/MediaTranscoding/MediaFoundationBackends.cs` | `AdtsOverlapSplicer` 적용 및 비디오 세그먼트 연속 오디오 타임스탬프 보정 |
| `CefGlue.Common/MediaTranscoding/MediaTranscodeResourceHandler.cs` | 비디오 슬롯 전환 대기 `750ms` → `1200ms` 상향 |

---

## 5. 검증 결과

- **실측 개선 수치**:
  - **ADTS 세그먼트 경계 파형 오차**: 세그먼트별 단독 디코딩 시 `> 2,000`(실측 `3,846`) → `AdtsOverlapSplicer` 적용 후 **`0` (연속 디코더 출력과 비트 단위 일치)**.
  - **FFmpeg ADTS `pipe:0` 첫 Ogg/FLAC 바이트 도달**: 프로세스 기동 포함 **`~21.6ms`** (원본 샘플레이트·채널 무손실 유지).
  - **FFmpeg 비디오 첫 재생 가능 WebM 클러스터 도달**: 세그먼트 전체 대기 + 기존 옵션 `265.5ms` → 첫 세그먼트 청크 스트리밍 + 축소 옵션 **`80.5ms`** (네트워크가 느릴수록 격차는 수백 ms~수 초로 더 커짐).
  - **`FfmpegThenOsCodec` 비디오 요청 횟수**: Windows 프레임 폴백 보유 시 기존 2회(`204` 협상 + WebM) 및 `MFTEnumEx` 호출 → **1회 직행(폴백 백엔드 프로브 `0회`)**.
- **추가 및 통과한 자동화 테스트** (`CefGlue.Tests/MediaTranscoding/`):
  - `PerKindPreference_OverridesGlobalPreference`: 오디오·비디오 개별 `Preference` 오버라이드 및 전역 상속 검증.
  - `AdtsFrames_ExtractTailAndAlignDirectStreams`: ADTS 꼬리 프레임 추출 및 대용량 직접 `.aac` 스트림 청크의 프레임 경계 정렬 검증.
  - `AdtsOverlapSplicer_EliminatesSegmentBoundaryDiscontinuity`: 4개 세그먼트로 분할된 48kHz 스테레오 사인파 ADTS에서 일반 디코딩의 경계 파형 점프(`> 2000`)와 `AdtsOverlapSplicer`의 무오차(`0`) 연속 복원 검증.
  - `FfmpegAudio_IsLossless`: HLS(`.aac`, `.ts`), 직접 `.aac` 파이프 경로 및 비-ADTS(`.wav`) URL 자동 폴백 무손실 검증.
  - `FfmpegFirstWithFramesFallback_SkipsNegotiationRoundTrip`: 컨테이너 1순위 + 프레임 2순위 구성에서 협상 왕복 및 폴백 프로브 없이 WebM이 즉시 재생되는지 브라우저 통합 검증(1순위 실패 시 `Frames_PlayBothTracksAndStop(false, true)`로 프레임 폴백 정상 동작 확인).
- **전체 빌드 및 회귀 테스트**:
  - `CefGlue.Demo.Avalonia` Release 빌드: `linux-x64`, `win-x64` 모두 오류 0건.
  - `CefGlue.Tests` 전체 스위트(`237 Passed, 0 Failed`) 및 실시간 KBS 1라디오 오디오↔보이는 라디오 전환 E2E(`LiveKbs1Radio_SwitchToVideoAndBack`, 총 5초 내 완료) 통과.
