"""Hash the reviewed source and local inputs without recording private paths."""
import hashlib
import io
import json
import os
import platform
import subprocess
import tarfile
import zipfile
import zlib
from pathlib import Path
from tooling import ROOT, managed_path

RECORD = ROOT / "package/validated-build.json"
COMPAT_DLL_MEMBER = "BepInEx/plugins/CrossModCompat/CrossModCompat.dll"
def sha(data):
    return hashlib.sha256(data).hexdigest()

def sources(root=ROOT):
    names = subprocess.check_output(["git", "ls-files", "-z", "--cached", "--others", "--exclude-standard"], cwd=root).decode().split("\0")
    files = {}
    for name in sorted(set(names)):
        path = root / name
        if not name or name == "package/validated-build.json" or not path.is_file():
            continue
        files[name] = sha(path.read_bytes())
    return files

def committed_sources(root, rev):
    """Hash a commit's files as a checkout would write them, ignoring the working tree."""
    archive = subprocess.check_output(["git", "archive", "--format=tar", rev], cwd=root)
    with tarfile.open(fileobj=io.BytesIO(archive)) as tar:
        return {member.name: sha(tar.extractfile(member).read()) for member in tar.getmembers()
                if member.isfile() and member.name != "package/validated-build.json"}

def compat_record(root, rev, dll_hash):
    commit = subprocess.check_output(["git", "rev-parse", rev + "^{commit}"], cwd=root, text=True).strip()
    manifest = json.loads(subprocess.check_output(["git", "show", rev + ":package/manifest.json"], cwd=root))
    if manifest.get("name") != "CrossModCompat":
        raise RuntimeError("Expected CrossModCompat manifest at " + rev + ".")
    version = manifest["version_number"]
    files = committed_sources(root, rev)
    record = {"pluginGUID": manifest["name"], "version": version, "commit": commit, "sha256": dll_hash,
              "sourceSha256": sha(json.dumps(files, sort_keys=True).encode())}
    archive_path = root / "dist" / f"CrossModCompat-{version}.zip"
    if archive_path.is_file():
        with zipfile.ZipFile(archive_path) as archive:
            packaged_hash = sha(archive.read(COMPAT_DLL_MEMBER))
        if packaged_hash != dll_hash:
            raise RuntimeError("CrossModCompat candidate differs from its packaged archive for " + version + " at " + rev + ".")
        record["packageSha256"] = sha(archive_path.read_bytes())
    return record

def record(mods, client, server):
    files = sources()
    inputs = {}
    for role, game in [("client", client), ("server", server)]:
        for path in sorted(managed_path(game).glob("*.dll")):
            inputs[role + "/Managed/" + path.name] = sha(path.read_bytes())
        runtime = game / "MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll"
        inputs[role + "/Mono/mono-2.0-bdwgc.dll"] = sha(runtime.read_bytes())
    for filename in ["BepInEx.dll", "0Harmony.dll", "Mono.Cecil.dll", "MonoMod.Utils.dll"]:
        inputs[filename] = sha((mods / "BepInEx/core" / filename).read_bytes())
    for filename in ["ImpactfulSkills.dll", "ValheimPerformanceOptimizations.dll", "ValheimCommunityPatch.dll", "Jotunn.dll"]:
        matches = list((mods / "BepInEx/plugins").rglob(filename))
        if len(matches) != 1:
            raise RuntimeError("Expected exactly one audited test input: " + filename)
        inputs[filename] = sha(matches[0].read_bytes())
    inputs["ValheimTune.dll"] = sha((Path(os.environ["SERVERBOUND_VENDOR_PATH"]) / "tune.dll").read_bytes())
    inputs["CrossModCompat.dll"] = sha(Path(os.environ["SERVERBOUND_COMPAT_PATH"]).read_bytes())
    odin = os.environ.get("SERVERBOUND_ODINSHIP_DLL")
    odin_matches = [Path(odin)] if odin else list((mods / "BepInEx/plugins").rglob("OdinShip.dll"))
    if len(odin_matches) > 1:
        raise RuntimeError("Expected at most one audited OdinShip input.")
    if odin_matches:
        inputs["OdinShip.dll"] = sha(odin_matches[0].read_bytes())
    compat = compat_record(Path(os.environ.get("SERVERBOUND_COMPAT_REPO", ROOT.parent / "CrossModCompat")),
                           os.environ.get("SERVERBOUND_COMPAT_REF", "HEAD"), inputs["CrossModCompat.dll"])
    evidence = json.loads((ROOT / "local-audit/test-results.json").read_text())
    dll_hash = sha((ROOT / "bin/Release/Serverbound.dll").read_bytes())
    startup = []
    for role in ("smoke-standalone", "smoke-skills", "smoke-vcp", "smoke-profile"):
        runtime = ROOT / "local-audit" / role
        result = json.loads((runtime / "result.json").read_text())
        if not result["ready"] or result["exitCode"] != 0 or result["dllSha256"] != dll_hash:
            raise RuntimeError("Refresh native startup for the exact candidate: " + role)
        if sha((runtime / "BepInEx/plugins/Serverbound/Serverbound.dll").read_bytes()) != dll_hash:
            raise RuntimeError("Native startup captured a different Serverbound DLL: " + role)
        for path in sorted(managed_path(server).glob("*.dll")):
            captured = managed_path(runtime) / path.name
            if not captured.is_file() or sha(captured.read_bytes()) != inputs["server/Managed/" + path.name]:
                raise RuntimeError("Native startup used different game inputs: " + role + "/" + path.name)
        if sha((runtime / "MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll").read_bytes()) != inputs["server/Mono/mono-2.0-bdwgc.dll"]:
            raise RuntimeError("Native startup used a different Mono runtime: " + role)
        for filename in ("BepInEx.dll", "0Harmony.dll", "Mono.Cecil.dll", "MonoMod.Utils.dll"):
            if sha((runtime / "BepInEx/core" / filename).read_bytes()) != inputs[filename]:
                raise RuntimeError("Native startup used different loader inputs: " + role + "/" + filename)
        vendors = {"smoke-skills": ("ImpactfulSkills.dll", "Jotunn.dll"),
                   "smoke-vcp": ("ValheimCommunityPatch.dll", "Jotunn.dll"),
                   "smoke-profile": ("ImpactfulSkills.dll", "ValheimPerformanceOptimizations.dll",
                                     "ValheimCommunityPatch.dll", "Jotunn.dll", "CrossModCompat.dll")}
        for filename in vendors.get(role, ()):
            captured = list((runtime / "BepInEx/plugins").rglob(filename))
            if len(captured) != 1 or sha(captured[0].read_bytes()) != inputs[filename]:
                raise RuntimeError("Native startup used different optional inputs: " + role + "/" + filename)
        if role == "smoke-profile" and "OdinShip.dll" in inputs:
            captured = list((runtime / "BepInEx/plugins").rglob("OdinShip.dll"))
            if len(captured) != 1 or sha(captured[0].read_bytes()) != inputs["OdinShip.dll"]:
                raise RuntimeError("Native startup used a different OdinShip input.")
        result["logSha256"] = sha((runtime / "BepInEx/LogOutput.log").read_bytes())
        startup.append(result)
    manifest = json.loads((ROOT / "package/manifest.json").read_text())
    data = {"pluginGUID": "org.serverbound.valheim", "version": manifest["version_number"],
            "upstreamCommit": "92591fd02b6aee19b31689479ae886be28771dfa",
            "sdk": subprocess.check_output(["dotnet", "--version"], cwd=ROOT, text=True).strip(),
            "packagingRuntime": {"python": platform.python_version(), "zlib": zlib.ZLIB_RUNTIME_VERSION},
            "sourceFiles": files, "sourceSha256": sha(json.dumps(files, sort_keys=True).encode()),
            "dllSha256": dll_hash,
            "inputs": inputs, "offlineTests": evidence, "cleanRebuildIdentical": True,
            "coordinatedCrossModCompat": compat,
            "nativeStartup": startup, "multiplayerAccepted": False, "performanceMeasured": False,
            "releaseScope": "Serverbound " + manifest["version_number"] + " release with incomplete multiplayer and performance acceptance",
            "followUp": ["Multiplayer acceptance matrix", "Extended multiplayer and optional-mod performance acceptance"]}
    gameplay = ROOT / "package/native-gameplay.json"
    if gameplay.is_file():
        data["nativeGameplay"] = json.loads(gameplay.read_text())
        if data["nativeGameplay"]["dllSha256"] != dll_hash:
            raise RuntimeError("Native gameplay evidence targets a different DLL. Refresh it or remove obsolete evidence before claiming a new candidate.")
    performance = ROOT / "package/native-performance.json"
    if performance.is_file():
        data["nativePerformance"] = json.loads(performance.read_text())
        if data["nativePerformance"]["dllSha256"] != dll_hash:
            raise RuntimeError("Native performance evidence targets a different DLL. Refresh it or remove obsolete evidence before claiming a new candidate.")
        if any(inputs.get(name) != value for name, value in data["nativePerformance"]["nativeInputs"].items()):
            raise RuntimeError("Native performance evidence used different game/Mono inputs.")
        data["performanceMeasured"] = True
        data["performanceAccepted"] = data["nativePerformance"]["performanceAccepted"]
    RECORD.parent.mkdir(exist_ok=True)
    RECORD.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")

def verify():
    data = json.loads(RECORD.read_text())
    if sources() != data["sourceFiles"]:
        raise RuntimeError("Source changed since validation. Rebuild and rerun the suite.")
    if sha((ROOT / "bin/Release/Serverbound.dll").read_bytes()) != data["dllSha256"]:
        raise RuntimeError("DLL changed since validation.")
    return data
