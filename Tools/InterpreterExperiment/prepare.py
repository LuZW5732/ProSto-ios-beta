from pathlib import Path
import argparse
import hashlib
import json
import os
import re
import shutil
import subprocess
import tempfile
import zipfile

SDK = "https://github.com/focus-creative-games/hybridclr_unity.git#0642726469f34319f27131237784dd37e1784fc5"
SAMPLE = "22c21e0671dd7ee531ca17d93060cda1bf53d8bc00ba62e15620a56fb5355501"
REPUTATION_SAMPLE = "5b748ee68f0184fe26950db4b4d0e1fc1668bf1cc2d5e0221cf9583e10f5a979"
PURCHASE_SAMPLE = "803dbaea9568a78eb00e53a6dd4da1aead87038ab7c45f2bef9bd45724e7b4bd"


def resolve_commit_suffix(repo_root):
    sha = os.environ.get("GITHUB_SHA", "").strip()
    if not sha:
        try:
            sha = subprocess.check_output(
                ["git", "-C", str(repo_root), "rev-parse", "HEAD"],
                text=True,
                stderr=subprocess.DEVNULL,
            ).strip()
        except Exception:
            sha = ""
    sha = re.sub(r"[^0-9a-fA-F]", "", sha)
    return sha[-4:].lower() if len(sha) >= 4 else ""


def stamp_build_version(repo_root, unity_project):
    suffix = resolve_commit_suffix(repo_root)
    if not suffix:
        return
    targets = [
        (
            unity_project / "Assets/Scripts/Assembly-CSharp/PlayerStore.cs",
            r'(public\s+const\s+string\s+PORT_DISPLAY_VERSION\s*=\s*"[^"()]+)"',
            rf'\1({suffix})"',
        ),
        (
            unity_project / "Assets/Editor/PSLauncher.mm.txt",
            r'(static\s+NSString\s+\*const\s+PSVersion\s*=\s*@"[^"()]+)"',
            rf'\1({suffix})"',
        ),
    ]
    for path, pattern, replacement in targets:
        if not path.is_file():
            continue
        text = path.read_text(encoding="utf-8")
        updated, count = re.subn(pattern, replacement, text, count=1)
        if count != 1:
            raise RuntimeError(f"Could not stamp build version suffix in {path}")
        path.write_text(updated, encoding="utf-8")
    print(f"Stamped build version suffix: ({suffix})")


def prepare(destination, dll, sdk_checkout=None, reputation_dll=None, purchase_dll=None):
    tools = Path(__file__).resolve().parent.parent
    project = tools.parent / "UnityProject"
    destination = destination.resolve()
    if project == destination or project in destination.parents:
        raise ValueError("Choose a new directory outside UnityProject")
    fixtures = [
        ("ShutterEvents", dll, SAMPLE),
        ("ReputationPop", reputation_dll, REPUTATION_SAMPLE),
        ("PurchaseStayCounter", purchase_dll, PURCHASE_SAMPLE),
    ]
    fixtures = [(name, path, digest) for name, path, digest in fixtures if path is not None]
    for name, path, digest in fixtures:
        if hashlib.sha256(path.read_bytes()).hexdigest() != digest:
            raise ValueError(f"Unexpected Workshop DLL for {name}")
    destination.mkdir(parents=True, exist_ok=False)
    copy = destination / "UnityProject"
    for folder in ("Assets", "Packages", "ProjectSettings"):
        shutil.copytree(project / folder, copy / folder)
    stamp_build_version(tools.parent, copy)
    # The game and woven UI assemblies share one hook runtime with no Unity dependencies.
    runtime = copy / "Assets/PortModRuntime"
    runtime.mkdir()
    hooks = copy / "Assets/Scripts/Assembly-CSharp/PortMods/Runtime/StaticModHooks.cs"
    hooks.rename(runtime / hooks.name)
    hooks_meta = hooks.with_suffix(".cs.meta")
    if hooks_meta.exists():
        hooks_meta.rename(runtime / hooks_meta.name)
    (runtime / "PortModRuntime.asmdef").write_text(json.dumps({
        "name": "PortModRuntime",
        "rootNamespace": "ProbablyStolen.Port.Mods",
        "references": [],
        "includePlatforms": [],
        "excludePlatforms": [],
        "allowUnsafeCode": False,
        "overrideReferences": False,
        "precompiledReferences": [],
        "autoReferenced": True,
        "defineConstraints": [],
        "versionDefines": [],
        "noEngineReferences": True,
    }, indent=2) + "\n", encoding="utf-8")
    (runtime / "link.xml").write_text(
        '<linker>\n  <assembly fullname="PortModRuntime" preserve="all" />\n</linker>\n',
        encoding="utf-8")
    # The isolated iOS experiment uses a static Harmony ABI with the same
    # assembly identity. Do not import the desktop Harmony plug-in alongside it.
    for name in ("0Harmony.dll", "0Harmony.dll.meta"):
        (copy / "Assets/Plugins" / name).unlink(missing_ok=True)
    shutil.copytree(tools / "InterpreterExperiment/HarmonyAbi", copy / "Assets/PortHarmonyAbi")
    # Use the same on-disk package layout as the Mac experiment. The installer's
    # build tools read files beneath Packages/com.code-philosophy.hybridclr.
    url, revision = SDK.split("#")
    with tempfile.TemporaryDirectory() as temp:
        if sdk_checkout is None:
            sdk_checkout = Path(temp) / "sdk"
            subprocess.run(["git", "clone", "--quiet", "--depth", "1", "--branch", "v8.5.0",
                            url, str(sdk_checkout)], check=True)
        archive = Path(temp) / "sdk.zip"
        subprocess.run(["git", "-C", str(sdk_checkout), "archive", "--format=zip",
                        "-o", str(archive), revision], check=True)
        with zipfile.ZipFile(archive) as package:
            package.extractall(copy / "Packages/com.code-philosophy.hybridclr")
    manifest = copy / "Packages/manifest.json"
    settings = json.loads(manifest.read_text(encoding="utf-8-sig"))
    settings["dependencies"]["com.code-philosophy.hybridclr"] = "8.5.0"
    manifest.write_text(json.dumps(settings, indent=2) + "\n", encoding="utf-8")
    with (copy / "Assets/csc.rsp").open("a", encoding="utf-8") as rsp:
        rsp.write("\n-define:PROSTO_INTERP\n")
        # Unity's .NET Framework profile does not reference these anchor libraries by default.
        for name in ("System.Data", "System.Net.Http", "System.Numerics",
                     "System.IO.Compression", "System.IO.Compression.FileSystem"):
            rsp.write(f"-r:{name}.dll\n")
    # Input for bridge generation only. This directory is outside player assets.
    refs = copy / "WorkshopReference"
    refs.mkdir()
    for name, path, _ in fixtures:
        fixture = refs / name
        fixture.mkdir()
        shutil.copyfile(path, fixture / f"{name}.dll")
        shutil.copyfile(path.parent / "manifest.xml", fixture / "manifest.xml")
        localization = path.parent / "Localization"
        if localization.is_dir():
            shutil.copytree(localization, fixture / "Localization")
    for name in ("PortInterpreterBuild.cs", "WorkshopBindingCheck.cs",
                 "PortIlWeaver.cs", "PortIlHookBuildProcessor.cs"):
        shutil.copyfile(tools / "InterpreterExperiment" / name, copy / "Assets/Editor" / name)
    scripts = destination / "Tools"
    scripts.mkdir()
    shutil.copy2(tools / "build-ios-local.sh", scripts)
    shutil.copy2(tools / "InterpreterExperiment/build.sh", scripts)
    print(destination)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("destination", type=Path)
    parser.add_argument("dll", type=Path)
    parser.add_argument("--sdk-checkout", type=Path, help="Existing clone containing the pinned SDK commit")
    parser.add_argument("--reputation-dll", type=Path, help="Original Workshop ReputationPop 1.1.0 DLL")
    parser.add_argument("--purchase-dll", type=Path, help="Original Workshop Purchase Stay Counter 1.0.1 DLL")
    args = parser.parse_args()
    prepare(args.destination, args.dll, args.sdk_checkout, args.reputation_dll, args.purchase_dll)
