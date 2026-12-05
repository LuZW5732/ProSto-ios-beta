"""Check Nexus Workshop source and Unity iOS export wiring without an Apple SDK."""

from pathlib import Path
import re
import sys


ROOT = Path(__file__).resolve().parents[2]
WORKSHOP = ROOT / "Tools" / "Workshop"
EXPORT = ROOT / "UnityProject" / "Assets" / "Editor" / "PortIosExport.cs"
LEXICAL = re.compile(r'//[^\n]*|/\*.*?\*/|"(?:\\.|[^"\\])*"|\'(?:\\.|[^\'\\])*\'', re.S)
IOS_VERSION = r"14\.(?:[5-9]|[1-9]\d+)(?:\.\d+)?"
AVAILABLE = rf"API_AVAILABLE\s*\(\s*ios\s*\(\s*{IOS_VERSION}\s*\)"
DOWNLOAD_SYMBOLS = re.compile(r"\b(?:WKDownload|WKDownloadDelegate|WK(?:NavigationAction|NavigationResponse)PolicyDownload)\b")


def mask(source, keep_literals=False):
    def replace(match):
        token = match.group()
        if keep_literals and token[0] in "\"'":
            return token
        return re.sub(r"[^\n]", " ", token)

    return LEXICAL.sub(replace, source)


def closing_brace(source, start):
    depth = 0
    for pos in range(start, len(source)):
        if source[pos] == "{":
            depth += 1
        elif source[pos] == "}":
            depth -= 1
            if depth == 0:
                return pos
    return len(source)


def location(name, source, pos):
    return f"{name}:{source.count(chr(10), 0, pos) + 1}"


def static_helpers(source):
    declarations = re.finditer(
        r"(?m)^[ \t]*static\s+(?:[\w<>:,]+[\s*&]+)+(?P<name>[A-Za-z_]\w*)\s*\(", source
    )
    first_declaration = {}
    for declaration in declarations:
        first_declaration.setdefault(declaration["name"], declaration.start("name"))
    for name, declaration in first_declaration.items():
        call = re.search(rf"\b{re.escape(name)}\s*\(", source[:declaration])
        if call:
            yield f"{location('PSNexusWorkshop.mm', source, call.start())}: {name} used before declaration"


def selectors(source, terminator):
    # Removing balanced type expressions keeps the selector labels and their colons.
    for method in re.finditer(rf"(?m)^\s*([+-])\s*\(([^;{{}}]+?){terminator}", source):
        signature = "(" + method[2]
        while re.search(r"\([^()]*\)", signature):
            signature = re.sub(r"\([^()]*\)", " ", signature)
        labels = re.findall(r"\b([A-Za-z_]\w*)\s*:", signature)
        if labels:
            yield method[1] + "".join(label + ":" for label in labels)
        else:
            name = re.match(r"\s*([A-Za-z_]\w*)", signature)
            if name:
                yield method[1] + name[1]


def public_methods(header, source):
    client = re.search(r"@implementation\s+PSNexusWorkshopClient\b(.*?)@end", source, re.S)
    if not client:
        yield "PSNexusWorkshop.mm: PSNexusWorkshopClient implementation is missing"
        return
    body = client[1]
    implemented = set(selectors(body, r"\{"))
    expected = set(selectors(header, ";"))
    for prop in re.finditer(r"@property\s*\(([^)]*)\)[^;]+?\b([A-Za-z_]\w*)\s*;", header):
        attributes, name = prop.groups()
        getter = re.search(r"\bgetter\s*=\s*(\w+)", attributes)
        setter = re.search(r"\bsetter\s*=\s*(\w+:)", attributes)
        if re.search(rf"@synthesize\s+[^;]*\b{re.escape(name)}\b[^;]*;", body):
            continue
        expected.add("-" + (getter[1] if getter else name))
        if "readonly" not in attributes:
            expected.add("-" + (setter[1] if setter else "set" + name[0].upper() + name[1:] + ":"))
    for missing in sorted(expected - implemented):
        yield f"PSNexusWorkshop.mm: PSNexusWorkshopClient is missing {missing}"


def availability(source):
    guarded = []
    available_classes = set()
    for interface in re.finditer(r"@interface\s+(\w+)\b.*?@end", source, re.S):
        prefix = source[:interface.start()]
        if re.search(rf"{AVAILABLE}\s*\)\s*$", prefix):
            available_classes.add(interface[1])
            guarded.append(interface.span())
    for implementation in re.finditer(r"@implementation\s+(\w+).*?@end", source, re.S):
        if implementation[1] in available_classes:
            guarded.append(implementation.span())
    for branch in re.finditer(rf"\bif\s*\(\s*@available\s*\(\s*iOS\s+{IOS_VERSION}\s*,\s*\*\s*\)\s*\)\s*", source):
        start = branch.end()
        if source[start:start + 1] == "{":
            guarded.append((start, closing_brace(source, start)))
        else:
            end = source.find(";", start)
            if end >= 0:
                guarded.append((start, end))
    for annotation in re.finditer(AVAILABLE, source):
        # Availability on a method or function signature applies to its body.
        signature = re.search(r"(?:^|\n)[ \t]*(?:[+-]\s*\(|static\b)[^;{}]*$", source[:annotation.start()])
        prefixed = re.match(r"\s*\)\s*(?:[+-]\s*\(|static\b)", source[annotation.end():])
        if signature or prefixed:
            before = signature.start() if signature else annotation.end()
            end = re.search(r"[;{]", source[annotation.end():])
            if end:
                end_pos = annotation.end() + end.start()
                guarded.append((before, closing_brace(source, end_pos) if end[0] == "{" else end_pos))
    for symbol in DOWNLOAD_SYMBOLS.finditer(source):
        if not any(start <= symbol.start() < end for start, end in guarded):
            yield f"{location('PSNexusWorkshop.mm', source, symbol.start())}: unguarded {symbol[0]}"


def export_wiring(source):
    for variable, extension in (("nexusHeader", "h"), ("nexusSource", "mm")):
        if not re.search(rf'\b{variable}\s*=\s*"Classes/PSNexusWorkshop\.{extension}"', source):
            yield f"PortIosExport.cs: missing {variable} destination"
        if not re.search(rf"\bCopyWorkshopFile\s*\(\s*exportPath\s*,\s*{variable}\s*\)", source):
            yield f"PortIosExport.cs: {variable} is not copied"
    if not re.search(r"\bframework\s*=\s*project\.GetUnityFrameworkTargetGuid\s*\(\s*\)", source):
        yield "PortIosExport.cs: UnityFramework target lookup is missing"
    if not re.search(r'project\.AddFrameworkToProject\s*\(\s*framework\s*,\s*"WebKit\.framework"', source):
        yield "PortIosExport.cs: WebKit.framework is not linked to UnityFramework"
    helper_call = re.search(r"\bAddWorkshopToFramework\s*\(\s*project\s*,\s*framework\s*,\s*nexusHeader\s*,\s*nexusSource\s*\)", source)
    registration = source
    header, implementation = "nexusHeader", "nexusSource"
    if helper_call:
        helper = re.search(r"\bvoid\s+AddWorkshopToFramework\s*\([^)]*\bstring\s+framework\s*,\s*string\s+(\w+)\s*,\s*string\s+(\w+)\s*\)\s*\{", source)
        if not helper:
            yield "PortIosExport.cs: AddWorkshopToFramework implementation is missing"
            return
        header, implementation = helper.groups()
        registration = source[helper.end():closing_brace(mask(source), helper.end() - 1)]
    if not re.search(rf"project\.AddFile\s*\(\s*{header}\s*,", registration):
        yield "PortIosExport.cs: Nexus header project registration is missing"
    added = re.search(rf"\b(\w+)\s*=\s*project\.AddFile\s*\(\s*{implementation}\s*,", registration)
    if not added or not re.search(rf'project\.AddFileToBuildWithFlags\s*\(\s*framework\s*,\s*{added[1]}\s*,\s*"-fobjc-arc"\s*\)', registration):
        yield "PortIosExport.cs: Nexus implementation is not compiled with ARC in UnityFramework"


def main():
    paths = (WORKSHOP / "PSNexusWorkshop.h", WORKSHOP / "PSNexusWorkshop.mm", EXPORT)
    missing = [str(path.relative_to(ROOT)) for path in paths if not path.is_file()]
    if missing:
        print("Missing source files: " + ", ".join(missing), file=sys.stderr)
        return 1
    header, raw_source, export = (path.read_text(encoding="utf-8-sig") for path in paths)
    header, source, export = mask(header), mask(raw_source), mask(export, keep_literals=True)
    issues = []
    for exception in re.finditer(r"@(?:try|catch|finally|throw)\b", raw_source):
        issues.append(f"{location('PSNexusWorkshop.mm', raw_source, exception.start())}: {exception[0]} is forbidden")
    issues.extend(static_helpers(source))
    issues.extend(public_methods(header, source))
    issues.extend(availability(source))
    if not re.search(r"\bkSecAttrAccessible\b\s*(?::|\]\s*=)\s*[^,;]*\bkSecAttrAccessibleAfterFirstUnlockThisDeviceOnly\b", source):
        issues.append("PSNexusWorkshop.mm: Keychain storage must set kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly")
    issues.extend(export_wiring(export))
    if issues:
        print("\n".join(issues), file=sys.stderr)
        return 1
    print("Nexus Workshop static checks passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())
