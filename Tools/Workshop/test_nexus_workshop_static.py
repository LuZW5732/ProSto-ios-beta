"""Check Nexus Workshop source and Unity iOS export wiring without an Apple SDK."""

from pathlib import Path
import re
import sys


ROOT = Path(__file__).resolve().parents[2]
WORKSHOP = ROOT / "Tools" / "Workshop"
EXPORT = ROOT / "UnityProject" / "Assets" / "Editor" / "PortIosExport.cs"
LAUNCHER = EXPORT.with_name("PSLauncher.mm.txt")
ARCHIVE_SOURCES = ("PSArchiveExtract.h", "PSArchiveExtract.mm", "PS7zExtract.h",
                   "PS7zExtract.c", "PSUnrarExtract.h", "PSUnrarExtract.cpp")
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


def function_body(source, name):
    signature = re.search(rf"\b{re.escape(name)}\s*\([^;{{}}]*\)\s*\{{", source)
    if not signature:
        return ""
    start = signature.end() - 1
    return source[start + 1:closing_brace(mask(source), start)]


def archive_source_checks(sources):
    vendor_headers = re.compile(r"(?:^|/)(?:Archive/(?:lzma|unrar)/|(?:7z[^/]*\.h|rar\.hpp|dll\.hpp)$)", re.I)
    apple_headers = re.compile(r"^(?:Foundation|UIKit|WebKit|Security|UniformTypeIdentifiers)/")
    wrapper_vendors = {"PS7zExtract.c": "lzma", "PSUnrarExtract.cpp": "unrar"}
    for name, raw in sources.items():
        source = mask(raw, keep_literals=True)
        headers = re.findall(r'^\s*#\s*(?:import|include)\s*[<"]([^">]+)[">]', source, re.M)
        is_bridge = name.startswith("PSArchiveExtract")
        if is_bridge and any(vendor_headers.search(header) for header in headers):
            yield f"{name}: Objective-C bridge must use the native wrapper headers"
        if not is_bridge and any(apple_headers.search(header) for header in headers):
            yield f"{name}: native wrappers must not import Apple frameworks"
        vendor = wrapper_vendors.get(name)
        if vendor and not any(header.startswith(f"Archive/{vendor}/") for header in headers):
            yield f"{name}: missing its vendor include"

    bridge = mask(sources["PSArchiveExtract.mm"], keep_literals=True)
    for header in ("PS7zExtract.h", "PSUnrarExtract.h"):
        if not re.search(rf'^\s*#\s*(?:import|include)\s*"{re.escape(header)}"', bridge, re.M):
            yield f"PSArchiveExtract.mm: missing native wrapper include {header}"

    unrar = mask(sources["PSUnrarExtract.cpp"])
    process_calls = re.findall(r"\bRARProcessFile(?:W)?\s*\([^;]+\);", unrar)
    for action in ("RAR_TEST", "RAR_SKIP"):
        if not any(re.search(rf"\b{action}\b", call) for call in process_calls):
            yield f"PSUnrarExtract.cpp: RARProcessFile does not use {action}"
    process_data = re.search(r"\bcase\s+ps_unrar::UCM_PROCESSDATA\s*:(.*?)(?:\bcase\b|\bdefault\b)", unrar, re.S)
    if not process_data or not re.search(r"\bwriteChunk\s*\(", process_data[1]):
        yield "PSUnrarExtract.cpp: UCM_PROCESSDATA does not stream through the write callback"
    if re.search(r"\bRAR_EXTRACT\b", unrar):
        yield "PSUnrarExtract.cpp: RAR_EXTRACT bypasses callback-based output"


def archive_symbol_isolation(vendor_files, sources):
    def read_vendor(vendor, filename):
        path = WORKSHOP / "Archive" / vendor / filename
        return mask(path.read_text(encoding="utf-8-sig"), keep_literals=True) if path.is_file() else ""

    include = re.compile(r'^\s*#\s*include\s*([<"])([^">]+)[">]', re.M)
    namespace = re.compile(r"\bnamespace\s+ps_unrar\s*\{")
    c_linkage = re.compile(r'\bextern\s+"C"')
    for filename in vendor_files["unrar"]:
        source = read_vendor("unrar", filename)
        opening = namespace.search(source)
        rar_header = re.search(r'^\s*#\s*include\s*"rar\.hpp"', source, re.M)
        if not opening or not rar_header or rar_header.end() > opening.start():
            yield f"Archive/unrar/{filename}: ps_unrar namespace must open after rar.hpp"
            continue
        end = closing_brace(mask(source), opening.end() - 1)
        tail = source[end + 1:].strip()
        cli_main = re.fullmatch(r"#\s*if\s+!defined\(RARDLL\)\s+int\s+main\([^)]*\)\s*\{"
                                r"\s*return\s+ps_unrar::RarMain\([^)]*\);\s*\}\s*#\s*endif", tail)
        if end == len(source) or (tail and not (filename == "rar.cpp" and cli_main)):
            yield f"Archive/unrar/{filename}: ps_unrar namespace must close at EOF"
        if any(match[1] == "<" for match in include.finditer(source, opening.end(), end)):
            yield f"Archive/unrar/{filename}: system headers must stay outside ps_unrar"

    common = read_vendor("unrar", "rar.hpp")
    opening = namespace.search(common)
    outer_headers = [match[2] for match in include.finditer(common[:opening.start()])] if opening else []
    if outer_headers != ["raros.hpp", "os.hpp"]:
        yield "Archive/unrar/rar.hpp: include raros.hpp and the system section of os.hpp before ps_unrar"
    if opening:
        end = closing_brace(mask(common), opening.end() - 1)
        inner = common[opening.end():end]
        if any(match[1] == "<" or match[2] == "raros.hpp" for match in include.finditer(inner)):
            yield "Archive/unrar/rar.hpp: system and platform headers must stay outside ps_unrar"
        if not re.search(r'#\s*define\s+PS_UNRAR_OS_DECLARATIONS\s*\n\s*#\s*include\s*"os\.hpp"', inner):
            yield "Archive/unrar/rar.hpp: include the declaration section of os.hpp inside ps_unrar"
        if include.search(common, end) or not re.search(r'#\s*include\s*"dll\.hpp"', inner):
            yield "Archive/unrar/rar.hpp: vendor headers must stay inside ps_unrar"
    for filename in ("dll.hpp", "dll.cpp"):
        if c_linkage.search(read_vendor("unrar", filename)):
            yield f"Archive/unrar/{filename}: vendor DLL functions must use C++ linkage"

    wrapper = mask(sources["PSUnrarExtract.cpp"], keep_literals=True)
    wrapper_code = mask(wrapper)
    for name in ("HANDLE", "LPARAM", "UINT", "RAROpenArchiveDataEx", "RARHeaderDataEx",
                 "RAROpenArchiveEx", "RARReadHeaderEx", "RARProcessFileW", "RARCloseArchive", "RARSetCallback",
                 "UCM_CHANGEVOLUME", "UCM_CHANGEVOLUMEW", "UCM_LARGEDICT", "UCM_NEEDPASSWORD",
                 "UCM_NEEDPASSWORDW", "UCM_PROCESSDATA", "UtfToWide", "WideToUtf"):
        if not re.search(rf"\bps_unrar::{name}\b", wrapper_code) or re.search(
            rf"(?<!ps_unrar::)\b{name}\b", wrapper_code
        ):
            yield f"PSUnrarExtract.cpp: qualify {name} with ps_unrar"
    if not re.search(r'\bextern\s+"C"[^;{}]*?\bint\s+PSUnrarExtractFile\s*\(', wrapper):
        yield "PSUnrarExtract.cpp: native wrapper entry point must use explicit C linkage"

    precomp = read_vendor("lzma", "Precomp.h")
    if not any(match[2] == "PS7zPrefix.h" for match in include.finditer(precomp)):
        yield "Archive/lzma/Precomp.h: missing PS7zPrefix.h"
    for filename in vendor_files["lzma"]:
        source = read_vendor("lzma", filename)
        if not any(match[2] == "Precomp.h" for match in include.finditer(source)):
            yield f"Archive/lzma/{filename}: missing Precomp.h"
    wrapper = mask(sources["PS7zExtract.c"], keep_literals=True)
    vendor_includes = [match[2] for match in include.finditer(wrapper) if match[2].startswith("Archive/lzma/")]
    if not vendor_includes or vendor_includes[0] != "Archive/lzma/PS7zPrefix.h":
        yield "PS7zExtract.c: explicitly include PS7zPrefix.h before the LZMA SDK headers"
    prefix = read_vendor("lzma", "PS7zPrefix.h")
    mappings = re.findall(r"(?m)^[ \t]*#[ \t]*define[ \t]+(\w+)[ \t]+(\w+)[ \t]*$", prefix)
    for name, alias in mappings:
        if alias != f"PS7z_{name}":
            yield f"Archive/lzma/PS7zPrefix.h: {name} must map to PS7z_{name}"
    names = {name for name, _ in mappings}
    for required in ("SzArEx_Open", "SzArEx_Extract", "CrcGenerateTable", "LzmaDecode", "g_CrcTable"):
        if required not in names:
            yield f"Archive/lzma/PS7zPrefix.h: missing prefix mapping for {required}"


def archive_export_wiring(source, sources):
    registration = function_body(source, "AddArchiveSources")
    if not registration or not re.search(r"\bAddArchiveSources\s*\(\s*exportPath\s*,\s*project\s*,\s*framework\s*\)", source):
        yield "PortIosExport.cs: archive source registration is missing"
    for filename in ARCHIVE_SOURCES:
        if not re.search(rf'"(?:[^"\r\n]*/)?{re.escape(filename)}"', source):
            yield f"PortIosExport.cs: missing archive wrapper {filename}"
    vendor_files = {}
    for vendor, ext, expected in (("lzma", "c", 15), ("unrar", "cpp", 48)):
        manifest = re.search(rf"\b{vendor}Sources\s*=\s*new\s*\[\s*\]\s*\{{([^}}]*)\}}", registration)
        files = re.findall(r'"([^"\r\n]+)"', manifest[1]) if manifest else []
        shipped = {path.name for path in (WORKSHOP / "Archive" / vendor).glob(f"*.{ext}")}
        vendor_files[vendor] = [filename for filename in files if filename in shipped]
        if len(files) != expected or len(set(files)) != expected or not set(files) <= shipped:
            yield f"PortIosExport.cs: expected {expected} distinct {vendor} source files in the build manifest"
        if not re.search(rf'\b{vendor}Directory\s*=\s*"Classes/Archive/{vendor}"', registration) or not re.search(
            rf'\bCopyWorkshopDirectory\s*\(\s*exportPath\s*,\s*"Archive/{vendor}"\s*,\s*{vendor}Directory\s*\)', registration
        ):
            yield f"PortIosExport.cs: missing mirrored Archive/{vendor} directory"
        if not re.search(rf'\bAddArchiveSource\s*\(\s*{vendor}Directory\s*\+\s*"/"\s*\+\s*\w+\s*,\s*{vendor}Flags\b', registration):
            yield f"PortIosExport.cs: {vendor} manifest is not compiled with its native flags"
    yield from archive_symbol_isolation(vendor_files, sources)
    for variable, required in (("lzmaFlags", ("-D_7ZIP_ST", "-fvisibility=hidden")),
                               ("unrarFlags", ("-std=c++11", "-DRARDLL", "-DSILENT", "-DUNRAR", "-fexceptions",
                                               "-fvisibility=hidden", "-fvisibility-inlines-hidden"))):
        declaration = re.search(rf"\b{variable}\s*=\s*([^;]+);", registration)
        flags = "".join(re.findall(r'"([^"\r\n]*)"', declaration[1])).split() if declaration else []
        for flag in required:
            if flag not in flags:
                yield f"PortIosExport.cs: {variable} is missing {flag}"
        if "-fobjc-arc" in flags:
            yield f"PortIosExport.cs: {variable} must not enable ARC"
    for wrapper, filename, flags in (("bridge", "PSArchiveExtract.mm", '"-fobjc-arc"'),
                                     ("sevenZip", "PS7zExtract.c", "lzmaFlags"),
                                     ("unrar", "PSUnrarExtract.cpp", "unrarFlags")):
        if not re.search(rf'\b{wrapper}\s*=\s*"Classes/{re.escape(filename)}"', registration) or not re.search(
            rf"\bAddArchiveSource\s*\(\s*{wrapper}\s*,\s*{re.escape(flags)}\s*\)", registration
        ):
            yield f"PortIosExport.cs: {filename} is not compiled with {flags}"
    if not re.search(r"\bAddFileToBuildWithFlags\s*\(\s*framework\s*,", registration):
        yield "PortIosExport.cs: archive compiler flags are not assigned per source"
    copy = function_body(source, "CopyWorkshopDirectory")
    if not re.search(r"\b(?:CopyWorkshopDirectory\s*\(|SearchOption\.AllDirectories\b)", copy):
        yield "PortIosExport.cs: archive directory copy is not recursive"
    license_path = re.search(r'\b(\w+)\s*=\s*"Classes/Archive/unrar/license\.txt"', registration)
    license_file = re.search(rf"\b(\w+)\s*=\s*project\.AddFile\s*\(\s*{license_path[1]}\s*,", registration) if license_path else None
    if not license_file or not re.search(
        rf"project\.AddFileToBuild\s*\(\s*project\.GetUnityMainTargetGuid\(\)\s*,\s*{license_file[1]}\s*\)", registration
    ):
        yield "PortIosExport.cs: unrar license must be bundled with the main target"


def archive_install_wiring(workshop, launcher):
    workshop = mask(workshop, keep_literals=True)
    launcher = mask(launcher, keep_literals=True)
    install = function_body(workshop, "PSNexusInstallArchive")
    local = function_body(workshop, "PSNexusInstallLocalArchive")
    for call in ("PSNexusExtractZIP", "PSExtract7zFileToDirectory", "PSExtractRarFileToDirectory"):
        if not re.search(rf"\b{call}\s*\(", install):
            yield f"PSNexusWorkshop.mm: PSNexusInstallArchive does not call {call}"
    if not re.search(r"\bPSNexusInstallArchive\s*\(", local):
        yield "PSNexusWorkshop.mm: local imports do not share the archive installer"

    main_file = re.search(r"\b(PSNexusMain\w*FileID)\s*\(", workshop)
    main_selection = function_body(workshop, main_file[1]) if main_file else ""
    if not re.search(r'@"category_name".*?@"MAIN"', main_selection, re.S):
        yield "PSNexusWorkshop.mm: Premium file selection must filter for the MAIN category"
    format_check = main_selection
    for helper in re.findall(r"(?:!|\b)(PSNexus\w*(?:Archive|Extension)\w*)\s*\(", main_selection):
        format_check += function_body(workshop, helper)
    for extension in ("zip", "7z", "rar"):
        if not re.search(rf'@"\.?{extension}"', format_check):
            yield f"PSNexusWorkshop.mm: Premium MAIN selection does not admit .{extension}"

    for controller in ("PSNexusWebViewController", "PSNexusPremium"):
        implementation = re.search(rf"@implementation\s+{controller}\w*\b(.*?)@end", workshop, re.S)
        if not implementation or not re.search(r"\bPSNexusInstallArchive\s*\(", implementation[1]):
            yield f"PSNexusWorkshop.mm: {controller} downloads do not use the archive installer"

    library = re.search(r"@implementation\s+PSLibraryViewController\b(.*?)@end", launcher, re.S)
    if not library:
        yield "PSLauncher.mm.txt: library implementation is missing"
        return
    picker = re.search(r"-\s*\(void\)documentPicker:.*?\{", library[1], re.S)
    body = library[1][picker.end():closing_brace(mask(library[1]), picker.end() - 1)] if picker else ""
    native_route = re.search(r'\bif\b[^\n]*@"7z"[^\n]*@"rar"[^\n]*\{', body)
    if not native_route:
        yield "PSLauncher.mm.txt: library document picker has no native 7z/RAR branch"
    else:
        branch_start = native_route.end() - 1
        branch_end = closing_brace(mask(body), branch_start)
        if "PSNexusInstallLocalArchive" not in body[branch_start:branch_end]:
            yield "PSLauncher.mm.txt: native branch does not install the selected archive"
        zip_route = body[branch_end:]
        if not re.search(r"\bPSHasZipExtension\b.*\bPSZipInbox\b", zip_route, re.S):
            yield "PSLauncher.mm.txt: ZIP import does not route to the ZIP inbox"
    for content_type in ("public.zip-archive", "org.7-zip.7-zip-archive", "com.rarlab.rar-archive"):
        if f'@"{content_type}"' not in library[1]:
            yield f"PSLauncher.mm.txt: missing document picker type {content_type}"


def main():
    archive_paths = tuple(WORKSHOP / name for name in ARCHIVE_SOURCES)
    paths = (WORKSHOP / "PSNexusWorkshop.h", WORKSHOP / "PSNexusWorkshop.mm", EXPORT, LAUNCHER, *archive_paths)
    missing = [str(path.relative_to(ROOT)) for path in paths if not path.is_file()]
    if missing:
        print("Missing source files: " + ", ".join(missing), file=sys.stderr)
        return 1
    header, raw_source, export, launcher, *archive = (path.read_text(encoding="utf-8-sig") for path in paths)
    header, source, export = mask(header), mask(raw_source), mask(export, keep_literals=True)
    issues = []
    archive = dict(zip(ARCHIVE_SOURCES, archive))
    for name, raw in (("PSNexusWorkshop.mm", raw_source), (LAUNCHER.name, launcher),
                      ("PSArchiveExtract.mm", archive["PSArchiveExtract.mm"])):
        for exception in re.finditer(r"@(?:try|catch|finally|throw)\b", mask(raw)):
            issues.append(f"{location(name, raw, exception.start())}: {exception[0]} is forbidden")
    issues.extend(static_helpers(source))
    issues.extend(public_methods(header, source))
    issues.extend(availability(source))
    if not re.search(r"\bkSecAttrAccessible\b\s*(?::|\]\s*=)\s*[^,;]*\bkSecAttrAccessibleAfterFirstUnlockThisDeviceOnly\b", source):
        issues.append("PSNexusWorkshop.mm: Keychain storage must set kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly")
    issues.extend(export_wiring(export))
    issues.extend(archive_source_checks(archive))
    issues.extend(archive_export_wiring(export, archive))
    issues.extend(archive_install_wiring(raw_source, launcher))
    if issues:
        print("\n".join(issues), file=sys.stderr)
        return 1
    print("Nexus Workshop static checks passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())
