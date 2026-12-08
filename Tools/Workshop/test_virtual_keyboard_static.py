"""Check virtual keyboard source and iOS export wiring without an Apple SDK."""

import re
import string
import sys

from test_nexus_workshop_static import EXPORT, ROOT, WORKSHOP, closing_brace, function_body, location, mask


SCRIPTS = ROOT / "UnityProject" / "Assets" / "Scripts" / "Assembly-CSharp"
HEADER = WORKSHOP / "PSVirtualKeyboard.h"
NATIVE = WORKSHOP / "PSVirtualKeyboard.mm"
INPUT = SCRIPTS / "PortInput.cs"
TOOLBAR = SCRIPTS / "PortTouchToolbar.cs"
BRIDGE = SCRIPTS / "TouchInputBridge.cs"
APIS = {
    "Show": "void",
    "Hide": "void",
    "Toggle": "void",
    "IsVisible": "int",
    "PollEvent": "int",
}


def bridge_checks(header, native, managed):
    for path, source in ((HEADER, header), (NATIVE, native)):
        for match in re.finditer(r"@(?:try|catch|finally|throw)\b", mask(source)):
            yield f"{location(path.name, source, match.start())}: {match[0]} is forbidden"

    linkage = re.search(r'\bextern\s+"C"\s*\{', header)
    declarations = header[linkage.end():closing_brace(mask(header), linkage.end() - 1)] if linkage else ""
    if not linkage:
        yield f"{HEADER.name}: missing extern C block"
    inherits_linkage = re.search(r'^\s*#\s*(?:import|include)\s*"PSVirtualKeyboard\.h"', native, re.M)
    for suffix, result_type in APIS.items():
        function = "PSVirtualKeyboard" + suffix
        native_args = r"(?:void)?"
        managed_args = ""
        if suffix == "PollEvent":
            native_args = r"int\s*\*\s*\w+\s*,\s*int\s*\*\s*\w+"
            managed_args = r"out\s+int\s+\w+\s*,\s*out\s+int\s+\w+"
        signature = rf"\b{result_type}\s+{function}\s*\(\s*{native_args}\s*\)\s*"
        if not re.search(signature + ";", declarations):
            yield f"{HEADER.name}: missing C declaration for {function}"
        linkage_prefix = "" if inherits_linkage else r'\bextern\s+"C"\s*'
        if not re.search(linkage_prefix + signature + r"\{", native):
            yield f"{NATIVE.name}: missing C definition for {function}"
        import_pattern = (
            rf'\[\s*DllImport\s*\(\s*"__Internal"[^\]]*\]\s*(?:\w+\s+)*'
            rf'extern\s+{result_type}\s+{function}\s*\(\s*{managed_args}\s*\)\s*;'
        )
        if not re.search(import_pattern, managed):
            yield f"{INPUT.name}: missing __Internal import for {function}"


def keycap_checks(native):
    expected = {f"F{number}": 281 + number for number in range(1, 13)}
    expected.update({label: ord(label.lower()) for label in string.ascii_uppercase + string.digits})
    expected.update(Esc=27, Tab=9, Backspace=8, Return=13, Space=32, Ctrl=306, Shift=304, Alt=308)
    expected.update({"↑": 273, "↓": 274, "→": 275, "←": 276})
    aliases = {"⌫": "Backspace", "Enter": "Return", "▲": "↑", "▼": "↓", "▶": "→", "◀": "←"}
    descriptors = re.findall(r'\{\s*@"([^"\\]+)"\s*,\s*(\d+)\s*(?:,\s*[^{}]+)?\}', native)
    keycaps = {}
    for label, code in descriptors:
        keycaps.setdefault(aliases.get(label, label), set()).add(int(code))
    for label, code in expected.items():
        actual = keycaps.get(label, set())
        if actual != {code}:
            found = sorted(actual) if actual else "missing"
            yield f"{NATIVE.name}: keycap {label!r} expects {code}, found {found}"


def view_checks(native):
    show = function_body(native, "PSShowKeyboardOnMain")
    hide = function_body(native, "PSHideKeyboardOnMain")
    unity_view = re.search(r"\bUIView\s*\*\s*(\w+)\s*=\s*(?:\(\s*UIView\s*\*\s*\)\s*)?UnityGetGLView\s*\(\s*\)", show)
    if not unity_view:
        yield f"{NATIVE.name}: keyboard show must get the Unity view from UnityGetGLView()"
        return

    assignment = re.search(rf"\b{unity_view[1]}\s*\.\s*transform\s*=\s*(\w+)\s*\(", show)
    if not assignment or (
        assignment[1] != "CGAffineTransformMakeTranslation"
        and not re.search(r"\breturn\s+CGAffineTransformMakeTranslation\s*\(", function_body(native, assignment[1]))
    ):
        yield f"{NATIVE.name}: Unity GL view must use a whole-view translation"

    stored = re.search(rf"\b(\w+)\s*=\s*{unity_view[1]}\s*;", show)
    restored = re.search(rf"\bUIView\s*\*\s*(\w+)\s*=\s*{stored[1]}\s*;", hide) if stored else None
    if not restored or not re.search(rf"\b{restored[1]}\s*\.\s*transform\s*=\s*CGAffineTransformIdentity\b", hide):
        yield f"{NATIVE.name}: Unity GL view must restore its identity transform"


def export_checks(export):
    destinations = {}
    for path in (HEADER, NATIVE):
        destination = re.search(rf'\b(\w+)\s*=\s*"Classes/{re.escape(path.name)}"', export)
        if not destination:
            yield f"{EXPORT.name}: missing Classes/{path.name} destination"
            continue
        variable = destination[1]
        destinations[path] = variable
        if not re.search(rf"\bCopyWorkshopFile\s*\(\s*exportPath\s*,\s*{variable}\s*\)", export):
            yield f"{EXPORT.name}: {path.name} is not copied into the exported project"
        if not re.search(rf"\bproject\.AddFile\s*\(\s*{variable}\s*,", export):
            yield f"{EXPORT.name}: {path.name} is not added to the Xcode project"

    framework = re.search(r"\b(\w+)\s*=\s*project\.GetUnityFrameworkTargetGuid\s*\(\s*\)", export)
    if not framework:
        yield f"{EXPORT.name}: no UnityFramework target lookup"
    if NATIVE not in destinations or not framework:
        return
    added = re.search(rf"\b(\w+)\s*=\s*project\.AddFile\s*\(\s*{destinations[NATIVE]}\s*,", export)
    build = re.search(
        rf'\bproject\.AddFileToBuildWithFlags\s*\(\s*{framework[1]}\s*,\s*{added[1]}\s*,\s*"([^"]*)"\s*\)', export
    ) if added else None
    if not build:
        yield f"{EXPORT.name}: {NATIVE.name} is not compiled in UnityFramework"
        return
    for flag in ("-fobjc-arc", "-fno-objc-exceptions"):
        if flag not in build[1].split():
            yield f"{EXPORT.name}: {NATIVE.name} is missing {flag}"


def integration_checks(toolbar, bridge):
    button = re.search(r'\bAdd\s*\(\s*2\s*,\s*"Keyboard"\s*,\s*"键盘"\s*,', toolbar)
    if not button or not re.search(r"\bPortInput\.ToggleVirtualKeyboard\s*\(\s*\)", toolbar[button.end():].split("});", 1)[0]):
        yield f"{TOOLBAR.name}: group 2 Keyboard button must show 键盘 and call ToggleVirtualKeyboard"
    if not re.search(r"\bPortInput\.PollNativeKeyboard\s*\(\s*\)\s*;\s*PortInput\.SnapshotKeys\s*\(\s*\)\s*;", bridge):
        yield f"{BRIDGE.name}: poll native keyboard events immediately before SnapshotKeys"


def main():
    paths = (HEADER, NATIVE, INPUT, EXPORT, TOOLBAR, BRIDGE)
    missing = [str(path.relative_to(ROOT)) for path in paths if not path.is_file()]
    if missing:
        print("Missing source files: " + ", ".join(missing), file=sys.stderr)
        return 1

    header, native, managed, export, toolbar, bridge = (
        mask(path.read_text(encoding="utf-8-sig"), keep_literals=True) for path in paths
    )
    issues = [
        *bridge_checks(header, native, managed),
        *keycap_checks(native),
        *view_checks(native),
        *export_checks(export),
        *integration_checks(toolbar, bridge),
    ]
    if issues:
        print("\n".join(issues), file=sys.stderr)
        return 1
    print("Virtual keyboard static checks passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())
