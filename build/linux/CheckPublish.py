"""Check the packaged runtimes, release metadata and build path privacy."""

import json
import os
from pathlib import Path
import sys


app = Path(sys.argv[1])
version, repository, key = sys.argv[2:]
for folder, name in [(app, "Daunloader"), (app / "PluginHost", "Daunloader.PluginHost")]:
    for file in [name, name + ".dll", "libcoreclr.so", "libhostfxr.so", "libhostpolicy.so"]:
        if not (folder / file).is_file():
            sys.exit(f"Missing {name} file {file}")
    deps = json.loads((folder / (name + ".deps.json")).read_text())
    if not deps["runtimeTarget"]["name"].endswith("/linux-x64"):
        sys.exit(f"Wrong runtime for {name}")
    if name == "Daunloader" and f"{name}/{version}" not in deps["libraries"]:
        sys.exit("Unexpected desktop version")

desktop = (app / "Daunloader.dll").read_bytes()
if repository and (repository.encode() not in desktop or key.encode() not in desktop):
    sys.exit("Missing release metadata")

paths = [str(Path(__file__).resolve().parents[2]), str(Path.home()), str(app),
         os.getenv("RUNNER_WORKSPACE", ""), os.getenv("NUGET_PACKAGES", "")]
markers = [path for path in paths if len(path) > 5] + [
    "-----BEGIN PRIVATE KEY-----", "-----BEGIN EC PRIVATE KEY-----",
    "-----BEGIN RSA PRIVATE KEY-----", "-----BEGIN ENCRYPTED PRIVATE KEY-----"]
patterns = [marker.encode(encoding) for marker in markers for encoding in ("utf-8", "utf-16le")]
for file in app.rglob("*"):
    lower = file.name.lower()
    if lower.endswith((".pdb", ".exe")) or "webview2" in lower or lower.startswith(("avalonia.win32", "win-")):
        sys.exit(f"Unexpected file in Linux publish: {file.name}")
    if file.is_file() and file.name.startswith("Daunloader"):
        data = file.read_bytes()
        if any(pattern in data for pattern in patterns):
            sys.exit(f"Build path or private key material in {file.name}")
