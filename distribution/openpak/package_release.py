#!/usr/bin/env python3
"""Package a published Ryujinx-OpenPak build without the portable folder."""
import os
import shutil
import subprocess
import sys
import tarfile
import tempfile
import time
import zipfile

if len(sys.argv) < 2 or sys.argv[1] not in ("windows", "linux"):
    raise SystemExit("usage: package_release.py <windows|linux> [x64|arm64] [version]")

platform = sys.argv[1]
arch = sys.argv[2] if len(sys.argv) >= 3 else "x64"
version = sys.argv[3] if len(sys.argv) >= 4 else ""
if arch not in ("x64", "arm64"):
    raise SystemExit("arch must be x64 or arm64")

rid = {"windows": "win", "linux": "linux"}[platform]
publish_dir = os.environ.get("PUBLISH_DIR") or os.path.join("publish", f"{rid}-{arch}")
excluded = {"portable", "openpak_client_id.txt", "openpak_env.txt", "openpak_baas.pem"}


def files_in(base):
    result = []
    for name in sorted(os.listdir(base)):
        if name in excluded or name.endswith(".ryuold") or name.endswith(".pdb"):
            continue
        result.append(name)
    return result


def add_tree(archive, base, prefix="", executables=set()):
    for name in sorted(os.listdir(base)):
        if name in excluded or name.endswith(".ryuold") or name.endswith(".pdb"):
            continue

        full = os.path.join(base, name)
        archive_name = prefix + name

        if os.path.isdir(full):
            info = zipfile.ZipInfo(archive_name + "/")
            info.external_attr = (0o40755 << 16) | 0x10
            info.date_time = time.localtime(os.path.getmtime(full))[:6]
            archive.writestr(info, b"")
            add_tree(archive, full, archive_name + "/", executables)
        else:
            info = zipfile.ZipInfo(archive_name)
            info.date_time = time.localtime(os.path.getmtime(full))[:6]
            info.external_attr = (0o100755 if name in executables else 0o100644) << 16
            info.compress_type = zipfile.ZIP_DEFLATED
            with open(full, "rb") as handle:
                archive.writestr(info, handle.read())


def write_zip(output_name):
    with zipfile.ZipFile(output_name, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as archive:
        add_tree(archive, publish_dir)
        if os.path.isfile("README.txt"):
            info = zipfile.ZipInfo("README.txt")
            info.external_attr = 0o100644 << 16
            info.compress_type = zipfile.ZIP_DEFLATED
            with open("README.txt", "rb") as handle:
                archive.writestr(info, handle.read())
    print(output_name, os.path.getsize(output_name))


def write_tar(output_name, mode):
    executables = {"Ryujinx", "Ryujinx.sh"}
    with tarfile.open(output_name, mode) as archive:
        for name in files_in(publish_dir):
            full = os.path.join(publish_dir, name)
            info = archive.gettarinfo(full, arcname=name)
            info.uid = info.gid = 0
            info.uname = info.gname = "root"
            if name in executables:
                info.mode = 0o755
            elif info.isfile():
                info.mode = 0o644
            if info.isfile():
                with open(full, "rb") as handle:
                    archive.addfile(info, handle)
            else:
                archive.addfile(info)
        if os.path.isfile("README.txt"):
            info = archive.gettarinfo("README.txt", arcname="README.txt")
            info.uid = info.gid = 0
            info.uname = info.gname = "root"
            info.mode = 0o644
            with open("README.txt", "rb") as handle:
                archive.addfile(info, handle)
    print(output_name, os.path.getsize(output_name))


def write_7z(output_name):
    sevenzip = os.environ.get("SEVEN_ZIP") or shutil.which("7z") or shutil.which("7z.exe")
    if not sevenzip and os.path.isfile(r"C:\Program Files\7-Zip\7z.exe"):
        sevenzip = r"C:\Program Files\7-Zip\7z.exe"
    if not sevenzip:
        raise SystemExit("7z was not found; set SEVEN_ZIP to its path")

    with tempfile.TemporaryDirectory() as stage:
        names = []
        for name in files_in(publish_dir):
            shutil.copy2(os.path.join(publish_dir, name), os.path.join(stage, name))
            names.append(name)
        if os.path.isfile("README.txt"):
            shutil.copy2("README.txt", os.path.join(stage, "README.txt"))
            names.append("README.txt")
        names.sort()
        output_abs = os.path.abspath(output_name)
        subprocess.run([sevenzip, "a", "-t7z", "-mx=9", output_abs, *names], cwd=stage, check=True)
    print(output_name, os.path.getsize(output_name))


if platform == "windows":
    output_zip = f"OpenPak-Ryujinx-Windows-{arch}.zip"
    write_zip(output_zip)
    write_7z(f"OpenPak-Ryujinx-Windows-{arch}.7z")
else:
    write_zip(f"OpenPak-Ryujinx-Linux-{arch}.zip")
    suffix = f"-{version}" if version else ""
    write_tar(f"OpenPak-Ryujinx-Linux-{arch}{suffix}.tar.gz", "w:gz")
    write_tar(f"OpenPak-Ryujinx-Linux-{arch}{suffix}.tar.xz", "w:xz")
