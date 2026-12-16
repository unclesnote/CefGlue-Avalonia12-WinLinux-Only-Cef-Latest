#!/usr/bin/env python3
"""Prepare local FFmpeg files for the Avalonia demo on Windows or Linux x64."""

import hashlib
import json
import os
import platform
import shutil
import subprocess
import sys
import tarfile
import tempfile
from pathlib import Path
from urllib.request import urlopen


GYAN_URL = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-git-essentials.7z"
BTBN_RELEASE = "https://api.github.com/repos/FFmpeg-Builds/FFmpeg-Builds/releases/latest"
BTBN_SUFFIX = "-linux64-gpl-9.1.tar.xz"
DEBIAN_POOL = "https://deb.debian.org/debian/pool/main/g"
LIBC_URL = f"{DEBIAN_POOL}/glibc/libc6_2.41-12+deb13u5_amd64.deb"
LIBC_SHA256 = "b59b0625cd1a791375d40dab23a4d5d3d0641e3d0a773501becdc3725b7f99cf"
LIBGCC_URL = f"{DEBIAN_POOL}/gcc-14/libgcc-s1_14.2.0-19_amd64.deb"
LIBGCC_SHA256 = "3c71917b490d1a17aed43196a2787a256ecf060526cdb20216a74bedc061b150"


def download(url, work_dir, expected_sha256):
    path = work_dir / url.rsplit("/", 1)[-1]
    print(f"Downloading {path.name}...", flush=True)
    digest = hashlib.sha256()
    with urlopen(url, timeout=60) as response, path.open("wb") as output:
        for chunk in iter(lambda: response.read(1024 * 1024), b""):
            digest.update(chunk)
            output.write(chunk)
    if digest.hexdigest() != expected_sha256.lower():
        raise ValueError(f"SHA-256 mismatch for {path.name}")
    return path


def stage_windows(work_dir, bundle):
    tar = Path(os.environ["SystemRoot"]) / "System32" / "tar.exe"
    if not tar.is_file():
        raise ValueError(f"Windows tar.exe was not found at {tar}")
    with urlopen(f"{GYAN_URL}.sha256", timeout=60) as response:
        checksum = response.read().decode("ascii").strip().split()
    if not checksum:
        raise ValueError("No SHA-256 checksum for the gyan.dev archive")
    archive = download(GYAN_URL, work_dir, checksum[0])
    subprocess.run(
        [tar, "-xf", archive, "-C", bundle, "--strip-components=2", "*/bin/ffmpeg.exe"],
        check=True,
    )
    return bundle / "ffmpeg.exe"


def stage_linux(work_dir, bundle):
    with urlopen(BTBN_RELEASE, timeout=60) as response:
        assets = json.load(response)["assets"]
    asset = next((entry for entry in assets if entry["name"].endswith(BTBN_SUFFIX)), None)
    if asset is None or not (asset.get("digest") or "").startswith("sha256:"):
        raise ValueError(f"No BtbN release asset with a SHA-256 for {BTBN_SUFFIX}")
    checksum = asset["digest"].removeprefix("sha256:")
    archive = download(asset["browser_download_url"], work_dir, checksum)
    ffmpeg_binary = bundle / "ffmpeg.bin"
    with tarfile.open(archive, "r:xz") as build:
        member_name = f"{archive.name.removesuffix('.tar.xz')}/bin/ffmpeg"
        with build.extractfile(member_name) as source, ffmpeg_binary.open("wb") as output:
            shutil.copyfileobj(source, output)

    packages = work_dir / "debian"
    for url, checksum in ((LIBC_URL, LIBC_SHA256), (LIBGCC_URL, LIBGCC_SHA256)):
        package = download(url, work_dir, checksum)
        subprocess.run(["dpkg-deb", "-x", package, packages], check=True)

    glibc = bundle / "glibc"
    glibc.mkdir(mode=0o755)
    libraries = packages / "usr" / "lib" / "x86_64-linux-gnu"
    for name in (
        "ld-linux-x86-64.so.2", "libc.so.6", "libm.so.6", "libmvec.so.1",
        "libdl.so.2", "librt.so.1", "libpthread.so.0", "libresolv.so.2", "libgcc_s.so.1",
    ):
        shutil.copy(libraries / name, glibc / name)
    shutil.copy(packages / "usr/share/doc/libc6/copyright", glibc / "COPYRIGHT-glibc")

    launcher = bundle / "ffmpeg"
    launcher.write_text(
        '#!/bin/sh\n'
        'case "$0" in\n'
        '    */*) d=${0%/*} ;;\n'
        '    *) d=. ;;\n'
        'esac\n'
        'exec "$d/glibc/ld-linux-x86-64.so.2" --library-path "$d/glibc" "$d/ffmpeg.bin" "$@"\n',
        encoding="ascii",
        newline="\n",
    )
    for path in (launcher, ffmpeg_binary, glibc / "ld-linux-x86-64.so.2"):
        path.chmod(0o755)
    return launcher


def main():
    system = platform.system()
    if system not in ("Windows", "Linux") or platform.machine().lower() not in ("amd64", "x86_64"):
        raise ValueError("This script supports Windows x64 and Linux x64.")
    if system == "Linux" and shutil.which("dpkg-deb") is None:
        raise ValueError("Install dpkg-deb to unpack the Debian glibc packages.")

    root = Path(__file__).resolve().parent
    resources = root / "Resources" / "ffmpeg"
    resources.mkdir(parents=True, exist_ok=True)
    destination = resources / system.lower()
    with tempfile.TemporaryDirectory(prefix=".download-", dir=resources) as temporary_dir:
        work_dir = Path(temporary_dir)
        bundle = work_dir / "bundle"
        bundle.mkdir()
        executable = stage_windows(work_dir, bundle) if system == "Windows" else stage_linux(work_dir, bundle)
        subprocess.run([executable, "-version"], check=True)

        # Keep the previous installation available if the directory swap fails.
        previous = resources / f"{work_dir.name}-previous"
        try:
            if destination.exists():
                destination.rename(previous)
            bundle.rename(destination)
        finally:
            if previous.exists():
                if destination.exists():
                    shutil.rmtree(previous)
                else:
                    previous.rename(destination)

    print(f"Saved: {destination}")
    print("Rebuild or publish CefGlue.Demo.Avalonia to include the bundle.")


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, KeyError, tarfile.TarError, subprocess.CalledProcessError) as error:
        print(f"FFmpeg setup failed: {error}", file=sys.stderr)
        sys.exit(1)
