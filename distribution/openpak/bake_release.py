#!/usr/bin/env python3
"""Stamp release version and optional OpenPak client identity into a build checkout."""
import io
import os
import sys

if len(sys.argv) < 3:
    raise SystemExit("usage: bake_release.py <version> <git_hash> [release|nightly]")

version = sys.argv[1]
git_hash = sys.argv[2][:7]
channel = sys.argv[3].strip().lower() if len(sys.argv) >= 4 else "release"
if channel not in ("release", "nightly"):
    raise SystemExit("channel must be release or nightly")
client_id = os.environ.get("OPENPAK_OFFICIAL_CLIENT_ID", "").strip()
pending = []

pending.append((
    "src/Ryujinx.Common/ReleaseInformation.cs",
    '''        private const string BuildVersion = "%%RYUJINX_BUILD_VERSION%%";
        private const string BuildGitHash = "%%RYUJINX_BUILD_GIT_HASH%%";
        private const string ReleaseChannelName = "%%RYUJINX_TARGET_RELEASE_CHANNEL_NAME%%";
        private const string ConfigFileName = "%%RYUJINX_CONFIG_FILE_NAME%%";''',
    f'''        private const string BuildVersion = "{version}";
        private const string BuildGitHash = "{git_hash}";
        private const string ReleaseChannelName = "{channel}";
        private const string ConfigFileName = "Config.json";''',
))

if client_id:
    pending.append((
        "src/Ryujinx.Common/OpenPakAppSecrets.cs",
        None,
        f'''namespace Ryujinx.Ava.Common
{{
    public static class OpenPakAppSecrets
    {{
        public const string AppToken = "{client_id}";
    }}
}}
''',
    ))

for path, old, new in pending:
    if old is not None:
        with io.open(path, encoding="utf-8") as handle:
            text = handle.read()
        if text.count(old) != 1:
            raise SystemExit(f"bake failed: expected one version block in {path}")
        new = text.replace(old, new)

    with io.open(path, "w", encoding="utf-8", newline="") as handle:
        handle.write(new)

print(f"stamped {version} ({git_hash})")
