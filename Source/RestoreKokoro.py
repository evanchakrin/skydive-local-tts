"""Opt-in build helper. Fetch and verify the speech engine and English model.

No third-party Python modules are needed. The reader never calls this file.
"""
from __future__ import annotations

import hashlib
import shutil
import sys
import tarfile
import tempfile
import time
import urllib.request
import zipfile
from pathlib import Path

from PackEnglish import pack
from PrepareKokoro import prepare

ROOT = Path(__file__).resolve().parents[1]
VERSION = "1.13.8"
MODEL = "kokoro-int8-multi-lang-v1_1"
MODEL_URL = f"https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/{MODEL}.tar.bz2"
MODEL_SHA256 = "259c9c8bc906d6078e4e0570421885dabb68b539c2f970fcbb890a58eeaf3e9c"
# Version-specific NuGet catalog SHA-512 digests and the only members we use.
NUGET = {
    "org.k2fsa.sherpa.onnx": (
        "1f00db5ce9dc40fcdb42692968ecd1018aadb1ad2667739525315625318e0880"
        "bfcde2a362c4cf198466e55849e16df2a17deacb1821fc3ee71957431efcee71",
        ["lib/net45/sherpa-onnx.dll"],
    ),
    "org.k2fsa.sherpa.onnx.runtime.win-x64": (
        "ed9a4889ec869eb8530533c3790b2ae52dfa41edf0c461c5001fc797743bceb8"
        "49edac9be1ca34a0223e658e8c0c2d69e75f53dc3a9420f4543ba838ec648a93",
        ["runtimes/win-x64/native/sherpa-onnx-c-api.dll",
         "runtimes/win-x64/native/onnxruntime.dll"],
    ),
}
MODEL_FILES = (
    "model.int8.onnx", "voices.bin", "tokens.txt", "LICENSE", "README.md",
    "espeak-ng-data/phondata", "espeak-ng-data/phonindex", "espeak-ng-data/phontab",
    "espeak-ng-data/intonations", "espeak-ng-data/en_dict",
    "espeak-ng-data/lang/gmw/en", "espeak-ng-data/lang/gmw/en-US",
)


def digest(path: Path, method: str) -> str:
    h = hashlib.new(method)
    with path.open("rb") as source:
        while chunk := source.read(1024 * 1024):
            h.update(chunk)
    return h.hexdigest()


def download(url: str, destination: Path, expected: str) -> None:
    method = "sha512" if len(expected) == 128 else "sha256"
    print("Downloading", url, flush=True)
    # Resume interrupted HTTPS transfers. Only a fully verified file is unpacked.
    for attempt in range(15):
        offset = destination.stat().st_size if destination.exists() else 0
        if offset and digest(destination, method) == expected:
            return
        headers = {"User-Agent": "SkydiveReader-Build/1.0"}
        if offset:
            headers["Range"] = f"bytes={offset}-"
        try:
            request = urllib.request.Request(url, headers=headers)
            with urllib.request.urlopen(request, timeout=90) as response:
                if not response.url.startswith("https://"):
                    raise ValueError("HTTPS is required")
                if response.status == 206:
                    if not response.headers.get("Content-Range", "").startswith(f"bytes {offset}-"):
                        raise ValueError("Unexpected download offset")
                elif response.status != 200:
                    raise ValueError("Unexpected HTTP status")
                with destination.open("ab" if response.status == 206 else "wb") as output:
                    shutil.copyfileobj(response, output, length=128 * 1024)
            if digest(destination, method) != expected:
                raise ValueError(f"Checksum mismatch for {destination.name}")
            return
        except OSError:
            if attempt == 14:
                raise
            print("Transfer interrupted, retrying...", flush=True)
            time.sleep(min(attempt + 1, 4))


def restore() -> None:
    target = ROOT / "Speech"
    if target.exists():
        raise SystemExit("Speech already exists. Use a fresh checkout to restore a new copy.")
    with tempfile.TemporaryDirectory(prefix=".voice-build-", dir=ROOT) as tmp:
        working = Path(tmp)
        speech = working / "Speech"
        speech.mkdir()
        for package, (checksum, members) in NUGET.items():
            name = f"{package}.{VERSION}.nupkg"
            url = f"https://api.nuget.org/v3-flatcontainer/{package}/{VERSION}/{name}"
            download(url, working / name, checksum)
            with zipfile.ZipFile(working / name) as archive:
                for member in members:
                    (speech / Path(member).name).write_bytes(archive.read(member))

        model_archive = working / "model.tar.bz2"
        download(MODEL_URL, model_archive, MODEL_SHA256)
        print("Preparing Maple, Sol and Vale...", flush=True)
        files = {f"{MODEL}/{name}": name for name in MODEL_FILES}
        with tarfile.open(model_archive, "r|bz2") as archive:
            for member in archive:
                if member.name not in files or not member.isfile():
                    continue
                dest = working / MODEL / files.pop(member.name)
                dest.parent.mkdir(exist_ok=True, parents=True)
                with archive.extractfile(member) as src, dest.open("wb") as out:
                    shutil.copyfileobj(src, out)
        if files:
            raise ValueError("Some required model files are missing")
        pack(working / MODEL, speech / "Kokoro")
        prepare(speech / "Kokoro")
        # Only the two derived files are needed. This is a fresh staging folder.
        (speech / "Kokoro" / "model.int8.onnx").unlink()
        speech.rename(target)
    print("Verified and prepared local speech components.")


if __name__ == "__main__":
    if sys.argv[1:] != ["--download"]:
        raise SystemExit("This optional step downloads Kokoro and sherpa-onnx. Use --download to run it.")
    if sys.version_info < (3, 10) or not __debug__:
        raise SystemExit("Run with Python 3.10 or later, without -O.")
    restore()
