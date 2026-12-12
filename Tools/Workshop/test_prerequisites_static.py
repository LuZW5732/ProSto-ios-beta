"""Check interpreted Harmony, Workshop prerequisites, and app updates in source."""

import re
import sys

from test_nexus_workshop_static import EXPORT, LAUNCHER, ROOT, WORKSHOP, closing_brace, function_body, location, mask


SCRIPTS = ROOT / "UnityProject" / "Assets" / "Scripts" / "Assembly-CSharp"
LOADED_MOD = SCRIPTS / "LoadedMod.cs"
MOD_LOADER = SCRIPTS / "ModLoader.cs"
INTERPRETED_MODS = SCRIPTS / "PortInterpretedMods.cs"
HARMONY_HOOKS = SCRIPTS / "PortHarmonyHooks.cs"
IL_INSPECTION_SHIM = SCRIPTS / "PortIlInspectionShim.cs"
HOOK_BUILD = ROOT / "Tools" / "InterpreterExperiment" / "PortIlHookBuildProcessor.cs"
STATIC_HOOKS_SOURCE = ROOT / "Tools" / "StaticMods" / "PortModRuntime" / "StaticModHooks.cs"
STATIC_HOOKS_MIRROR = SCRIPTS / "PortMods" / "Runtime" / "StaticModHooks.cs"
HARMONY_GUARD = r"#if\s+!UNITY_IOS\s*\|\|\s*PROSTO_INTERP"
HARMONY_CLEAR = r"\bmod\.HarmonyInstance\s*=\s*null\s*;"
KEYMAP_COMPONENTS = (("keymapStore", "PSKeymapStore"), ("keymapOverlay", "PSKeymapOverlay"))
KEYMAP_FILES = tuple(WORKSHOP / f"{name}.{ext}" for _, name in KEYMAP_COMPONENTS for ext in ("h", "mm"))


def keymap_export_checks(raw):
    export = mask(raw, keep_literals=True)
    for path in KEYMAP_FILES:
        source = mask(path.read_text(encoding="utf-8-sig"))
        for match in re.finditer(r"@(?:try|catch|finally|throw)\b", source):
            yield f"{location(path.name, source, match.start())}: {match[0]} is forbidden"

    for prefix, name in KEYMAP_COMPONENTS:
        header, source, file = (prefix + suffix for suffix in ("Header", "Source", "File"))
        for variable, extension in ((header, "h"), (source, "mm")):
            patterns = (
                rf'\bconst\s+string\s+{variable}\s*=\s*"Classes/{name}\.{extension}"\s*;',
                rf"\bCopyWorkshopFile\s*\(\s*exportPath\s*,\s*{variable}\s*\)\s*;",
                rf"\bproject\.AddFile\s*\(\s*{variable}\s*,\s*{variable}\s*,",
            )
            if not all(re.search(pattern, export) for pattern in patterns):
                yield f"{EXPORT.name}: must copy and register Classes/{name}.{extension}"
        if not re.search(rf"\b{file}\s*=\s*project\.AddFile\s*\(\s*{source}\s*,", export) or not re.search(
            rf'\bproject\.AddFileToBuildWithFlags\s*\(\s*framework\s*,\s*{file}\s*,\s*'
            r'"-fobjc-arc\s+-fno-objc-exceptions"\s*\)\s*;',
            export,
        ):
            yield f"{EXPORT.name}: {name}.mm must build in UnityFramework with ARC and Objective-C exceptions disabled"


def caller_attribution_checks(loader, interpreted):
    signature = (
        r"\binternal\s+static\s+string\s+TryGetModIdFromStackTrace\s*"
        r"\(\s*string\s+stackTrace\s*\)\s*\{"
    )
    if not re.search(signature, mask(interpreted)):
        yield f"{INTERPRETED_MODS.name}: missing internal static string TryGetModIdFromStackTrace(string stackTrace)"

    caller = function_body(mask(loader), "CallingModId")
    guarded_branch = (
        r"(?m)^[ \t]*#[ \t]*if[ \t]+PROSTO_INTERP[ \t]*\n"
        r"(?:(?!^[ \t]*#[ \t]*(?:if|elif|else|endif)\b)[\s\S])*?"
        r"\bPortInterpretedMods\s*\.\s*TryGetModIdFromStackTrace\s*\("
    )
    if not re.search(guarded_branch, caller):
        yield f"{MOD_LOADER.name}: CallingModId must call TryGetModIdFromStackTrace under #if PROSTO_INTERP"


def harmony_checks(loaded, interpreted, hooks):
    for declaration in (r"using\s+HarmonyLib\s*;", r"public\s+Harmony\s+HarmonyInstance\s*;"):
        if not re.search(rf"{HARMONY_GUARD}\s+{declaration}\s+#endif\b", loaded):
            yield f"{LOADED_MOD.name}: Harmony using and field must be guarded for desktop and interpreted iOS"
            break

    start = function_body(interpreted, "Start")
    calls = (
        r'\bmod\.HarmonyInstance\s*=\s*new\s+HarmonyLib\.Harmony\s*\(\s*"mod\."\s*\+\s*mod\.Manifest\.ID\s*\)',
        r"\bPortHarmonyHooks\.Register\s*\(\s*mod\s*\)",
        r"\bmod\.Instance\.Init\s*\(",
    )
    matches = [re.search(pattern, start) for pattern in calls]
    if not all(matches) or not matches[0].start() < matches[1].start() < matches[2].start():
        yield f'{INTERPRETED_MODS.name}: Start must create Harmony with owner "mod." + mod.Manifest.ID before Register and Init'

    stop = function_body(mask(interpreted), "Stop")
    cleanup = re.search(r"\bfinally\s*\{", stop)
    cleanup_body = stop[cleanup.end():closing_brace(stop, cleanup.end() - 1)] if cleanup else ""
    if not re.search(HARMONY_CLEAR, cleanup_body):
        yield f"{INTERPRETED_MODS.name}: Stop must clear Harmony in finally"
    disabling = re.match(
        r"\s*try\s*\{\s*if\s*\(\s*mod\.IsEnabled\s*\)\s*"
        r"mod\.Instance\s*\?\.\s*OnDisable\s*\(\s*\)\s*;\s*\}",
        stop,
    )
    removals = list(re.finditer(r"\bRemoveHooks\s*\(", stop))
    if not disabling or not removals or disabling.end() > removals[0].start():
        yield f"{INTERPRETED_MODS.name}: Stop must call OnDisable only when enabled and before any RemoveHooks"
    if len(removals) != 1 or not re.match(
        r"\s*if\s*\(\s*mod\.Assembly\s*!=\s*null\s*\)\s*RemoveHooks\s*\(\s*mod\s*\)\s*;",
        cleanup_body,
    ):
        yield f"{INTERPRETED_MODS.name}: Stop must remove hooks in finally whenever the assembly is nonnull"

    if not re.match(r"\s*" + HARMONY_CLEAR, function_body(interpreted, "LoadEntry")):
        yield f"{INTERPRETED_MODS.name}: LoadEntry must reset Harmony before loading the entry"

    validate = function_body(hooks, "ValidateImage")
    manual_writes = re.findall(r"\bmanual\s*(?:\|=|=)\s*[^;]+;", validate)
    writes = [re.sub(r"\s+", "", write) for write in manual_writes]
    bulk_detection = (
        "declaringType==typeof(Harmony).FullName&&"
        "(member.Name==nameof(Harmony.PatchAll)||member.Name==nameof(Harmony.PatchAllUncategorized))"
    )
    returns = re.findall(r"\breturn\s+([^;]+?)\s*;", validate)
    if writes != ["manual=false;", f"manual|={bulk_detection};"] or returns != ["false", "manual"]:
        yield f"{HARMONY_HOOKS.name}: ValidateImage must set manual only for Harmony.PatchAll or Harmony.PatchAllUncategorized"

    yield from transpiler_importer_checks(hooks)
    yield from transpiler_generator_checks(hooks)


def transpiler_generator_checks(hooks):
    for method in ("Compile", "Inspect"):
        if not re.search(r"\bReadOriginal\s*\(\s*target\s*,\s*generator\b", function_body(hooks, method)):
            yield f"{HARMONY_HOOKS.name}: {method} must use the shared IL reader"

    for method, shim_call in (
        ("ReadOriginal", "DeclareLocal"),
        ("Compile", "GetDeclaredLocals"),
        ("ReadBody", "DefineLabel"),
    ):
        body = function_body(hooks, method)
        if not re.search(rf"\bPortIlInspectionShim\s*\.\s*{shim_call}\s*\(\s*generator\b", body):
            yield f"{HARMONY_HOOKS.name}: {method} must call PortIlInspectionShim.{shim_call} with the generator"

    for match in re.finditer(r"\bgenerator\s*\.\s*(?:DeclareLocal|DefineLabel)\s*\(", hooks):
        yield f"{location(HARMONY_HOOKS.name, hooks, match.start())}: use the ILGenerator shim"


def transpiler_importer_checks(hooks):
    create_assembly = r"\bAssemblyDefinition\s*\.\s*CreateAssembly\s*\("
    safe_parameters = r",\s*CreateTranspilerModuleParameters\s*\(\s*\)\s*$"
    calls = list(re.finditer(create_assembly, hooks))
    if not calls:
        yield f"{HARMONY_HOOKS.name}: no transpiler assembly creation found"
    for call in calls:
        depth = 1
        for paren in re.finditer(r"[()]", hooks[call.end():]):
            depth += 1 if paren[0] == "(" else -1
            if depth == 0:
                break
        if depth != 0 or not re.search(safe_parameters, hooks[call.end():call.end() + paren.start()]):
            yield f"{location(HARMONY_HOOKS.name, hooks, call.start())}: CreateAssembly must end with CreateTranspilerModuleParameters()"

    parameters = function_body(hooks, "CreateTranspilerModuleParameters")
    configure_importer = (
        r"\bparameters\.ReflectionImporterProvider\s*=\s*"
        r"Il2CppSafeReflectionImporterProvider\.Instance\s*;"
    )
    if not re.search(configure_importer, parameters):
        yield f"{HARMONY_HOOKS.name}: CreateTranspilerModuleParameters must configure the IL2CPP-safe reflection importer"

    new_parameters = r"\bnew\s+(?:[\w.]+\.|\w+::)?ModuleParameters\b"
    if re.search(new_parameters, hooks):
        yield f"{HARMONY_HOOKS.name}: avoid the ModuleParameters constructor on IL2CPP"


def woven_assembly_checks(build, hooks):
    for path, source, field, assembly in (
        (HOOK_BUILD, build, "TargetAssemblies", "Febucci.TextAnimator.Runtime.dll"),
        (HARMONY_HOOKS, hooks, "WovenAssemblyNames", "Febucci.TextAnimator.Runtime"),
    ):
        initializer = re.search(
            rf"\b{field}\s*=\s*(?:new\s+HashSet<string>\([^)]*\)\s*)?\{{([^}}]*)\}}\s*;",
            mask(source, keep_literals=True),
        )
        if not initializer or not re.search(rf'(?:^|,)\s*"{re.escape(assembly)}"\s*(?:,|$)', initializer[1]):
            yield f"{path.name}: {field} must include {assembly}"


def workshop_checks(raw):
    source = mask(raw)
    with_literals = mask(raw, keep_literals=True)
    for match in re.finditer(r"@(?:try|catch|finally|throw)\b", source):
        yield f"{location(LAUNCHER.name, raw, match.start())}: {match[0]} is forbidden"

    for identifier in (
        "PSWorkshopShowNsfwKey",
        "PSWorkshopShowNsfwEnabled",
        "PSWorkshopEntryIsNsfw",
        "PSWorkshopShowNsfwDidChangeNotification",
    ):
        if not re.search(rf"\b{identifier}\b", source):
            yield f"{LAUNCHER.name}: missing Workshop NSFW identifier {identifier}"
    for title in ("显示 R18 / NSFW 模组", "确认开启"):
        matches = re.finditer(re.escape(f'@"{title}"'), with_literals)
        if not any(source[match.start()] == "@" for match in matches):
            yield f"{LAUNCHER.name}: missing Workshop NSFW label {title}"

    if not function_body(source, "PSWorkshopPrerequisites").strip():
        yield f"{LAUNCHER.name}: missing PSWorkshopPrerequisites helper"
    if not re.search(r"(?m)^\s*-\s*\([^\n]+?\)\s*missingPrerequisitesForEntry\s*:[^;{}]*\{", source):
        yield f"{LAUNCHER.name}: missing missingPrerequisitesForEntry: store implementation"

    confirm = function_body(with_literals, "PSWorkshopConfirmPrerequisites")
    for title in ("缺少前置模组", "前往安装", "仍然继续下载"):
        if f'@"{title}' not in confirm:
            yield f"{LAUNCHER.name}: prerequisite confirmation is missing {title}"
    if not re.search(r"\bmissingPrerequisitesForEntry\s*:", confirm):
        yield f"{LAUNCHER.name}: prerequisite confirmation must query missing prerequisites"

    transfer = function_body(source, "PSWorkshopTransfer")
    proceed = re.search(r"\bPSWorkshopConfirmPrerequisites\s*\([^{}]*?\^\s*\{", transfer)
    callback = transfer[proceed.end():closing_brace(transfer, proceed.end() - 1)] if proceed else ""
    if not re.search(r"\bPSWorkshopPerformTransfer\s*\(", callback):
        yield f"{LAUNCHER.name}: Workshop transfer must confirm prerequisites before performing the transfer"

    detail = re.search(r"@implementation\s+PSWorkshopDetailViewController\b([\s\S]*?)@end\b", with_literals)
    if not detail or '@"前置模组"' not in detail[1]:
        yield f"{LAUNCHER.name}: Workshop details are missing the prerequisite section"
        return

    update = re.search(r"(?m)^\s*-\s*\(void\)\s*updatePrerequisites\s*\{", detail[1])
    if not update:
        yield f"{LAUNCHER.name}: Workshop detail prerequisite status update is missing"
        return
    detail_source = mask(detail[1])
    update_end = closing_brace(detail_source, update.end() - 1)
    update_body = detail_source[update.end():update_end]
    if not re.search(r"\bPSWorkshopPrerequisites\s*\(", detail_source) or not re.search(
        r"\bisPrerequisiteInstalled\s*:", update_body
    ):
        yield f"{LAUNCHER.name}: Workshop details must look up prerequisites and their installed status"
    update_literals = detail[1][update.end():update_end]
    if not all(token in update_literals for token in ('PSWorkshopStatusPill', '@"已安装"', '@"未安装')):
        yield f"{LAUNCHER.name}: Workshop prerequisites must show installed and missing status pills"
    press = re.search(r"(?m)^\s*-\s*\(void\)\s*prerequisitePressed\s*:[^;{}]*\{", detail_source)
    press_body = detail_source[press.end():closing_brace(detail_source, press.end() - 1)] if press else ""
    if "@selector(prerequisitePressed:)" not in update_body or not re.search(r"\bPSWorkshopOpenDetail\s*\(", press_body):
        yield f"{LAUNCHER.name}: Workshop prerequisite link must open the linked mod details"
    if not re.search(r"\[self\s+updatePrerequisites\s*\]", detail_source):
        yield f"{LAUNCHER.name}: Workshop details must call the prerequisite status update"


def app_update_checks(raw):
    source = mask(raw)
    with_literals = mask(raw, keep_literals=True)
    for identifier in ("PSAppUpdateAutoCheckKey", "PSAppUpdateAutoCheckEnabled"):
        if not re.search(rf"\b{identifier}\b", source):
            yield f"{LAUNCHER.name}: missing app update identifier {identifier}"

    for title in ("启动时自动检测更新", "立即检查应用更新"):
        matches = re.finditer(re.escape(f'@"{title}"'), with_literals)
        if not any(source[match.start()] == "@" for match in matches):
            yield f"{LAUNCHER.name}: missing app update label {title}"

    release_endpoint = '@"https://api.github.com/repos/LuZW5732/ProSto-ios-beta/releases/latest"'
    if not any(source[match.start()] == "@" for match in re.finditer(re.escape(release_endpoint), with_literals)):
        yield f"{LAUNCHER.name}: app updates must use the ProSto-ios-beta releases/latest endpoint"

    flag_read = r"!\s*\[\s*json\s*\[\s*@{}\s*\]\s*boolValue\s*\]"
    eligibility = r"\bif\s*\(\s*" + flag_read + r"\s*&&\s*" + flag_read + r"\s*\)"
    flags = ('"draft"', '"prerelease"')
    masked_eligibility = eligibility.format(r"\s+", r"\s+")
    conditions = (
        match
        for order in (flags, flags[::-1])
        for match in re.finditer(eligibility.format(*order), with_literals)
    )
    if not any(re.fullmatch(masked_eligibility, source[match.start():match.end()]) for match in conditions):
        yield f"{LAUNCHER.name}: app updates must exclude GitHub drafts and prereleases"


def reverse_patch_checks(static_hooks, il_shim, hooks_raw):
    for name in ("BeginBypassSlot", "EndBypassSlot"):
        if not re.search(rf"\bpublic\s+static\s+(?:int|void)\s+{name}\s*\(", static_hooks):
            yield f"{STATIC_HOOKS_MIRROR.name}: missing public static {name}"
    if "HarmonyLib.HarmonyReversePatch" not in il_shim:
        yield f"{IL_INSPECTION_SHIM.name}: must handle HarmonyLib.HarmonyReversePatch"
    if "does not support reverse patches" in hooks_raw:
        yield f"{HARMONY_HOOKS.name}: must not throw 'does not support reverse patches'"


def main():
    sources = (LOADED_MOD, INTERPRETED_MODS, HARMONY_HOOKS, IL_INSPECTION_SHIM, HOOK_BUILD, LAUNCHER, MOD_LOADER)
    paths = (*sources, STATIC_HOOKS_SOURCE, STATIC_HOOKS_MIRROR, EXPORT, *KEYMAP_FILES)
    missing = [str(path.relative_to(ROOT)) for path in paths if not path.is_file()]
    if missing:
        print("Missing source files: " + ", ".join(missing), file=sys.stderr)
        return 1

    if STATIC_HOOKS_SOURCE.read_bytes() != STATIC_HOOKS_MIRROR.read_bytes():
        print(
            f"{STATIC_HOOKS_MIRROR.relative_to(ROOT)}: must be byte-for-byte identical to "
            f"{STATIC_HOOKS_SOURCE.relative_to(ROOT)}",
            file=sys.stderr,
        )
        return 1

    loaded, interpreted, hooks, il_shim, build, launcher, loader = (
        path.read_text(encoding="utf-8-sig") for path in sources
    )
    static_hooks = STATIC_HOOKS_MIRROR.read_text(encoding="utf-8-sig")
    issues = [
        *caller_attribution_checks(loader, interpreted),
        *harmony_checks(mask(loaded), mask(interpreted, keep_literals=True), mask(hooks)),
        *reverse_patch_checks(mask(static_hooks), mask(il_shim, keep_literals=True), hooks),
        *woven_assembly_checks(build, hooks),
        *workshop_checks(launcher),
        *app_update_checks(launcher),
        *keymap_export_checks(EXPORT.read_text(encoding="utf-8-sig")),
    ]
    if issues:
        print("\n".join(issues), file=sys.stderr)
        return 1
    print("Harmony, Workshop prerequisite, app update, and keymap static checks passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())
