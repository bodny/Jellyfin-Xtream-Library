"""Publish a checked release asset in this fork's Jellyfin plugin catalog."""

from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import re
import sys

PLUGIN_GUID = "63ba5fcd-c8ce-421a-83e8-ba0b11030d53"
DESCRIPTION = (
    "Xtream Library fork for Jellyfin 12 with direct HLS catch-up, chase-play OSD, "
    "ad-skipping, trickplay, archive VOD filtering, and Magio DASH support."
)
DEFAULT_CHANGELOG = (
    "Fork release based on firestaerter3/Jellyfin-Xtream-Library v2.0.44.0 with "
    "direct HLS catch-up/VOD, chase-play OSD, automatic/manual ad-skipping, "
    "on-demand trickplay, SkipUnmatchedMovies, and Magio DASH support."
)

version, asset = sys.argv[1:]
if not re.fullmatch(r"\d+\.\d+\.\d+\.\d+", version):
    raise SystemExit("Expected a four-part numeric version")

repo = os.environ.get("GITHUB_REPOSITORY", "bodny/Jellyfin-Xtream-Library").strip()
owner = repo.split("/", 1)[0]
changelog = os.environ.get("RELEASE_CHANGELOG", "").strip() or DEFAULT_CHANGELOG
release_prefix = f"https://github.com/{repo}/releases/download/"

path = Path("repository.json")
catalog = json.loads(path.read_text(encoding="utf-8")) if path.exists() else [{
    "guid": PLUGIN_GUID,
    "name": "Xtream Library",
    "description": DESCRIPTION,
    "overview": "Xtream Live TV, catch-up and native VOD libraries",
    "owner": owner,
    "category": "LiveTV",
    "versions": [],
}]
plugin = next(p for p in catalog if p["guid"] == PLUGIN_GUID)
plugin["owner"] = owner
plugin["description"] = DESCRIPTION

entry = {
    "version": version,
    "changelog": changelog,
    "targetAbi": "12.0.0.0",
    "sourceUrl": f"{release_prefix}v{version}/jellyfin-xtream-library_{version}.zip",
    "checksum": hashlib.md5(Path(asset).read_bytes(), usedforsecurity=False).hexdigest(),
    "timestamp": datetime.now(timezone.utc).isoformat(),
}
# Keep only entries belonging to this repository so stale upstream/cvb941 releases are dropped.
existing = [
    v for v in plugin.get("versions", [])
    if v.get("version") != version and str(v.get("sourceUrl", "")).startswith(release_prefix)
]
plugin["versions"] = [entry] + existing
path.write_text(json.dumps(catalog, indent=2) + "\n", encoding="utf-8")
Path("manifest-dev.json").write_text(path.read_text(encoding="utf-8"), encoding="utf-8")
