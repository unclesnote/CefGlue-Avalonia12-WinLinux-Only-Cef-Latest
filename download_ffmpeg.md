# Downloading FFmpeg for the Avalonia demo

[`download_ffmpeg.py`](download_ffmpeg.py) prepares an app-local FFmpeg bundle for CefGlue's media transcoding in the Avalonia demo. It detects Windows x64 or Linux x64 and stages the executable and runtime files under `Resources/ffmpeg/`, which Git ignores.

## Run the script

Open a terminal in the repository root. You need Python 3.10 or later, internet access, and write access to the checkout.

### Windows x64

Run this command in PowerShell or Command Prompt. The script uses the `tar.exe` supplied with Windows at `%SystemRoot%\System32\tar.exe`.

```powershell
py -3 download_ffmpeg.py
```

If Python is available as `python` on your `PATH`, you can also run `python download_ffmpeg.py`.

### Linux x64

Make sure `dpkg-deb` is on your `PATH`. The script uses it to unpack the Debian runtime libraries into a temporary directory.

```sh
python3 download_ffmpeg.py
```

The script prints the directory containing the ready-to-run files in a `Saved:` message. Run the same command again to refresh those files.

## What the script does

- On Windows, the script downloads the latest gyan.dev Git essentials `.7z` archive, verifies its SHA-256 against the published checksum, and extracts `ffmpeg.exe`.
- On Linux, the script selects the GPL 9.1 x64 build from the latest BtbN release and verifies the release asset's SHA-256. It extracts `ffmpeg.bin` and verifies two pinned Debian trixie packages before unpacking glibc 2.41 and `libgcc_s`. It adds a shell launcher that runs `ffmpeg.bin` with the bundled glibc loader and sets the required executable permissions.

On either platform, the script runs `ffmpeg -version` on the staged executable. It then moves the verified files into the platform directory and removes the downloaded archives and other temporary files.

```
Resources/ffmpeg/
├─ windows/
│  └─ ffmpeg.exe
└─ linux/
   ├─ ffmpeg                   Shell launcher
   ├─ ffmpeg.bin               FFmpeg executable
   └─ glibc/                   Loader, runtime libraries, and copyright notice
```

## Build or publish the demo

Build for the platform whose FFmpeg files you installed. You can use the VS Code build task or run the matching command from the repository root.

```powershell
dotnet build CefGlue.Demo.Avalonia/CefGlue.Demo.Avalonia.csproj -r win-x64
```

```sh
dotnet build CefGlue.Demo.Avalonia/CefGlue.Demo.Avalonia.csproj -r linux-x64
```

To produce a publish directory, use `dotnet publish` in place of `dotnet build` with the same project and runtime identifier (RID).

The demo and test projects import [`build/AppFfmpeg.targets`](build/AppFfmpeg.targets). `IncludeFfmpeg` selects the local files for the target RID, or the build host when the RID is omitted. MSBuild copies those files directly into `ffmpeg/` in the build or publish output.

At runtime, the demo looks for `<app directory>/ffmpeg/ffmpeg.exe` on Windows or `<app directory>/ffmpeg/ffmpeg` on Linux, then searches the system `PATH`. The `FfmpegThenOsCodec` policy tries FFmpeg first and falls back to the OS codec if FFmpeg cannot start playback.

### Linux executable permissions

The launcher `ffmpeg/ffmpeg`, the binary `ffmpeg/ffmpeg.bin`, and the loader `ffmpeg/glibc/ld-linux-x86-64.so.2` require executable permissions.

| Scenario | Handling |
|---|---|
| Running `download_ffmpeg.py` on Linux | The script sets mode `0755` on these files. |
| Building or publishing on Linux | `ChmodFfmpegOnBuild` and `ChmodFfmpegOnPublish` run `chmod +x` on the output files. |
| Publishing for `linux-x64` from Windows | Set executable permissions on the three files on the Linux deployment host. |

## Updating the Linux runtime libraries

When changing the pinned Debian package versions, update both the download URLs and the corresponding SHA-256 hashes in `download_ffmpeg.py`.

## Reference builds

The following versions, libraries, and configure flags describe the binaries inspected on December 16, 2026. The FFmpeg versions downloaded by the script can change as the publishers release new builds.

| Property | Windows `ffmpeg.exe` | Linux `ffmpeg.bin` |
|---|---|---|
| Publisher | [gyan.dev](https://www.gyan.dev/ffmpeg/builds/) Git essentials | [BtbN/FFmpeg-Builds](https://github.com/FFmpeg-Builds/FFmpeg-Builds) `ffmpeg-n9.1-36-g6a99270c64-linux64-gpl-9.1.tar.xz` |
| Version | `2026-12-14-git-60a52807d7` (master snapshot) | `n9.1-36-g6a99270c64-20261215` (9.1 release branch) |
| Format | PE x86-64 | ELF 64-bit x86-64 PIE |
| Size | 112,742,400 bytes (about 108 MiB) | 179,273,328 bytes (about 171 MiB) plus about 4.3 MB of glibc |
| Compiler | GCC 16.2.0 (MSYS2) | GCC 16.2.0 (crosstool-NG) |
| License | GPLv3 (`--enable-gpl --enable-version3`) | GPLv3 (`--enable-gpl --enable-version3`) with LGPL-2.1 glibc |
| Runtime packaging | Statically linked FFmpeg build | Bundled glibc and `libgcc_s`, launched with `/bin/sh` |
| Verification | Publisher's SHA-256 checksum | Publisher's SHA-256 checksum |

## How the Linux bundle loads glibc

The `ffmpeg` shell launcher locates the bundled loader relative to its own directory, so the app can be moved after deployment. It forwards all arguments to `ffmpeg.bin`.

```sh
exec "$d/glibc/ld-linux-x86-64.so.2" --library-path "$d/glibc" "$d/ffmpeg.bin" "$@"
```

- The reference `ffmpeg.bin` requires glibc 2.28 or later and runs with the bundled glibc 2.41. The bundled libraries cover its `DT_NEEDED` entries and their dependencies.
- The script downloads Debian trixie packages `libc6_2.41-12+deb13u5_amd64.deb` and `libgcc-s1_14.2.0-19_amd64.deb`. Their pinned SHA-256 checksums were checked against Debian's `Packages` index.
- The script writes the launcher with LF line endings.
- The bundle includes `COPYRIGHT-glibc`. The Debian `gcc-14-base` copyright file contains the GPL and GCC Runtime Library Exception terms for `libgcc_s.so.1`.

### Hardware acceleration

- FFmpeg loads GPU driver libraries at runtime when hardware acceleration is used. Examples include `libcuda.so.1`, `libnvidia-encode.so.1`, `libva*.so.2`, `libvulkan.so.1`, `libmfx-gen.so.1.2`, and `libamfrt64.so.1`.
- The loader searches the directory specified by `--library-path` before using the system library paths. System GPU drivers must be compatible with the bundled glibc 2.41.
- The launcher and software transcoding were verified on Ubuntu 24.04. NVENC and VA-API encoding require separate GPU testing.

### Name resolution and character conversion

- FFmpeg opens the audio source URL directly. The bundled glibc provides the `files` and `dns` name resolution services. Extra services such as `resolve` and `mdns` from the host's `/etc/nsswitch.conf` can fail to load if their modules require a different glibc version. Name resolution then follows the fallback rules in `nsswitch.conf`.
- `iconv` can load gconv modules from the host, which may use a different glibc version. One FFmpeg feature that uses those modules is subtitle character-set conversion with `-sub_charenc`.

## Included libraries and features

**✓ Supported · ✗ Unsupported**

Both reference builds also have FFmpeg's built-in AAC, H.264, and MP3 decoders, the FLAC encoder, and HLS, MP4, Ogg, and WebM support.

### Video codecs

| Library | Purpose | Windows | Linux |
|---|---|:-:|:-:|
| libx264 | H.264 encoding | ✓ | ✓ |
| libx265 | H.265/HEVC encoding | ✓ | ✓ |
| libvpx | VP8/VP9 encoding and decoding | ✓ | ✓ |
| libaom | AV1 encoding and decoding | ✓ | ✓ |
| libxvid | MPEG-4 Part 2 encoding | ✓ | ✓ |
| libtheora | Theora encoding | ✓ | ✓ |
| libopenjpeg | JPEG 2000 | ✓ | ✓ |
| libwebp | WebP images | ✓ | ✓ |
| libdav1d | Fast AV1 decoding | ✗ | ✓ |
| libsvtav1 / librav1e | AV1 encoding | ✗ | ✓ |
| libopenh264 | H.264 encoding and decoding (Cisco) | ✗ | ✓ |
| libkvazaar | HEVC encoding | ✗ | ✓ |
| libvvenc | H.266/VVC encoding | ✗ | ✓ |
| libdavs2 / libxavs2 / libuavs3d | AVS2 and AVS3 | ✗ | ✓ |
| liboapv | APV | ✗ | ✓ |
| liblcevc-dec | LCEVC decoding | ✗ | ✓ |
| libjxl | JPEG XL images | ✗ | ✓ |
| librsvg | SVG images | ✗ | ✓ |

### Audio codecs and processing

| Library | Purpose | Windows | Linux |
|---|---|:-:|:-:|
| libopus | Opus encoding and decoding | ✓ | ✓ |
| libvorbis | Vorbis encoding | ✓ | ✓ |
| libmp3lame | MP3 encoding | ✓ | ✓ |
| libopencore-amrnb / amrwb | AMR decoding | ✓ | ✓ |
| libgme | Game music formats | ✓ | ✓ |
| libopenmpt | Tracker music formats | ✓ | ✓ |
| librubberband | Tempo and pitch filters | ✓ | ✓ |
| openal | OpenAL input device | ✓ | ✓ |
| libspeex | Speex | ✓ | ✗ |
| libgsm | GSM | ✓ | ✗ |
| libvo-amrwbenc | AMR-WB encoding | ✓ | ✗ |
| libtwolame | MP2 encoding | ✗ | ✓ |
| libsoxr | High-quality resampling | ✗ | ✓ |
| chromaprint | Audio fingerprinting | ✗ | ✓ |
| lv2 | LV2 audio plugins | ✗ | ✓ |
| libpulse | PulseAudio input and output | ✗ | ✓ |

### Filters and subtitles

| Library | Purpose | Windows | Linux |
|---|---|:-:|:-:|
| libass | ASS/SSA subtitle rendering | ✓ | ✓ |
| libfreetype / libfribidi / fontconfig | Fonts and text rendering | ✓ | ✓ |
| libharfbuzz | Text shaping | ✓ | ✓ |
| libvidstab | Video stabilization | ✓ | ✓ |
| libvmaf | Video quality measurement | ✓ | ✓ |
| libzimg | Scaling and color conversion | ✓ | ✓ |
| cairo | Vector graphics | ✓ | ✗ |
| frei0r | Video effects plugins | ✗ | ✓ |
| libplacebo | GPU rendering filters | ✗ | ✓ |
| lcms2 | Color management | ✗ | ✓ |
| libaribb24 / libaribcaption | Japanese broadcast subtitles | ✗ | ✓ |

### Input, networking, and protocols

| Library or feature | Purpose | Windows | Linux |
|---|---|:-:|:-:|
| TLS | HTTPS | GnuTLS | OpenSSL |
| libxml2 | DASH manifests | ✓ | ✓ |
| libsrt | SRT streaming | ✓ | ✓ |
| libssh | SFTP | ✓ | ✓ |
| libcurl | curl-based HTTP | ✓ | ✓ |
| libzmq | ZeroMQ filter control | ✓ | ✓ |
| librist | RIST streaming | ✗ | ✓ |
| libbluray / libdvdread / libdvdnav | Blu-ray and DVD input | ✗ | ✓ |
| xlib / libxcb | X11 screen capture | ✗ | ✓ |

### Hardware acceleration features

| Library or feature | Purpose | Windows | Linux |
|---|---|:-:|:-:|
| nvenc / nvdec / cuvid / ffnvcodec / cuda-llvm | NVIDIA acceleration | ✓ | ✓ |
| amf | AMD acceleration | ✓ | ✓ |
| libvpl | Intel Quick Sync | ✓ | ✓ |
| vaapi | VA-API | ✓ | ✓ |
| mediafoundation | Windows Media Foundation encoders | ✓ | ✗ |
| dxva2 / d3d11va / d3d12va | DirectX decoding acceleration | ✓ | ✗ |
| vulkan | Vulkan acceleration | ✗ | ✓ |
| opencl | OpenCL filters | ✗ | ✓ |
| libdrm | DRM frames | ✗ | ✓ |

### Other libraries and features

| Library or feature | Purpose | Windows | Linux |
|---|---|:-:|:-:|
| gmp | Math library for RTMP encryption | ✓ | ✓ |
| zlib / lzma / iconv | Compression and character conversion | ✓ | ✓ |
| bzlib | bzip2 compression | ✓ | ✗ |
| libsnappy | Snappy compression for the HAP codec | ✗ | ✓ |
| avisynth / vapoursynth | Script input | ✓ | ✓ |
| sdl2 | Display output device | ✓ | ✓ |

The Windows build uses `--disable-autodetect`. The Linux build leaves autodetection enabled, which can add features such as NVENC without an explicit configure flag.

## CefGlue media transcoding requirements

CefGlue's FFmpeg backend writes FLAC audio in Ogg and VP8 video with Opus audio in WebM. It encodes video in software with `-c:v libvpx`.

| Required feature | Implementation | Windows | Linux |
|---|---|:-:|:-:|
| AAC, H.264, and MP3 decoding and HLS input | Built into FFmpeg | ✓ | ✓ |
| FLAC encoding and Ogg and WebM output | Built into FFmpeg | ✓ | ✓ |
| VP8 encoding | libvpx | ✓ | ✓ |
| Opus encoding | libopus | ✓ | ✓ |

Both reference builds have the required features. Ogg/FLAC and WebM (VP8 and Opus) output were verified with the Linux app bundle.

## Original configure flags

### Windows `ffmpeg.exe`

```
--enable-gpl --enable-version3 --enable-static --disable-w32threads --disable-autodetect --enable-cairo --enable-fontconfig --enable-iconv --enable-gnutls --enable-libxml2 --enable-gmp --enable-bzlib --enable-lzma --enable-zlib --enable-libcurl --enable-libsrt --enable-libssh --enable-libzmq --enable-avisynth --enable-sdl2 --enable-vapoursynth --enable-libwebp --enable-libx264 --enable-libx265 --enable-libxvid --enable-libaom --enable-libopenjpeg --enable-libvpx --enable-mediafoundation --enable-libass --enable-libfreetype --enable-libfribidi --enable-libharfbuzz --enable-libvidstab --enable-libvmaf --enable-libzimg --enable-amf --enable-cuda-llvm --enable-cuvid --enable-dxva2 --enable-d3d11va --enable-d3d12va --enable-ffnvcodec --enable-libvpl --enable-nvdec --enable-nvenc --enable-vaapi --enable-openal --enable-libgme --enable-libopenmpt --enable-libopencore-amrwb --enable-libmp3lame --enable-libtheora --enable-libvo-amrwbenc --enable-libgsm --enable-libopencore-amrnb --enable-libopus --enable-libspeex --enable-libvorbis --enable-librubberband
```

### Linux `ffmpeg.bin`

```
--prefix=/ffbuild/prefix --pkg-config-flags=--static --pkg-config=pkg-config --cross-prefix=x86_64-ffbuild-linux-gnu- --arch=x86_64 --target-os=linux --enable-gpl --enable-version3 --disable-debug --enable-iconv --enable-zlib --enable-libxml2 --enable-libsoxr --enable-openssl --enable-libvmaf --enable-libxcb --enable-xlib --enable-fontconfig --enable-libharfbuzz --enable-libfreetype --enable-libfribidi --enable-lcms2 --enable-vulkan --enable-libdav1d --enable-libvorbis --enable-librav1e --enable-librsvg --enable-libpulse --enable-gmp --enable-lzma --enable-liblcevc-dec --enable-opencl --enable-amf --enable-libaom --enable-avisynth --enable-chromaprint --enable-libdavs2 --enable-libdvdread --enable-libdvdnav --disable-libfdk-aac --enable-ffnvcodec --enable-cuda-llvm --enable-frei0r --enable-libgme --enable-libkvazaar --enable-libaribb24 --enable-libaribcaption --enable-libass --enable-libbluray --enable-libcurl --enable-libjxl --enable-libmp3lame --enable-libopus --enable-libplacebo --enable-librist --enable-libssh --enable-libtheora --enable-libvpx --enable-libwebp --enable-libzmq --enable-lv2 --enable-libvpl --enable-openal --enable-liboapv --enable-libopencore-amrnb --enable-libopencore-amrwb --enable-libopenh264 --enable-libopenjpeg --enable-libopenmpt --enable-librubberband --disable-schannel --enable-sdl2 --enable-libsnappy --enable-libsrt --enable-libsvtav1 --enable-libtwolame --enable-libuavs3d --enable-libdrm --enable-vaapi --enable-vapoursynth --enable-libvidstab --enable-libvvenc --disable-whisper --enable-libx264 --enable-libx265 --enable-libxavs2 --enable-libxvid --enable-libzimg --disable-libzvbi --extra-cflags=-DLIBTWOLAME_STATIC --extra-cxxflags= --extra-libs='-lgomp -ldl' --extra-ldflags=-pthread --extra-ldexeflags= --cc=x86_64-ffbuild-linux-gnu-gcc --cxx=x86_64-ffbuild-linux-gnu-g++ --ar=x86_64-ffbuild-linux-gnu-gcc-ar --ranlib=x86_64-ffbuild-linux-gnu-gcc-ranlib --nm=x86_64-ffbuild-linux-gnu-gcc-nm --extra-version=20261215
```
