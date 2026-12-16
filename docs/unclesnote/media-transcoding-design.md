# CEF에서 AAC 라디오와 H.264 보이는 라디오 재생

2026-12-16 · [사용법과 내부 구조](media-transcoding-guide.md) · [Windows 재생 지연·소리 끊김 분석 및 개선](media-transcoding-latency-analysis.md)

## 1. KBS 1라디오에서 화면 전환이 실패한 이유

이 저장소에서 사용하는 공식 CEF 런타임은 AAC와 H.264를 직접 디코딩하지 못한다. [k-iradio](https://k-iradio.dhal.kr/)에서 KBS 1라디오는 `<audio>`로 재생되고, 보이는 라디오를 선택하면 페이지가 `<video>`로 전환한다. 기존 오디오 변환기는 MPEG-TS에서 AAC만 추출하므로 화면을 표시할 H.264 영상과 두 트랙의 재생 시각을 함께 전달할 수 없었다.

| 재생 대상 | 입력 예 | CEF에 전달하는 포맷 |
| --- | --- | --- |
| YouTube 등에서 지원 코덱을 제공하는 경우 | VP9 또는 AV1과 Opus | 원래 플레이어가 처리 |
| KBS 1라디오 | HLS AAC | Ogg/FLAC 또는 PCM WAV 등 |
| KBS 1라디오 보이는 라디오 | HLS MPEG-TS 안의 H.264 1280×720 30 fps와 AAC | Windows Media Foundation은 NV12와 PCM, GStreamer와 FFmpeg는 WebM 안의 VP8 또는 VP9와 Opus |

현재는 영상 요청에 원본 TS를 전달하고 두 트랙을 함께 처리한다. 일반 라디오와 보이는 라디오 사이를 전환하려면 `Audio.Enabled`와 `Video.Enabled`를 모두 켠다. 영상만 재생할 때는 `Video.Enabled`만 켜도 소리가 나온다. [사용 예시 5](media-transcoding-guide.md#examples)는 두 기능을 켜고 초당 영상 프레임을 15개로 제한한다.

## 2. 검토한 대안

1. 독점 코덱을 활성화한 CEF를 빌드하면 Chromium이 직접 처리할 수 있다. CEF 버전마다 별도 바이너리 관리가 필요하다.
2. 공식 CEF를 유지하고 지원하지 않는 미디어만 변환할 수 있다. 사이트의 재생 버튼과 음량 제어를 그대로 쓰기 위해 변환 결과를 기존 미디어 요소에 연결하는 방식을 채택했다.
3. WebView2나 WebKitGTK로 엔진을 교체하면 기존 CEF 바인딩과 플랫폼별 입력 처리를 다시 검토해야 한다.

## 3. 외부 처리 방식 비교

| 관점 | 별도 네이티브 플레이어 | CEF 미디어 브리지 |
| --- | --- | --- |
| 재생 제어 | 앱이 별도 화면과 음량, 음소거를 관리 | 페이지의 미디어 요소와 Chromium이 담당 |
| 영상 처리 비용 | 디코딩한 프레임을 바로 표시할 수 있음 | Media Foundation은 프레임 전달 비용, WebM은 재인코딩과 디코딩 비용이 발생 |
| 배포 | 별도 플레이어 런타임 필요 | 시스템 코덱과 도구 우선 사용, FFmpeg는 선택적으로 배포 |
| 적용 범위 | 자체 플레이어 UI에 적합 | 외부 사이트가 지원 대상 HLS를 사용하는 경우에 적합 |

## 4. 구현하면서 정한 것

- **로컬 HTTP 서버를 쓰지 않는다.** HTTPS 페이지에서 로컬 네트워크 접근 정책에 걸릴 수 있다. CEF 리소스 핸들러가 요청을 직접 처리하므로 포트를 열 필요도 없다. HTTP(S)가 아닌 페이지에서는 가상 출처 `https://cefglue-media.localhost`를 사용한다.
- **Windows에서는 WebM으로 다시 압축하지 않는다.** Media Foundation에는 WebM 인코더가 없다. 디코딩한 NV12 영상과 PCM 음성을 페이지에 보내고 `MediaStream`으로 재생한다.
- **영상은 원본 TS를 그대로 변환기에 넣는다.** 영상과 음성의 재생 시각이 어긋나지 않게 하려면 원본 시각 정보가 필요하다.
- **재생 도중에는 변환기를 바꾸지 않는다.** 이미 보낸 WebM 뒤에 다른 변환기의 출력을 이어 붙일 수 없다.

클래스 구조와 요청별 동작 순서는 [클래스 구조](media-transcoding-guide.md#classes)와 [동작 순서](media-transcoding-guide.md#sequences)의 다이어그램을 참고한다.

## 5. FFmpeg 배포 크기 참고

BtbN `n9.1-lgpl` 정적 빌드에서 측정한 값이다. 현재 `download_ffmpeg.py`가 구성하는 앱 번들은 [FFmpeg 다운로드 및 설정 안내](../../download_ffmpeg.md)에 나와 있다.

| 대상 | 실행 파일 크기 | 받은 압축 파일 크기 |
| --- | ---: | ---: |
| Linux x64 | 140 MB | 55.9 MB (.tar.xz) |
| Windows x64 | 132 MB | 169.7 MB (.zip) |

빌드별로 지원 코덱이 다르다. 오디오 전용으로 만든 FFmpeg를 영상에도 사용할 때는 H.264/AAC 디코더, libvpx와 libopus 인코더, WebM 출력을 확인한다.
