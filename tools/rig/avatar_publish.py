"""Explicit developer publish. Python 3.10+, Windows, Git and .NET 8 SDK.
Run: python tools/rig/avatar_publish.py --publish-local-avatarpeer
The rig can call publish() immediately before its existing host flow and carry
the returned immutable receipt in memory. This module starts no host or bot.
"""
import argparse
import ctypes
from dataclasses import dataclass
import hashlib
import json
import mmap
from pathlib import Path
import os
import re
import stat
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[2]
PROJECT = "tools/wo121/avatarpeer/AvatarPeer.csproj"


@dataclass(frozen=True)
class Receipt:
    commit: str
    build_id: str
    manifest_sha256: str


def plain(path):
    info = path.lstat()
    if stat.S_ISLNK(info.st_mode) or getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
        raise ValueError(f"link or reparse point: {path.name}")
    return info


def git(*args, repo=ROOT):
    return subprocess.check_output(["git", "-C", str(repo), *args], text=True).strip()


def stage_root():
    # CSIDL_LOCAL_APPDATA, independent of UI arguments and environment overrides.
    buf = ctypes.create_unicode_buffer(32768)
    if ctypes.windll.shell32.SHGetFolderPathW(None, 28, None, 0, buf):
        raise RuntimeError("LocalApplicationData unavailable")
    root = Path(buf.value) / "KCT-Dev" / "AvatarPeer" / "v1"
    if not root.is_absolute() or root.anchor.startswith("\\\\"):
        raise ValueError("local absolute staging directory required")
    for directory in [*reversed(root.parents), root]:
        directory.mkdir(exist_ok=True)
        if not stat.S_ISDIR(plain(directory).st_mode):
            raise ValueError("invalid staging directory")
    return root


def publish():
    if os.name != "nt":
        raise RuntimeError("the local developer publisher requires Windows")
    commit = git("rev-parse", "HEAD")
    stamp = ROOT / "BUILD_ID"
    stamp_info = plain(stamp)
    if not stat.S_ISREG(stamp_info.st_mode) or stamp_info.st_size > 40:
        raise ValueError("invalid BUILD_ID file")
    build_id = stamp.read_bytes().decode("ascii")
    if not re.fullmatch(re.escape(git("rev-parse", "--short=7", "HEAD")) + r"-[0-9]{10}", build_id):
        raise ValueError("expected a clean BUILD_ID for this commit")
    if git("status", "--porcelain", "--untracked-files=no"):
        raise ValueError("commit tracked changes before publishing")
    staging = stage_root()
    with tempfile.TemporaryDirectory(dir=staging) as tmp:
        work = Path(tmp)
        source = work / "source"
        out = work / "publish"
        # Only committed inputs enter the build; local configs and previous obj/bin stay behind.
        subprocess.run(["git", "clone", "--quiet", "--no-local", "--no-checkout",
                        str(ROOT), str(source)], check=True)
        git("checkout", "--quiet", "--detach", commit, repo=source)
        (source / "BUILD_ID").write_bytes(build_id.encode("ascii"))
        subprocess.run(["dotnet", "publish", PROJECT, "-c", "Release", "-r", "win-x64",
                        "--self-contained", "true", "-o", str(out),
                        "-p:PublishSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=true", "-p:DebugType=None", "-p:DebugSymbols=false",
                        "-p:KcdMpBuildId=" + build_id], cwd=source, check=True)
        plain(out)
        files = {entry.name: entry for entry in out.iterdir()}
        # The second executable project emits its own SDK runtimeconfig sidecar.
        # Staging selects only AvatarPeer's self-contained apphost.
        if set(files) != {"AvatarPeer.exe", "KcdMpClient.runtimeconfig.json"}:
            raise ValueError("unexpected win-x64 publish outputs")
        for item in files.values():
            info = plain(item)
            if not stat.S_ISREG(info.st_mode) or info.st_nlink != 1 or info.st_size == 0:
                raise ValueError(f"invalid publish output: {item.name}")
        exe = files["AvatarPeer.exe"]
        info = plain(exe)
        binaries = source / Path(PROJECT).parent / "bin/Release/net8.0/win-x64"
        # Uncompressed .NET 8 bundle. Verify the exact compiled bytes and
        # AssemblyMetadataAttribute's serialized (key, value) in each KCT assembly.
        value = build_id.encode("ascii")
        attribute = b"\x01\x00\x0cKcdMpBuildId" + bytes([len(value)]) + value + b"\x00\x00"
        with exe.open("rb") as stream, mmap.mmap(stream.fileno(), 0, access=mmap.ACCESS_READ) as bundle:
            for name in ("AvatarPeer", "KcdMpClient", "KcdMp.Protocol", "KcdMp.LogPack", "KcdMp.Steam"):
                assembly = (binaries / (name + ".dll")).read_bytes()
                if assembly.count(attribute) != 1 or bundle.find(assembly) < 0:
                    raise ValueError(f"missing bundled assembly or mismatched build stamp: {name}")
        digest = hashlib.sha256()
        with exe.open("rb") as stream:
            for chunk in iter(lambda: stream.read(1024 * 1024), b""):
                digest.update(chunk)
        manifest = {"schema": 1, "product": "AvatarPeer", "rid": "win-x64",
                    "commit": commit, "build_id": build_id, "files": [
                        {"path": exe.name, "bytes": info.st_size, "sha256": digest.hexdigest()}]}
        data = json.dumps(manifest, sort_keys=True, separators=(",", ":")).encode("ascii")
        receipt = Receipt(commit, build_id, hashlib.sha256(data).hexdigest())
        payload = work / "payload"
        payload.mkdir()
        exe.rename(payload / exe.name)
        with (payload / "manifest.json").open("xb") as stream:
            stream.write(data)
        # Windows rename fails if the destination already exists. Never replace an active artifact.
        destination = staging / receipt.manifest_sha256
        if os.path.lexists(destination):
            raise FileExistsError("artifact destination already occupied")
        payload.rename(destination)
        return receipt


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--publish-local-avatarpeer", action="store_true", required=True)
    parser.parse_args()
    print(json.dumps(vars(publish()), sort_keys=True))
