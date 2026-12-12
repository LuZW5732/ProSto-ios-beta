"""Check the checked-in launcher and catalog without requiring Xcode."""

import json
import re
from pathlib import Path
from urllib.parse import urlsplit


ROOT = Path(__file__).resolve().parents[2]
EDITOR = ROOT / "UnityProject/Assets/Editor"
WORKSHOP_INDEX_URLS = {
    "github": "https://raw.githubusercontent.com/LuZW5732/prosto-ios-modmarket/main/workshop-index.json",
    "mirror": "https://cdn.jsdelivr.net/gh/LuZW5732/prosto-ios-modmarket@main/workshop-index.json",
    "proxy": "https://modmirror.sakurakouji-luna.com/workshop-index.json",
}
WORKSHOP_COUNT_FIELDS = (
    "sizeBytes", "downloadCount", "feedbackCount", "brokenCount",
    "steamPopularity", "steamDownloads", "nexusPopularity", "nexusDownloads",
)
ABI = {
    "PSLauncherReadRuntimeStatus": ("void", "int*,int*,int*"),
    "PSLauncherModState": ("int", "constchar*"),
    "PSLauncherMirrorMod": ("void", "constchar*,int"),
    "PSLauncherProbeEnabled": ("int", "void"),
}

# Match comments and literals before looking for Objective-C or C++ tokens.
NON_CODE = re.compile(r'//[^\r\n]*|/\*[\s\S]*?\*/|"(?:\\[\s\S]|[^"\\])*"|'
                      r"'(?:\\[\s\S]|[^'\\])*'")
IOS16 = re.compile(
    r"\b(?:UIWindowSceneGeometryPreferencesIOS|requestGeometryUpdateWithPreferences|"
    r"setNeedsUpdateOfSupportedInterfaceOrientations)\b"
)
IOS14 = re.compile(r"\b(?:UTType|uniformTypeIdentifiers|initForOpeningContentTypes|"
                   r"initForExportingURLs|UIListContentConfiguration|UICollectionViewListCell)\b")
IOS15 = re.compile(r"\b(?:UIButtonConfiguration|UISheetPresentationController|"
                   r"sheetPresentationController|scrollEdgeAppearance)\b")
AVAILABILITY = re.compile(
    r"\bif\s*\(\s*@available\s*\(\s*iOS\s+(\d+(?:\.\d+)*)\s*,\s*\*\s*\)\s*\)\s*"
)


def mask(source, keep_literals=False):
    def replace(match):
        token = match.group()
        if keep_literals and not token.startswith(("//", "/*")):
            return token
        return re.sub(r"[^\r\n]", " ", token)

    return NON_CODE.sub(replace, source)


def balanced_delimiters(code, errors):
    opening = {"(": ")", "[": "]", "{": "}"}
    stack = []
    pairs = {}
    for match in re.finditer(r"[(){}\[\]]", code):
        token = match.group()
        if token in opening:
            stack.append((token, match.start()))
        elif stack and opening[stack[-1][0]] == token:
            _, start = stack.pop()
            pairs[start] = match.start()
        else:
            errors.append(f"Launcher: mismatched {token} at line {code.count(chr(10), 0, match.start()) + 1}")
            return pairs
    if stack:
        errors.append("Launcher: unclosed delimiter")
    return pairs


def check_objc_blocks(code, errors):
    block = None
    for match in re.finditer(r"@(interface|implementation|protocol|end)\b", code):
        directive = match.group(1)
        if directive == "protocol" and re.match(
            r"\s*(?:\(|\w+(?:\s*,\s*\w+)*\s*;)", code[match.end():]
        ):
            continue
        if directive == "end":
            if block is None:
                errors.append("Launcher: @end without an Objective-C block")
            block = None
        else:
            if block is not None:
                errors.append(f"Launcher: @{directive} before closing @{block}")
            block = directive
    if block is not None:
        errors.append(f"Launcher: missing @end for @{block}")


def check_abi(source, code, errors):
    for name, expected in ABI.items():
        declaration = re.compile(
            rf'\bextern\s+"C"\s+(\w+)\s+{name}\s*\(([^()]*)\)\s*\{{'
        )
        signatures = []
        for match in declaration.finditer(source):
            if not code.startswith("extern", match.start()):
                continue
            arg_types = []
            for argument in match.group(2).split(","):
                argument = re.sub(r"(\*|\s)\s*[A-Za-z_]\w*\s*$", r"\1", argument.strip())
                arg_types.append(re.sub(r"\s+", "", argument))
            signatures.append((match.group(1), ",".join(arg_types)))
        if signatures != [expected]:
            errors.append(f"Launcher: expected one extern C definition for {name} with signature {expected}")


def availability_ranges(code, pairs):
    ranges = []
    for guard in AVAILABILITY.finditer(code):
        start = guard.end()
        end = pairs.get(start) if code[start:start + 1] == "{" else None
        if end is None:
            # A single guarded statement can contain nested messages or blocks.
            end = start
            while end < len(code) and code[end] not in ";}":
                end = pairs.get(end, end) + 1
        components = [int(component) for component in guard.group(1).split(".")]
        while len(components) > 1 and components[-1] == 0:
            components.pop()
        ranges.append((start, end, tuple(components)))
    return ranges


def check_rotation_handoff(code, pairs, errors):
    delegate = re.search(
        r"-\s*\(\s*UIInterfaceOrientationMask\s*\)\s*application\s*:[^{;]*"
        r"\bsupportedInterfaceOrientationsForWindow\s*:[^{;]*\{", code
    )
    if delegate:
        start = delegate.end() - 1
        body = code[start + 1:pairs.get(start, start)]
    else:
        body = ""
    for mask_name in ("Landscape", "All", "AllButUpsideDown"):
        if not re.search(rf"\bUIInterfaceOrientationMask{mask_name}\b", body):
            errors.append(f"Launcher: orientation delegate must handle mask {mask_name}")

    handoff = re.search(r"-\s*\(\s*void\s*\)\s*launchGame\s*:[^{;]*\{", code)
    if handoff:
        start = handoff.end() - 1
        body = code[start + 1:pairs.get(start, start)]
    else:
        body = ""
    for action, subject in (
        (r"\brequestGeometryUpdateWithPreferences\s*:", "an iOS 16 geometry request"),
        (r"\battemptRotationToDeviceOrientation\b", "an iOS 13–15 fallback rotation"),
        (r"\[\s*super\s+startUnity\s*:", "the Unity start call"),
    ):
        if not re.search(action, body):
            errors.append(f"Launcher: launchGame is missing {subject}")


def method_body(source, code, pairs, signature):
    match = re.search(signature + r"[^;{}]*\{", code)
    if not match:
        return ""
    start = match.end() - 1
    return source[start + 1:pairs.get(start, start)]


def require_patterns(section, requirements, label, errors):
    for pattern, subject in requirements:
        if not re.search(pattern, section, re.DOTALL):
            errors.append(f"Launcher: {label} is missing {subject}")


def objc_string_array_pattern(values):
    return r"@\[\s*" + r"\s*,\s*".join(f'@"{re.escape(value)}"' for value in values) + r"\s*\]"


def check_workshop_refresh(source, code, pairs, errors):
    active_sources = method_body(source, code, pairs, r"\bPSWorkshopActiveSources\s*\(")
    for name, url in WORKSHOP_INDEX_URLS.items():
        if not re.search(rf'\b{name}\s*=\s*@"{re.escape(url)}"\s*;', active_sources):
            errors.append(f"Launcher: Workshop source plan must use {url}")
    require_patterns(active_sources, (
        (r"\*\s*labels\s*=\s*" + objc_string_array_pattern(("国内镜像", "GitHub", "备用反代"))
         + r"\s*;\s*return\s+@\[\s*mirror\s*,\s*github\s*,\s*proxy\s*\]\s*;\s*$",
         "the matching labels and default mirror, GitHub, and proxy order"),
        (r"\bPSWorkshopSourceGitHub\b[^{}]*\{[^{}]*@\[\s*github\s*\]", "GitHub-only mode"),
        (r"\bPSWorkshopSourceCustom\b[^{}]*\{.*?\bPSWorkshopURL\s*\(\s*custom\s*\).*?"
         r"@\[\s*custom\s*\]", "HTTPS custom-source mode"),
    ), "Workshop source plan", errors)
    proxy_url = method_body(source, code, pairs, r"\bPSWorkshopIsProxyURL\s*\(")
    require_patterns(proxy_url, (
        (r'return\s*\[\s*PSWorkshopURL\s*\(\s*\w+\s*\)\s*\.\s*host\s*\.\s*lowercaseString'
         r'\s+isEqualToString\s*:\s*@"modmirror\.sakurakouji-luna\.com"\s*\]\s*;',
         "recognition by the validated URL's lowercase host"),
    ), "Workshop proxy recognition", errors)
    require_patterns(code, (
        (r"\bstatic\s+const\s+NSTimeInterval\s+PSWorkshopProxyRefreshCooldown\s*=\s*15\.0\s*;",
         "the 15-second cooldown"),
    ), "Workshop proxy refresh", errors)
    refresh = method_body(code, code, pairs, r"-\s*\(\s*void\s*\)\s*refresh\b")
    require_patterns(refresh, (
        (r"if\s*\(\s*_lastSucceededSourceWasProxy\s*&&\s*"
         r"PSPreferredWorkshopSource\s*\(\s*\)\s*==\s*PSWorkshopSourceMirror\s*&&\s*"
         r"_lastProxyRefreshUptime\s*>\s*0\s*\)\s*\{\s*"
         r"NSTimeInterval\s+(\w+)\s*=\s*NSProcessInfo\s*\.\s*processInfo\s*\.\s*systemUptime"
         r"\s*-\s*_lastProxyRefreshUptime\s*;\s*if\s*\(\s*\1\s*<\s*PSWorkshopProxyRefreshCooldown"
         r"\s*\)\s*\{[^{}]*\breturn\s*;[^{}]*\}\s*\}[^{}]*\bPSWorkshopActiveSources\s*\(",
         "the early cooldown return in mirror mode after a successful proxy refresh"),
        (r"\bsources\s*=\s*PSWorkshopActiveSources\s*\(", "the shared Workshop source plan"),
        (r"\bloadIndexFrom\s*:\s*sources\b[^;]*\bat\s*:\s*0\s*\]", "the initial source request"),
    ), "index refresh", errors)
    connection = method_body(code, code, pairs, r"-\s*\(\s*void\s*\)\s*testConnection\s*:")
    require_patterns(connection, (
        (r"\bPSWorkshopActiveSources\s*\(", "the shared Workshop source plan"),
        (r"\bsources\s+enumerateObjectsUsingBlock\s*:[^{]*\{[^{}]*"
         r"\bdataTaskWithURL\s*:\s*PSWorkshopURL\s*\(\s*address\s*\)",
         "a direct request for each configured source"),
        (r"\bPSDecodeWorkshop\s*\(", "validation of each source's index"),
    ), "Workshop connection test", errors)
    if re.search(
        r"\b(?:PSWorkshopProxyRefreshCooldown|PSWorkshopIsProxyURL|"
        r"_lastProxyRefreshUptime|_lastSucceededSourceWasProxy|loadIndexFrom)\b",
        connection,
    ):
        errors.append("Launcher: Workshop connection test must bypass the proxy refresh cooldown")
    load = method_body(code, code, pairs, r"-\s*\(\s*void\s*\)\s*loadIndexFrom\b")
    require_patterns(load, (
        (r"\bif\s*\(\s*!\s*entries\s*\)\s*\{[^{}]*\bloadIndexFrom\s*:\s*sources\b"
         r"[^;]*\bat\s*:\s*index\s*\+\s*1\s*\]\s*;[^{}]*\breturn\s*;\s*\}"
         r"\s*store\s*->\s*_lastSucceededSourceWasProxy\s*=\s*"
         r"PSWorkshopIsProxyURL\s*\(\s*sources\s*\[\s*index\s*\]\s*\)\s*;",
         "fallback on an invalid index and source tracking only after successful decoding"),
        (r"if\s*\(\s*PSWorkshopIsProxyURL\s*\(\s*sources\s*\[\s*index\s*\]\s*\)\s*\)\s*\{\s*"
         r"NSTimeInterval\s+(\w+)\s*=\s*NSProcessInfo\s*\.\s*processInfo\s*\.\s*systemUptime\s*;\s*"
         r"if\s*\(\s*_lastProxyRefreshUptime\s*>\s*0\s*&&\s*\(\s*\1\s*-\s*_lastProxyRefreshUptime"
         r"\s*\)\s*<\s*PSWorkshopProxyRefreshCooldown\s*\)\s*\{[^{}]*\breturn\s*;[^{}]*\}\s*"
         r"_lastProxyRefreshUptime\s*=\s*\1\s*;\s*\}[^{}]*\bdataTaskWithURL\s*:",
         "the per-proxy cooldown guard and uptime timestamp before the index request"),
    ), "index loader", errors)


def check_workshop_mode(source, code, pairs, errors):
    uses_webpage = method_body(source, code, pairs, r"\bPSWorkshopUsesWebpage\s*\(")
    download_page = method_body(source, code, pairs, r"\bPSWorkshopDownloadPageURL\s*\(")
    source_url = method_body(source, code, pairs, r"\bPSWorkshopSourceURL\s*\(")
    require_patterns(uses_webpage, (
        (r'\b(\w+)\s*=\s*entry\[@"downloadMode"\]\s*;\s*if\s*\(\s*\1\s*\)\s*'
         r'return\s*\[\s*\1\s+isEqualToString\s*:\s*@"webpage"\s*\]', "the explicit download mode override"),
        (r'\[\s*entry\[@"downloadUrls"\]\s+count\s*\]\s*==\s*0\s*&&\s*'
         r'PSWorkshopDownloadPageURL\s*\(\s*entry\s*\)\s*!=\s*nil',
         "webpage mode by default when a page exists and ZIP mirrors are absent"),
    ), "Workshop download mode", errors)
    require_patterns(download_page, (
        (r'@"downloadPageUrl"[^;]*\?\s*:\s*PSWorkshopSourceURL\s*\(', "fallback to the source URL"),
    ), "Workshop download page", errors)
    require_patterns(source_url, (
        (r'@"sourceUrl"[^;]*\?\s*:\s*PSWorkshopURL\s*\(\s*entry\[@"steamWorkshopUrl"\]',
         "fallback to the legacy Steam Workshop URL"),
    ), "Workshop source URL", errors)



def implementation(source, name):
    match = re.search(rf"@implementation\s+{name}\b(.*?)@end\b", source, re.DOTALL)
    return match.group(1) if match else ""


def check_workshop_controls(source, code, pairs, errors):
    stats_url = method_body(code, code, pairs, r"\bPSWorkshopStatsURL\s*\(")
    require_patterns(stats_url, (
        (r"\bPSWorkshopURL\s*\(", "the shared HTTPS URL validation"),
        (r"if\s*\([^;]*\burl\.query\b[^;]*\)\s*return\s+nil", "a query check"),
        (r"if\s*\([^;]*\burl\.fragment\b[^;]*\)\s*return\s+nil", "a fragment check"),
        (r"\bport\.integerValue\s*>\s*0\b[^;]*\bport\.integerValue\s*<=\s*65535\b", "valid TCP port bounds"),
    ), "Workshop stats base URL validation", errors)
    count_check = method_body(source, code, pairs, r"\bPSWorkshopCountIsValid\s*\(")
    require_patterns(count_check, (
        (r"\bCFGetTypeID\s*\([^;]*==\s*CFNumberGetTypeID\s*\(", "a numeric type check that excludes booleans"),
        (r"!\s*CFNumberIsFloatType\s*\(", "a floating-point rejection"),
        (r"\bcompare\s*:\s*@0\s*\]\s*!=\s*NSOrderedAscending\b", "a zero lower bound"),
        (r"\bcompare\s*:\s*@\(\s*LLONG_MAX\s*\)\s*\]\s*!=\s*NSOrderedDescending\b", "a signed 64-bit upper bound"),
    ), "Workshop statistic validation", errors)
    decoder = method_body(source, code, pairs, r"\bPSDecodeWorkshop\s*\(")
    require_patterns(decoder, (
        (r'root\[@"statsApiUrl"\][^;]*;[^;]*\bPSWorkshopStatsURL\s*\(', "stats base URL validation"),
        (r'for\s*\(\s*NSString\s*\*\s*key\s+in\s+' + objc_string_array_pattern(WORKSHOP_COUNT_FIELDS)
         + r'\s*\)\s*\{\s*if\s*\(\s*entry\[\s*key\s*\]\s*&&\s*!\s*'
         r'PSWorkshopCountIsValid\s*\(\s*entry\[\s*key\s*\]\s*\)\s*\)\s*return\s+nil\s*;',
         "validation of all optional counts in field order"),
    ), "Workshop index decoder", errors)

    steam_webpage = method_body(source, code, pairs, r"\bPSWorkshopIsSteamWebpage\s*\(")
    require_patterns(steam_webpage, (
        (r'return\s+PSWorkshopUsesWebpage\s*\(\s*entry\s*\)\s*&&\s*'
         r'\[\s*PSWorkshopDownloadPageURL\s*\(\s*entry\s*\)\.host\.lowercaseString\s+'
         r'containsString\s*:\s*@"steamcommunity\.com"\s*\]\s*;', "Steam webpage recognition"),
    ), "Workshop Steam download page", errors)
    transfer = method_body(source, code, pairs, r"\bPSWorkshopTransfer\s*\(")
    require_patterns(transfer, (
        (r"\bPSWorkshopIsSteamWebpage\s*\(\s*entry\s*\)", "the Steam download page check"),
        (r'@"Steam 创意工坊引导"', "the Steam guidance title"),
        (r'@"打开工坊页面"', "the Steam page action"),
    ), "Workshop transfer", errors)

    store = implementation(code, "PSWorkshopStore")
    for selector in (
        "downloadCountForEntry", "feedbackCountForEntry", "hasFeedbackForEntry",
        "brokenCountForEntry", "hasBrokenFeedbackForEntry",
        "isFeedbackPendingForEntry", "feedbackNoteForEntry", "toggleFeedbackForEntry",
        "reportDownloadForEntry", "ensureLiveRankingForSort", "liveRankForEntry",
        "liveRankingStatusForSort", "effectiveNexusPopularityForEntry",
        "effectiveNexusDownloadsForEntry", "effectiveCountForEntry",
    ):
        require_patterns(store, (
            (rf"(?m)^\s*-\s*\([^\r\n()]+\)\s*{selector}\s*:[^;{{]*\{{", f"the {selector}: method"),
        ), "Workshop store", errors)

    card = implementation(code, "PSWorkshopCard")
    detail = implementation(code, "PSWorkshopDetailViewController")
    feedback_button = implementation(code, "PSWorkshopFeedbackButton")
    for section, receiver in (
        (feedback_button, r"(?:self|super)"),
        (detail, r"(?:self\s*\.\s*)?_(?:brokenFeedback|feedback)"),
    ):
        if re.search(rf"\b{receiver}\s*\.\s*selected\s*=(?!=)|"
                     rf"\[\s*{receiver}\s+setSelected\s*:", section):
            errors.append("Launcher: Workshop feedback buttons must use their custom submitted state")
    if re.search(r"\bUIButtonTypeSystem\b", feedback_button) or re.search(
        r"\[\s*PSWorkshopFeedbackButton\s+buttonWithType\s*:\s*UIButtonTypeSystem\b", detail,
    ):
        errors.append("Launcher: Workshop feedback buttons must use a custom button type")
    require_patterns(card, (
        (r"\bPSWorkshopTitleRow\s*\(", "the shared title row"),
        (r"\bupdateMetricsForEntry\s*:[^;{}]*\bstore\s*:[^;{}]*\{[^{}]*\bdownloadCountForEntry\s*:"
         r"[^{}]*\bfeedbackCountForEntry\s*:", "the metrics update using both store counts"),
        (r"\beffectiveNexusPopularityForEntry\s*:.*?\beffectiveNexusDownloadsForEntry\s*:",
         "effective Nexus counts"),
        (r"\bliveRankForEntry\s*:\s*entry\s+sort\s*:\s*_activeSort\b.*?\b_sourceMetrics\.text\s*=",
         "rank text for the active source sort"),
    ), "Workshop card", errors)
    require_patterns(detail, (
        (r"\bPSWorkshopTitleRow\s*\(", "the shared title row"),
        (r"\btoggleFeedbackForEntry\s*:", "the feedback toggle"),
        (r"\bhasFeedbackForEntry\s*:", "the working feedback-selected state"),
        (r"\bhasBrokenFeedbackForEntry\s*:", "the broken feedback-selected state"),
        (r"\bbrokenCountForEntry\s*:", "the broken feedback count"),
        (r"\bworkshopChanged\s*:[^{}]*\{[^{}]*\[\s*self\s+updateSourceMetrics\s*\]",
         "updating source metrics when the store changes"),
        (r"\bPSWorkshopSourceMetricsGrid\s*\(\s*self\.entry\s*,\s*self\.store\s*\)",
         "the source metrics grid backed by the store"),
    ), "Workshop detail", errors)
    metric_counts = method_body(code, code, pairs, r"\bPSWorkshopSourceMetricCounts\s*\(")
    require_patterns(metric_counts, (
        (r"\[\s*store\s+effectiveCountForEntry\s*:\s*entry\s+key\s*:\s*key\s*\]",
         "effective source counts"),
    ), "Workshop detail source metrics", errors)
    title_row = method_body(code, code, pairs, r"\bPSWorkshopTitleRow\s*\(")
    require_patterns(title_row, (
        (r"\bPSWorkshopUpdateStatusPill\s*\(", "the verification status pill"),
        (r"\bpill\s+setContentCompressionResistancePriority\s*:\s*UILayoutPriorityRequired\b",
         "compression resistance for the status pill"),
    ), "Workshop title row", errors)

    workshop = implementation(code, "PSWorkshopViewController")
    source_sorts = (
        ("SteamPopularity", ("steamPopularity", "steamDownloads")),
        ("SteamDownloads", ("steamDownloads", "steamPopularity")),
        ("NexusPopularity", ("nexusPopularity", "nexusDownloads")),
        ("NexusDownloads", ("nexusDownloads", "nexusPopularity")),
    )
    sort_modes = ("Default", "Downloads", "Feedback") + tuple(mode for mode, _ in source_sorts)
    enum_cases = r"\s*,\s*".join(f"PSWorkshopSort{mode}" for mode in sort_modes)
    require_patterns(code, (
        (r"NS_ENUM\s*\(\s*NSInteger\s*,\s*PSWorkshopSort\s*\)\s*\{\s*" + enum_cases + r"\s*,?\s*\}",
         "all seven sort modes in display order"),
    ), "Workshop sort modes", errors)
    require_patterns(workshop, (
        (r"@selector\s*\(\s*sortPressed\s*:?\s*\)", "the sort control action"),
        (r"\bPSWorkshopSortFeedback\b", "feedback-count sorting"),
        (r"\bNSSortStable\b", "stable sorting"),
        (r"\bupdateMetricsForEntry\s*:[^;]*\bstore\s*:", "updating card metrics from the store"),
    ), "Workshop list", errors)
    refresh_entries = method_body(source, code, pairs, r"-\s*\(\s*void\s*\)\s*refreshEntries\b")
    require_patterns(refresh_entries, (
        (r"\b_visibleEntries\s*=\s*(?:_sort|sort)\s*==\s*PSWorkshopSortDefault\s*\?\s*\[matches\s+copy\]",
         "catalog order under default sorting"),
        (r"\bNSSortStable\b[^{}]*\{\s*if\s*\(\s*sourceSortKeys\s*\)\s*\{\s*"
         r"NSInteger\s+(\w+)\s*=\s*\[\s*store\s+liveRankForEntry\s*:\s*first\s+sort\s*:\s*sort\s*\]\s*;\s*"
         r"NSInteger\s+(\w+)\s*=\s*\[\s*store\s+liveRankForEntry\s*:\s*second\s+sort\s*:\s*sort\s*\]\s*;\s*"
         r"if\s*\(\s*\1\s*!=\s*NSNotFound\s*\|\|\s*\2\s*!=\s*NSNotFound\s*\)\s*\{\s*"
         r"return\s+\[\s*@\(\s*\1\s*\)\s+compare\s*:\s*@\(\s*\2\s*\)\s*\]\s*;\s*\}\s*\}\s*"
         r"for\s*\(\s*NSString\s*\*\s*key\s+in\s+sourceSortKeys\s*\)",
         "ascending live ranks before count fallback"),
        (r"for\s*\(\s*NSString\s*\*\s*key\s+in\s+sourceSortKeys\s*\)\s*\{\s*"
         r"NSNumber\s*\*\s*firstVal\s*=\s*@\(\s*\[store\s+effectiveCountForEntry\s*:\s*first\s+key\s*:\s*key\s*\]\s*\)\s*;\s*"
         r"NSNumber\s*\*\s*secondVal\s*=\s*@\(\s*\[store\s+effectiveCountForEntry\s*:\s*second\s+key\s*:\s*key\s*\]\s*\)\s*;"
         r"\s*NSComparisonResult\s+(\w+)\s*=\s*\[\s*secondVal\s+compare\s*:\s*firstVal\s*\]\s*;\s*"
         r"if\s*\(\s*\1\s*!=\s*NSOrderedSame\s*\)\s*return\s+\1\s*;",
         "descending source counts with priority for the first non-tie"),
        (r"\bNSComparisonResult\s+(\w+)\s*=\s*\[\s*secondDownloads\s+compare\s*:\s*firstDownloads\s*\]\s*;\s*"
         r"if\s*\(\s*sourceSortKeys\s*\)\s*return\s+\1\s*;",
         "local download counts as the source-sort tie breaker"),
        (r"\bliveRankingStatusForSort\s*:\s*sort\b.*?\b_status\.text\s*=",
         "the active live ranking status"),
    ), "Workshop list", errors)
    for mode, keys in source_sorts:
        require_patterns(refresh_entries, (
            (rf"\bcase\s+PSWorkshopSort{mode}\s*:\s*sourceSortKeys\s*=\s*"
             + objc_string_array_pattern(keys) + r"\s*;\s*break\s*;", f"the {mode} key priority"),
        ), "Workshop list", errors)
    for function, labels in (
        ("PSWorkshopSortTitles", ("默认", "本端下载量", "自测可用", "Steam 热度", "Steam 最多下载", "N站热度", "N站最多下载")),
        ("PSWorkshopSortShortTitles", ("默认", "本端下载", "自测可用", "Steam热度", "Steam下载", "N站热度", "N站下载")),
    ):
        sort_labels = method_body(source, code, pairs, rf"\b{function}\s*\(")
        require_patterns(sort_labels, (
            (r"\breturn\s+" + objc_string_array_pattern(labels) + r"\s*;", "all seven labels in enum order"),
        ), function, errors)
    sort_button = method_body(source, code, pairs, r"-\s*\(\s*void\s*\)\s*updateSortButton\b")
    require_patterns(sort_button, (
        (r"\bsetTitle\s*:\s*PSWorkshopSortShortTitles\s*\(\s*\)\s*\[\s*_sort\s*\]\s+forState\s*:",
         "the compact sort label in the button title"),
        (r'\baccessibilityLabel\s*=\s*\[\s*NSString\s+stringWithFormat\s*:\s*@"排序：%@"\s*,\s*'
         r"PSWorkshopSortTitles\s*\(\s*\)\s*\[\s*_sort\s*\]\s*\]",
         "the full sort label in the accessibility label"),
    ), "Workshop sort button", errors)
    sort_action = method_body(code, code, pairs, r"-\s*\(\s*void\s*\)\s*sortPressed\b")
    require_patterns(sort_action, (
        (r"\bUIAlertControllerStyleActionSheet\b", "the sort action sheet"),
        (r"\bpopoverPresentationController\.sourceView\s*=\s*_sortButton\b", "the sort button popover anchor"),
        (r"\bpopoverPresentationController\.sourceRect\s*=\s*_sortButton\.bounds\b", "the sort button popover bounds"),
        (r"\[\s*controller\.store\s+ensureLiveRankingForSort\s*:\s*sort\s+force\s*:\s*NO\s*\]\s*;"
         r"\s*\[\s*controller\s+refreshEntries\s*\]", "fetching live rankings before updating the list"),
    ), "Workshop sort action", errors)
    refresh_action = method_body(code, code, pairs, r"-\s*\(\s*void\s*\)\s*refreshIndex\b")
    require_patterns(refresh_action, (
        (r"if\s*\(\s*PSWorkshopSortIsExternal\s*\(\s*_sort\s*\)\s*\)\s*"
         r"\[\s*self\.store\s+ensureLiveRankingForSort\s*:\s*_sort\s+force\s*:\s*YES\s*\]",
         "forcing a live ranking refresh for external sorts"),
        (r"\[\s*self\.store\s+refresh\s*\]", "refreshing the catalog"),
    ), "Workshop refresh action", errors)
    for metric in ("download", "feedback"):
        require_patterns(workshop, (
            (rf"\b(\w+)\s*=\s*@\(\[store\s+{metric}CountForEntry\s*:\s*first\s*\]\);.*?"
             rf"\b(\w+)\s*=\s*@\(\[store\s+{metric}CountForEntry\s*:\s*second\s*\]\);.*?"
             r"\[\s*\2\s+compare\s*:\s*\1\s*\]", f"descending {metric} counts"),
        ), "Workshop list", errors)

    settings = implementation(source, "PSSettingsViewController")
    require_patterns(settings, (
        (r"\[\s*self\s+confirmCacheClear\s*:", "the cache confirmation action"),
        (r"\btestRepository\b.*?\btestConnection\s*:", "the Workshop connectivity test"),
        (r"\beditSourceURL\b", "the custom source editor"),
    ), "launcher settings", errors)
    cache_confirmation = method_body(source, code, pairs, r"-\s*\(\s*void\s*\)\s*confirmCacheClear\s*:")
    require_patterns(cache_confirmation, (
        (r"\bUIAlertActionStyleDestructive\b.*?\bself\.store\s+clearCache\s*:", "index cache cleanup after confirmation"),
        (r"\bPSImageLoader\.sharedLoader\s+clearCache\s*:", "preview cache cleanup"),
        (r'@"port-mod-diagnostics\.txt"', "cleanup of the mod diagnostics log"),
        (r'@"ModImports/result\.txt"|@"ModImports"[^;]*@"result\.txt"', "cleanup of the import result log"),
    ), "launcher cache confirmation", errors)
    loader = implementation(code, "PSImageLoader")
    require_patterns(loader, (
        (r"\bclearCache\s*:[^{}]*\{[^;]*\+\+\s*_cacheGeneration\b[^}]*\bremoveAllObjects\b"
         r"[^}]*\bPSRemoveCachedFile\s*\(", "cache eviction and invalidation of in-flight preview requests"),
    ), "preview image loader", errors)


def check_workshop_preview(source, code, pairs, errors):
    cache_key = method_body(code, code, pairs, r"\bPSWorkshopPreviewCacheKey\s*\(")
    require_patterns(cache_key, (
        (r"\babsoluteString\b.*?\bCC_SHA256\s*\(", "SHA-256 of the preview URL"),
    ), "preview cache key", errors)
    url_check = method_body(source, code, pairs, r"\bPSWorkshopURL\s*\(")
    require_patterns(url_check, (
        (r'\bscheme\b[^;]*@"https"[^;]*\bhost\b', "an HTTPS scheme and host check"),
        (r"!\s*\w+\.(?:user|percentEncodedUser)\b", "a credentials check"),
    ), "Workshop URL validation", errors)
    loader = implementation(source, "PSImageLoader")
    require_patterns(loader, (
        (r"\bNSCache\b[^;]*\*\s*(\w+)\s*;.*?\b\1\s+objectForKey:.*?\b\1\s+setObject:",
         "memory cache reads and writes"),
        (r'\bNSCachesDirectory\b[^;]*@"workshop-previews"', "the preview caches directory"),
        (r"\bephemeralSessionConfiguration\b", "an ephemeral session"),
        (r"\btimeoutIntervalForRequest\s*=\s*8(?:\.0+)?\s*;", "an eight-second request timeout"),
        (r"\btimeoutIntervalForResource\s*=\s*8(?:\.0+)?\s*;", "an eight-second resource timeout"),
        (r"\bwillPerformHTTPRedirection\b[^{}]*\{\s*\w+\s*\(\s*PSWorkshopURL\s*\("
         r"\s*request\.URL\.absoluteString\s*\)\s*\?\s*request\s*:\s*nil", "the HTTPS redirect check"),
        (r"\bif\s*\(\s*!\s*PSWorkshopURL\s*\(\s*url\.absoluteString\s*\)", "the initial HTTPS check"),
        (r"\bPSWorkshopPreviewCacheKey\s*\(\s*url\s*\)", "the URL-derived cache key"),
        (r"\bdownloadTaskWithURL\s*:\s*url\b.*?\bPSWorkshopURL\s*\(\s*\w+\.URL\.absoluteString",
         "the final response HTTPS check"),
        (r"\bPSWorkshopPreviewImage\s*\(\s*PSWorkshopPreviewData\s*\(", "decoding from disk cache"),
        (r"\b(\w+)\s*=\s*PSWorkshopPreviewImage\s*\(\s*data\s*\)\s*;\s*"
         r"@synchronized\s*\(\s*self\s*\)\s*\{\s*if\s*\(\s*\w+\s*==\s*self->_cacheGeneration\s*&&\s*\1\b"
         r"[^{}]*\{[^{}]*\bwriteToURL\s*:[^;]*\bNSDataWritingAtomic\b",
         "decoding and checking cache generation before an atomic disk write"),
    ), "preview image loader", errors)
    preview = implementation(source, "PSWorkshopPreviewView")
    require_patterns(preview, (
        (r'@"previewUrl".*?@"previewUrls"', "primary URL followed by mirror URLs"),
        (r"\b_representedURL\s*=\s*nil\s*;[^;]*\b_previewRequest\s*=.*?"
         r"\bself\.image\s*=.*?\bloadPreviewAtIndex\s*:\s*0\b", "resetting the placeholder when the URLs change"),
        (r"\b_previewRequest\s*!=\s*request\b[^;]*!\s*\[[^;]*\b_representedURL\s+isEqual\s*:\s*url\s*\]"
         r"[^;]*\breturn\s*;.*?\bpreview\.image\s*=\s*image\b", "reuse guards before assigning an image"),
        (r"\bloadPreviewAtIndex\s*:\s*index\s*\+\s*1\b", "preview mirror fallback"),
    ), "preview view", errors)


def check_save_archive(source, code, pairs, errors):
    require_patterns(code, (
        (r"(?m)^[ \t]*#\s*import\s*<zlib\.h>", "the zlib import"),
    ), "save archive", errors)
    if re.search(r"@(?:try|catch|finally|throw)\b", code):
        errors.append("Launcher: Objective-C exceptions are disabled for the launcher")

    create = method_body(source, code, pairs, r"\bPSCreateSaveZipArchive\s*\(")
    require_patterns(create, (
        (r'@"save-archive\.json"', "the archive manifest filename"),
        (r'@"probably-stolen-save-archive"', "the archive format identifier"),
        (r"\bcrc32\s*\(", "CRC generation"),
        (r"\bdeflateInit2\s*\(", "ZIP deflate compression"),
    ), "save archive creation", errors)

    extract = method_body(source, code, pairs, r"\bPSExtractSaveZipArchive\s*\(")
    require_patterns(extract, (
        (r"\bcrc32\s*\(", "CRC verification"),
        (r"\binflateInit2\s*\(", "ZIP deflate decompression"),
        (r'\bhasPrefix\s*:\s*@"/"', "the absolute-path check"),
        (r'@":"', "the path colon check"),
        (r'@"\.\."', "the parent-directory component check"),
        (r'@"\."', "the current-directory component check"),
        (r'@""', "the empty path component check"),
        (r"\bcomponents\s*\.\s*count\b", "the path component count"),
        (r"\bwrapper\b", "the common wrapper directory check"),
    ), "save archive extraction", errors)

    apply = method_body(source, code, pairs, r"\bPSApplyStagedSaveFiles\s*\(")
    require_patterns(apply, (
        (r'@"SaveBackups"', "the save backup directory"),
        (r"\bPSCreateSaveZipArchive\s*\(", "the backup archive creation"),
    ), "save archive import", errors)

    popover_anchor = (
        (r"\bpopoverPresentationController\s*\.\s*sourceView\s*=(?!=)", "the iPad popover source view"),
        (r"\bpopoverPresentationController\s*\.\s*sourceRect\s*=(?!=)", "the iPad popover source rect"),
    )
    coordinator = implementation(code, "PSSaveTransferCoordinator")
    export = method_body(coordinator, coordinator, balanced_delimiters(coordinator, errors),
                         r"-\s*\(\s*void\s*\)\s*exportSavesFromAnchorView\s*:")
    require_patterns(export, (
        (r"\bUIActivityViewController\b", "the activity share sheet"),
        *popover_anchor,
    ), "save archive export", errors)

    home = implementation(code, "PSHomeViewController")
    home_action = method_body(home, home, balanced_delimiters(home, errors),
                              r"-\s*\(\s*void\s*\)\s*manageSaves\s*:")
    require_patterns(home_action, (
        (r"\bUIAlertControllerStyleActionSheet\b", "the save management action sheet"),
        *popover_anchor,
    ), "Home save management", errors)

    settings = implementation(source, "PSSettingsViewController")
    require_patterns(settings, (
        (r'@"存档管理"', "the save management section"),
        (r"\[\s*[^\[\];]+\s+exportSavesFromAnchorView\s*:", "delegating save export"),
        (r"\[\s*[^\[\];]+\s+importSaves\s*\]", "delegating save import"),
    ), "Settings save management", errors)


def check_mod_update_checker(source, code, pairs, errors):
    if re.search(r"api\.github\.com", source):
        errors.append("Launcher: GitHub-sourced mods must not query api.github.com directly from the device")

    for helper in (
        "PSWorkshopEntryIsGitHub", "PSParseVersionComponents", "PSCompareVersionStrings",
        "PSVersionIsNewer", "PSExtractVersionFromText", "PSInstalledModManifestMtime",
    ):
        require_patterns(code, (
            (rf"\b{helper}\s*\(", f"the {helper} helper"),
        ), "mod update checker", errors)

    store = implementation(source, "PSWorkshopStore")
    for selector in (
        "installedModUpdates", "isCheckingUpdates", "updateCheckStatus",
        "entryForModID", "updateInfoForModID", "canUpdateEntry",
        "downloadUpdateForEntry", "checkInstalledModUpdatesManual",
    ):
        require_patterns(store, (
            (rf"(?m)^\s*-\s*\([^\r\n()]+\)\s*{selector}\b", f"the {selector} method"),
        ), "Workshop store update checker", errors)

    checker = method_body(source, code, pairs, r"-\s*\(\s*void\s*\)\s*checkInstalledModUpdatesManual\s*:")
    require_patterns(checker, (
        (r'@"https://api\.nexusmods\.com/v2/graphql"', "Nexus Mods v2 GraphQL endpoint"),
        (r"\bmodId\s+version\s+updatedAt\b", "Nexus GraphQL fields modId, version, updatedAt"),
        (r'@"https://www\.nexusmods\.com/probablystolen/mods/%@\?tab=files"', "Nexus Mods files page URL"),
        (r'@"https://api\.steampowered\.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/"',
         "Steam GetPublishedFileDetails batch endpoint"),
        (r"\blocalMtime\s*\+\s*120(?:\.0+)?\b", "the 120-second Steam mtime grace buffer"),
        (r'@"https://steamcommunity\.com/sharedfiles/filedetails/\?id=%@"', "Steam Workshop item URL"),
        (r"\bPSVersionIsNewer\s*\(", "numeric semver comparison"),
    ), "installed mod update checker", errors)

    root = implementation(code, "PSLauncherRootController")
    require_patterns(root, (
        (r"\b_library\.store\s*=\s*_store\s*;", "wiring the store into the Library controller"),
        (r"\[\s*_store\s+checkInstalledModUpdatesManual\s*:\s*NO\b", "automatic startup update check"),
    ), "launcher root controller", errors)

    cell = implementation(source, "PSLibraryInstalledModCell")
    require_patterns(cell, (
        (r"\bPSWorkshopStatusPill\b", "the update status pill"),
        (r"\bonUpdateAction\b", "the update action callback"),
    ), "Library installed mod cell", errors)

    library = implementation(source, "PSLibraryViewController")
    require_patterns(library, (
        (r'@"检查更新"', "the manual check updates button"),
        (r'@"检查中…"', "the checking state label"),
        (r"@selector\s*\(\s*checkUpdatesPressed\s*\)", "the check updates button action"),
        (r"\bPSLibraryInstalledModCell\b", "the custom installed mod cell"),
        (r"\bpopoverPresentationController\.sourceView\s*=(?!=)", "the iPad popover source view"),
        (r"\bpopoverPresentationController\.sourceRect\s*=(?!=)", "the iPad popover source rect"),
    ), "Library update UI", errors)


def check_static_helper_order(code, errors):
    decl_positions = {}
    decl_pattern = re.compile(
        r"(?m)^static\s+(?:inline\s+)?[A-Za-z_][\w\s<>,*]*?\b(PS[A-Za-z0-9_]+)\s*\([^;{}]*\)\s*([;{])"
    )
    for match in decl_pattern.finditer(code):
        name = match.group(1)
        pos = match.start(1)
        if name not in decl_positions or pos < decl_positions[name]:
            decl_positions[name] = pos
    for name, first_decl in decl_positions.items():
        for call in re.finditer(rf"\b{re.escape(name)}\s*\(", code):
            if call.start() < first_decl:
                line = code.count("\n", 0, call.start()) + 1
                errors.append(
                    f"Launcher: static helper {name} is called at line {line} before its declaration/definition"
                )
                break


def check_mod_identity_matching(source, code, pairs, errors):
    decoder = method_body(source, code, pairs, r"\bPSDecodeWorkshop\s*\(")
    require_patterns(decoder, (
        (r'@"assemblyName"', "optional assemblyName decoding"),
        (r'@"githubRepo"', "optional githubRepo decoding"),
        (r'@"steamWorkshopId"', "optional steamWorkshopId decoding"),
        (r'@"nexusModId"', "optional nexusModId decoding"),
        (r'@"aliases"', "optional aliases decoding"),
    ), "Workshop multi-source identity decoder", errors)

    steam_id = method_body(source, code, pairs, r"\bPSWorkshopSteamWorkshopId\s*\(")
    require_patterns(steam_id, (
        (r'entry\[@"steamWorkshopId"\].*?@"sourceUrl"', "direct steamWorkshopId check before URL fallback"),
    ), "Steam Workshop ID extraction", errors)

    nexus_id = method_body(source, code, pairs, r"\bPSWorkshopNexusModId\s*\(")
    require_patterns(nexus_id, (
        (r'entry\[@"nexusModId"\].*?@"sourceUrl"', "direct nexusModId check before URL fallback"),
    ), "Nexus Mod ID extraction", errors)

    is_github = method_body(source, code, pairs, r"\bPSWorkshopEntryIsGitHub\s*\(")
    require_patterns(is_github, (
        (r'entry\[@"githubRepo"\]', "githubRepo recognition"),
    ), "GitHub entry detection", errors)

    for helper in ("PSAssemblyStemFromName", "PSNormalizeModTitle", "PSNormalizedModTitleVariants", "PSInstalledModRecord"):
        require_patterns(code, (
            (rf"\b{helper}\s*\(", f"the {helper} helper"),
        ), "mod identity matching", errors)

    manifest_reader = implementation(source, "PSModManifestReader")
    require_patterns(manifest_reader, (
        (r'@"Author"', "manifest Author parsing"),
        (r'@"Assemblies"', "manifest Assemblies parsing"),
        (r'@"dll"', "local folder DLL scanning"),
        (r"-\s*\([^\r\n()]+\)\s*assemblyNames\b", "the assemblyNames property"),
    ), "local mod manifest reader", errors)

    store = implementation(source, "PSWorkshopStore")
    require_patterns(store, (
        (r"(?m)^\s*-\s*\([^\r\n()]+\)\s*entryForInstalledMod\s*:[^{;]*\bmatchTier\s*:", "entryForInstalledMod:matchTier:"),
        (r'@"exact".*?@"assembly".*?@"heuristic"', "three-tier matching (exact, assembly, heuristic)"),
        (r"\bentryForInstalledMod\s*:[^;]*\bmatchTier\s*:", "using multi-tier matching in store"),
        (r"-\s*\(\s*BOOL\s*\)\s*isInstalled\s*:[^{;]*\{[^{}]*_installedMatchedEntryIds\b",
         "multi-tier installed detection in isInstalled:"),
    ), "Workshop store identity matching", errors)

    library = implementation(source, "PSLibraryViewController")
    require_patterns(library, (
        (r"\bentryForInstalledMod\s*:[^;]*\bmatchTier\s*:", "resolving market entry for locally installed mods"),
        (r'@"已关联市场"', "the market-linked status cue"),
    ), "Library identity UI", errors)


def check_workshop_ux_upgrades(source, code, pairs, errors):
    available_sources = method_body(source, code, pairs, r"\bPSWorkshopAvailableSources\s*\(")
    require_patterns(available_sources, (
        (r'@"github"', "GitHub source entry"),
        (r'@"nexus"', "Nexus Mods source entry"),
        (r'@"steam"', "Steam Workshop source entry"),
        (r'@"other"', "fallback source entry"),
        (r"\?tab=files", "Nexus files tab URL for downloads"),
        (r"\bPSWorkshopNexusModId\s*\(\s*entry\s*\)", "Nexus Mod ID lookup"),
        (r"\bPSWorkshopSteamWorkshopId\s*\(\s*entry\s*\)", "Steam Workshop ID lookup"),
    ), "Workshop multi-source resolver", errors)

    open_source = method_body(source, code, pairs, r"\bPSWorkshopOpenSource\s*\(")
    require_patterns(open_source, (
        (r"\bPSWorkshopAvailableSources\s*\(\s*entry\s*,\s*NO\s*\)", "collecting all source links"),
        (r'@"选择模组来源页面"', "multi-source page picker title"),
        (r"\bUIAlertControllerStyleActionSheet\b", "multi-source page picker action sheet"),
        (r"\bpopoverPresentationController\.sourceView\s*=", "iPad popover sourceView for source picker"),
        (r"\bpopoverPresentationController\.sourceRect\s*=", "iPad popover sourceRect for source picker"),
    ), "Workshop source link picker", errors)

    transfer = method_body(source, code, pairs, r"\bPSWorkshopTransfer\s*\(")
    require_patterns(transfer, (
        (r"\bPSWorkshopAvailableSources\s*\(\s*entry\s*,\s*YES\s*\)", "collecting all download sources"),
        (r'@"选择下载来源"', "multi-source download picker title"),
        (r"\bUIAlertControllerStyleActionSheet\b", "multi-source download picker action sheet"),
        (r"\bpopoverPresentationController\.sourceView\s*=", "iPad popover sourceView for download picker"),
        (r"\bpopoverPresentationController\.sourceRect\s*=", "iPad popover sourceRect for download picker"),
    ), "Workshop multi-source download picker", errors)

    require_patterns(source, (
        (r'PSWorkshopLayoutModeKey\s*=\s*@"PSWorkshopLayoutMode"', "NSUserDefaults key for layout mode"),
        (r"NS_ENUM\s*\(\s*NSInteger\s*,\s*PSWorkshopLayoutMode\s*\)\s*\{\s*"
         r"PSWorkshopLayoutSingleColumn\s*=\s*0\s*,\s*"
         r"PSWorkshopLayoutTwoColumnMasonry\s*=\s*1\s*,\s*"
         r"PSWorkshopLayoutCompactTwoColumn\s*=\s*2\s*,?\s*\}",
         "all three PSWorkshopLayoutMode cases"),
    ), "Workshop layout mode enum", errors)

    masonry = implementation(code, "PSWorkshopMasonryLayout")
    require_patterns(masonry, (
        (r"-\s*\(\s*void\s*\)\s*prepareLayout\b", "prepareLayout implementation"),
        (r"-\s*\(\s*CGSize\s*\)\s*collectionViewContentSize\b", "collectionViewContentSize implementation"),
        (r"-\s*\(\s*BOOL\s*\)\s*shouldInvalidateLayoutForBoundsChange\s*:", "width-change layout invalidation"),
        (r"\bheightForItemAtIndexPath\s*:[^;]*\bwidth\s*:", "delegate item height measurement"),
    ), "Workshop masonry layout", errors)

    card = implementation(code, "PSWorkshopCard")
    require_patterns(card, (
        (r"-\s*\(\s*void\s*\)\s*applyCompact\s*:\s*\(\s*BOOL\s*\)\s*compact\s+hidePreview\s*:\s*\(\s*BOOL\s*\)\s*hidePreview\b",
         "compact and hidePreview card configuration"),
        (r"\bPSWorkshopAvailableSources\s*\(\s*entry\s*,\s*NO\s*\)\.count\s*==\s*0\b",
         "multi-source visibility check for card source button"),
    ), "Workshop card responsive layout", errors)

    workshop = implementation(source, "PSWorkshopViewController")
    require_patterns(workshop, (
        (r"\bPSWorkshopMasonryLayout\b", "using PSWorkshopMasonryLayout"),
        (r"@selector\s*\(\s*layoutPressed\s*\)", "layout mode switcher button action"),
        (r"\bupdateLayoutButton\b", "updating layout switcher button"),
        (r"\bPSWorkshopLayoutModeKey\b", "persisting layout mode to NSUserDefaults"),
        (r'@"单列大图".*?@"双列图文（瀑布流）".*?@"双列无图（紧凑）"|PSWorkshopLayoutModeTitles\s*\(\s*\)',
         "layout mode titles"),
    ), "Workshop masonry & layout switcher", errors)

    layout_action = method_body(source, code, pairs, r"-\s*\(\s*void\s*\)\s*layoutPressed\b")
    require_patterns(layout_action, (
        (r"\bUIAlertControllerStyleActionSheet\b", "layout mode action sheet"),
        (r"\bpopoverPresentationController\.sourceView\s*=\s*_layoutButton\b", "layout button popover sourceView"),
        (r"\bpopoverPresentationController\.sourceRect\s*=\s*_layoutButton\.bounds\b", "layout button popover sourceRect"),
    ), "Workshop layout switcher action", errors)

    detail = implementation(code, "PSWorkshopDetailViewController")
    require_patterns(detail, (
        (r"\bPSWorkshopAvailableSources\s*\(\s*self\.entry\s*,\s*NO\s*\)\.count\s*>\s*0\b",
         "multi-source visibility check for detail source button"),
    ), "Workshop detail multi-source button", errors)


def check_steam_workshop_ui(source, code, pairs, errors):
    require_patterns(source, (
        (r'(?m)^[ \t]*#\s*import\s*"PSSteamWorkshop\.h"', "the PSSteamWorkshop.h import"),
    ), "Steam Workshop integration", errors)

    disclaimer = implementation(source, "PSSteamDisclaimerViewController")
    require_patterns(disclaimer, (
        (r'@"Steam 登录与下载免责声明"', "the disclaimer sheet title"),
        (r"UU 加速器", "the accelerator reminder in disclaimer"),
        (r"开源", "the open-source statement in disclaimer"),
        (r"钥匙串", "the local Keychain storage statement in disclaimer"),
        (r"\[\s*\[\s*PSSteamWorkshopClient\s+sharedClient\s*\]\s+setDisclaimerAccepted\s*:\s*YES\s*\]",
         "persisting disclaimer acceptance"),
    ), "Steam disclaimer controller", errors)
    if re.search(r"\bsetDisclaimerAccepted\s*:\s*NO\b", code):
        errors.append("Launcher: Steam disclaimer must not allow revoking acceptance (setDisclaimerAccepted:NO found)")
    if re.search(r"\brevokePressed\b", disclaimer):
        errors.append("Launcher: Steam disclaimer controller must not expose a revoke action")

    login = implementation(source, "PSSteamLoginViewController")
    require_patterns(login, (
        (r"UU 加速器", "the top accelerator notice banner"),
        (r'@"扫码登录（推荐）"', "the QR login segment"),
        (r'@"账号密码登录"', "the password login segment"),
        (r"\bbeginQRLoginWithChallengeHandler\s*:", "QR login initiation"),
        (r"\bbeginPasswordLoginWithAccount\s*:", "password login initiation"),
        (r"\bsubmitSteamGuardCode\s*:", "Steam Guard code submission"),
        (r"\bPSSteamGuardTypeDeviceConfirmation\b", "Steam Guard mobile confirmation handling"),
        (r"\bcancelAuth\b", "canceling in-flight Steam auth"),
    ), "Steam login controller", errors)

    gate = method_body(source, code, pairs, r"\bPSSteamEnsureDisclaimerThen\s*\(")
    require_patterns(gate, (
        (r"\bhasAcceptedDisclaimer\b", "checking hasAcceptedDisclaimer before proceeding"),
        (r"\bPSSteamDisclaimerViewController\b", "presenting the disclaimer modal when not accepted"),
    ), "Steam disclaimer gate", errors)

    options = method_body(source, code, pairs, r"\bPSSteamPresentDownloadOptions\s*\(")
    require_patterns(options, (
        (r'@"Steam 创意工坊下载"', "the Steam download options sheet title"),
        (r"\bUIAlertControllerStyleActionSheet\b", "the Steam download action sheet"),
        (r"\bPSSteamStartDirectDownload\s*\(", "starting direct Steam download"),
        (r'@"在浏览器打开 Steam 页面"', "the browser fallback action"),
        (r"\bpopoverPresentationController\.sourceView\s*=", "iPad popover sourceView for Steam download sheet"),
        (r"\bpopoverPresentationController\.sourceRect\s*=", "iPad popover sourceRect for Steam download sheet"),
    ), "Steam download options sheet", errors)

    direct = method_body(source, code, pairs, r"\bPSSteamExecuteDirectDownload\s*\(")
    require_patterns(direct, (
        (r'@"正在从 Steam 下载模组"', "the Steam download progress alert"),
        (r"\bdownloadWorkshopItem\s*:", "calling PSSteamWorkshopClient downloadWorkshopItem:"),
        (r"\bcancelDownload\b", "canceling an active Steam download"),
        (r"\[\s*store\s+reloadLocalState\s*\]", "reloading local store state after install"),
    ), "Steam direct download execution", errors)

    transfer = method_body(source, code, pairs, r"\bPSWorkshopTransfer\s*\(")
    require_patterns(transfer, (
        (r"\bPSSteamPresentDownloadOptions\s*\(", "routing Steam mods to the Steam download options sheet"),
    ), "Workshop Steam transfer wiring", errors)

    settings = implementation(source, "PSSettingsViewController")
    require_patterns(settings, (
        (r'@"Steam 账号与工坊下载"', "the Steam account settings section"),
        (r'@"登录 Steam（扫码 / 账密）"', "the Steam login row"),
        (r'@"退出 Steam 登录"', "the Steam logout row"),
        (r'@"查看 Steam 安全与免责声明"', "the Steam disclaimer review row"),
        (r"\bconfirmSteamLogout\b", "the Steam logout confirmation"),
        (r"\[\s*\[\s*PSSteamWorkshopClient\s+sharedClient\s*\]\s+logout\s*\]", "calling logout from settings"),
    ), "Settings Steam account section", errors)


def check_nexus_workshop_ui(source, code, pairs, errors):
    require_patterns(source, (
        (r'(?m)^[ \t]*#\s*import\s*"PSNexusWorkshop\.h"', "the PSNexusWorkshop.h import"),
        (r'\bPSNexusAuthChanged\s*=\s*@"PSNexusAuthChanged"', "the PSNexusAuthChanged notification constant"),
    ), "Nexus Workshop integration", errors)

    options = method_body(source, code, pairs, r"\bPSNexusPresentDownloadOptions\s*\(")
    require_patterns(options, (
        (r'@"Nexus Mods 下载"', "the Nexus download options sheet title"),
        (r"\bUIAlertControllerStyleActionSheet\b", "the Nexus download action sheet"),
        (r"\bdownloadOrOpenMod\s*:", "calling PSNexusWorkshopClient downloadOrOpenMod:"),
        (r'@"在外部 Safari 浏览器打开"', "the external Safari fallback action"),
        (r"\[\s*store\s+reloadLocalState\s*\]", "reloading local store state after Nexus install"),
        (r"\bPSNotifyFilesChanged\s*\(\s*\)", "notifying file changes after Nexus install"),
        (r"\bpopoverPresentationController\.sourceView\s*=", "iPad popover sourceView for Nexus download sheet"),
        (r"\bpopoverPresentationController\.sourceRect\s*=", "iPad popover sourceRect for Nexus download sheet"),
    ), "Nexus download options sheet", errors)

    transfer = method_body(source, code, pairs, r"\bPSWorkshopTransfer\s*\(")
    require_patterns(transfer, (
        (r"\bPSNexusPresentDownloadOptions\s*\(", "routing Nexus mods to the Nexus download options sheet"),
    ), "Workshop Nexus transfer wiring", errors)

    settings = implementation(source, "PSSettingsViewController")
    require_patterns(settings, (
        (r"\bPSNexusAuthChanged\b", "observing PSNexusAuthChanged in settings"),
        (r'@"Nexus Mods（N 站）账号与下载"', "the Nexus Mods settings section"),
        (r'@"N 站网页登录"', "the Nexus web login row"),
        (r'@"清除 N 站网页登录状态"', "the Nexus cookie clear row"),
        (r'@"Nexus API Key（可选 · 会员高速直下）"', "the Nexus API Key row"),
        (r'@"N 站内置页面默认启用中文翻译"', "the Nexus translation toggle row"),
        (r"\bpresentAccountLoginFrom\s*:", "presenting Nexus web account login"),
        (r"\bclearWebCookiesWithCompletion\s*:", "clearing Nexus web cookies"),
        (r"\bsaveAndValidateAPIKey\s*:", "validating and saving Nexus API Key"),
        (r"\bclearAPIKey\b", "clearing Nexus API Key"),
        (r"\bwebTranslationEnabled\b", "binding Nexus web translation toggle"),
    ), "Settings Nexus Mods section", errors)


def check_launcher(source, errors):
    code = mask(source)
    pairs = balanced_delimiters(code, errors)
    check_objc_blocks(code, errors)
    check_static_helper_order(code, errors)
    check_abi(mask(source, keep_literals=True), code, errors)
    last_end = code.rfind("@end")
    if last_end != -1 and code[last_end + 4:].strip():
        errors.append("Launcher: unexpected tokens after the final @end")
    conditionals = []
    for match in re.finditer(r"(?m)^\s*#\s*(if|ifdef|ifndef|elif|else|endif)\b", code):
        directive = match.group(1)
        if directive in ("if", "ifdef", "ifndef"):
            conditionals.append(False)
        elif not conditionals or (directive != "endif" and conditionals[-1]):
            errors.append(f"Launcher: unexpected #{directive}")
        elif directive == "endif":
            conditionals.pop()
        elif directive == "else":
            conditionals[-1] = True
    if conditionals:
        errors.append("Launcher: unterminated preprocessor conditional")
    check_rotation_handoff(code, pairs, errors)
    literals = mask(source, keep_literals=True)
    check_workshop_refresh(literals, code, pairs, errors)
    check_workshop_mode(literals, code, pairs, errors)
    check_workshop_preview(literals, code, pairs, errors)
    check_workshop_controls(literals, code, pairs, errors)
    check_save_archive(literals, code, pairs, errors)
    check_mod_update_checker(literals, code, pairs, errors)
    check_mod_identity_matching(literals, code, pairs, errors)
    check_workshop_ux_upgrades(literals, code, pairs, errors)
    check_steam_workshop_ui(literals, code, pairs, errors)
    check_nexus_workshop_ui(literals, code, pairs, errors)
    ranges = availability_ranges(code, pairs)
    for symbols, minimum in ((IOS16, 16), (IOS15, 15), (IOS14, 14)):
        for match in symbols.finditer(code):
            enclosing = [version for start, end, version in ranges if start <= match.start() < end]
            if minimum == 16 and (16,) not in enclosing:
                errors.append(f"Launcher: {match.group()} needs an iOS 16.0 availability guard")
            elif minimum < 16 and not any(version >= (minimum,) for version in enclosing):
                errors.append(f"Launcher: {match.group()} needs an iOS {minimum} availability guard")

    # UIKit accepts an item/anchor or a source view with a source rect.
    if re.search(r"\bUIActivityViewController\b", code):
        popover = re.search(r"\bpopoverPresentationController\b", code)
        item = re.search(r"\b(?:(?:barButtonItem|sourceItem)\s*=|set(?:BarButtonItem|SourceItem)\s*:)", code)
        view = re.search(r"\b(?:sourceView\s*=|setSourceView\s*:)", code)
        rect = re.search(r"\b(?:sourceRect\s*=|setSourceRect\s*:)", code)
        if not popover or not (item or (view and rect)):
            errors.append("Launcher: activity share sheet needs an iPad popover anchor")
    else:
        errors.append("Launcher: missing activity share sheet")


def check_export(source, errors):
    source = mask(source, keep_literals=True)
    write = re.search(r"\bplist\.WriteToFile\s*\(", source)
    setup = source[:write.start()] if write else ""
    for key, ipad in (("UISupportedInterfaceOrientations", "false"),
                      ("UISupportedInterfaceOrientations~ipad", "true")):
        if not re.search(
            rf'\bEnsureLauncherOrientations\s*\([^;]*"{key}"\s*,\s*(?:ipad\s*:\s*)?{ipad}\s*\);',
            setup,
        ):
            errors.append(f"Export: {key} must be configured with ipad={ipad} before the plist is written")
    for orientation in ("Portrait", "LandscapeLeft", "LandscapeRight", "PortraitUpsideDown"):
        if f'"UIInterfaceOrientation{orientation}"' not in source:
            errors.append(f"Export: missing UIInterfaceOrientation{orientation}")

    settings = ROOT / "UnityProject/ProjectSettings/ProjectSettings.asset"
    target = re.search(r"(?m)^\s*iOSTargetOSVersionString:[ \t]*(\d+)", settings.read_text(encoding="utf-8"))
    if target and int(target.group(1)) > 13:
        errors.append("Export: the Unity deployment target excludes iOS 13")
    for target in re.finditer(r'"IPHONEOS_DEPLOYMENT_TARGET"\s*,\s*"(\d+)(?:\.\d+)*"', source):
        if int(target.group(1)) > 13:
            errors.append("Export: the Xcode deployment target excludes iOS 13")


def nonempty(value):
    return isinstance(value, str) and bool(value.strip())


def https_url(value):
    if not nonempty(value) or re.search(r"\s", value):
        return False
    try:
        parsed = urlsplit(value)
        return parsed.scheme == "https" and bool(parsed.hostname) and parsed.username is None
    except ValueError:
        return False


def stats_api_url(value):
    if value == "":
        return True
    if not https_url(value) or re.search(r'[?#"<>\\^`{|}\x00-\x1f\x7f]|%(?![0-9a-fA-F]{2})', value):
        return False
    parsed = urlsplit(value)
    if not re.fullmatch(r"(?:\[[^\[\]]+\]|[^:\[\]]+)(?::[0-9]+)?", parsed.netloc):
        return False
    try:
        port = parsed.port
    except ValueError:
        return False
    return port is None or port > 0


def check_catalog(catalog, errors):
    if (not isinstance(catalog, dict) or type(catalog.get("schemaVersion")) is not int
            or catalog["schemaVersion"] != 1 or not isinstance(catalog.get("mods"), list)):
        errors.append("Catalog: expected schemaVersion 1 and a mods array")
        return

    if "statsApiUrl" in catalog and not stats_api_url(catalog["statsApiUrl"]):
        errors.append("Catalog: statsApiUrl must be empty or an HTTPS base URL without credentials, query, or fragment")

    ids = set()
    filenames = set()
    for index, entry in enumerate(catalog["mods"]):
        label = f"Catalog: mods[{index}]"
        if not isinstance(entry, dict):
            errors.append(f"{label} must be an object")
            continue
        for field in ("name", "author", "summary", "description"):
            if not nonempty(entry.get(field)):
                errors.append(f"{label}.{field} must be a nonempty string")
        for field in ("version", "downloadNotice", "testGuide", "assemblyName", "githubRepo"):
            if field in entry and not isinstance(entry[field], str):
                errors.append(f"{label}.{field} must be a string")
        for field in ("steamWorkshopId", "nexusModId"):
            if field in entry:
                value = entry[field]
                if not isinstance(value, str) or (value and not re.fullmatch(r"[0-9]+", value)):
                    errors.append(f"{label}.{field} must be an empty or numeric string")
        for field, seen in (("id", ids), ("filename", filenames)):
            value = entry.get(field)
            if nonempty(value):
                key = value.casefold()
                if key in seen:
                    errors.append(f"{label}.{field} duplicates {value!r}")
                seen.add(key)
        status = entry.get("status")
        if status not in ("verified", "testing"):
            errors.append(f"{label}.status must be verified or testing")
        for field in WORKSHOP_COUNT_FIELDS:
            value = entry.get(field)
            if field in entry and (type(value) is not int or not 0 <= value <= 2**63 - 1):
                errors.append(f"{label}.{field} must be a nonnegative 64-bit signed integer")
        urls = entry.get("downloadUrls")
        for field, pattern, requirement in (
            ("id", r"[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}", "be a valid mod ID of up to 64 characters"),
            ("filename", r"[A-Za-z0-9_][A-Za-z0-9_.-]{0,119}\.[zZ][iI][pP]", "be a simple .zip basename"),
            ("minPortRev", r"[0-9]+\.[0-9]+", "have two numeric revision components"),
        ):
            if field == "filename" and field not in entry and not (isinstance(urls, list) and urls):
                continue
            value = entry.get(field)
            if not isinstance(value, str) or not re.fullmatch(pattern, value):
                errors.append(f"{label}.{field} must {requirement}")
        for field in ("downloadUrls", "previewUrls"):
            if field in entry and (
                not isinstance(entry[field], list) or not all(https_url(url) for url in entry[field])
            ):
                errors.append(f"{label}.{field} must be an array of HTTPS URLs")
        for field in ("previewUrl", "sourceUrl", "steamWorkshopUrl", "downloadPageUrl"):
            if field in entry and not https_url(entry[field]):
                errors.append(f"{label}.{field} must be an HTTPS URL")
        if "downloadMode" in entry and entry["downloadMode"] not in ("direct", "webpage"):
            errors.append(f"{label}.downloadMode must be direct or webpage")
        if "sha256" in entry:
            sha256 = entry["sha256"]
            if not isinstance(sha256, str) or not re.fullmatch(r"[a-fA-F0-9]{64}", sha256):
                errors.append(f"{label}.sha256 must have 64 hex digits")
        for field in ("conflicts", "aliases"):
            if field in entry:
                items = entry[field]
                if not isinstance(items, list) or not all(isinstance(item, str) for item in items):
                    errors.append(f"{label}.{field} must be an array of strings")


def main():
    errors = []
    try:
        index = Path(__file__).with_name("workshop-index.json")
        check_catalog(json.loads(index.read_text(encoding="utf-8")), errors)
        check_launcher((EDITOR / "PSLauncher.mm.txt").read_text(encoding="utf-8"), errors)
        check_export((EDITOR / "PortIosExport.cs").read_text(encoding="utf-8"), errors)
    except (OSError, ValueError) as exc:
        errors.append(str(exc))
    for error in errors:
        print(error)
    if not errors:
        print("Workshop catalog and launcher static checks passed.")
    return bool(errors)


if __name__ == "__main__":
    raise SystemExit(main())
