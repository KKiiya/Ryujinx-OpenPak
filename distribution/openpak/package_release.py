#!/usr/bin/env python3
"""Package a published Ryujinx-OpenPak build without the portable folder."""
import os
import sys
import time
import zipfile

if len(sys.argv) != 2 or sys.argv[1] not in ("windows", "linux"):
    raise SystemExit("usage: package_release.py <windows|linux>")

platform = sys.argv[1]
publish_dir = os.path.join("publish", "win-x64" if platform == "windows" else "linux-x64")
output_name = (
    "OpenPak-Ryujinx-Windows-x64.zip"
    if platform == "windows"
    else "OpenPak-Ryujinx-Linux-x64.zip"
)
executables = {"Ryujinx", "Ryujinx.sh"} if platform == "linux" else set()
excluded = {"portable", "openpak_client_id.txt", "openpak_env.txt", "openpak_baas.pem"}


def add_tree(archive, base, prefix=""):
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
            add_tree(archive, full, archive_name + "/")
        else:
            info = zipfile.ZipInfo(archive_name)
            info.date_time = time.localtime(os.path.getmtime(full))[:6]
            info.external_attr = (0o100755 if name in executables else 0o100644) << 16
            info.compress_type = zipfile.ZIP_DEFLATED
            with open(full, "rb") as handle:
                archive.writestr(info, handle.read())


with zipfile.ZipFile(output_name, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as archive:
    add_tree(archive, publish_dir)

    readme = "README.txt"
    if os.path.isfile(readme):
        info = zipfile.ZipInfo(readme)
        info.external_attr = 0o100644 << 16
        info.compress_type = zipfile.ZIP_DEFLATED
        with open(readme, "rb") as handle:
            archive.writestr(info, handle.read())

print(output_name, os.path.getsize(output_name))
