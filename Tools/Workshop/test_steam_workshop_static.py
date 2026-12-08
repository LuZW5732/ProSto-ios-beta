"""Check the native Workshop source and Xcode export contract."""

import re
import shutil
import subprocess
import sys
import unittest
from pathlib import Path
from urllib.parse import urlsplit


ROOT = Path(__file__).resolve().parents[2]
WORKSHOP = ROOT / "Tools" / "Workshop"
EXPORT = ROOT / "UnityProject" / "Assets" / "Editor" / "PortIosExport.cs"
LEXICAL_TOKENS = re.compile(
    r'//[^\n]*|/\*[\s\S]*?\*/|"(?:[^"\\]|\\.)*"|\'(?:[^\'\\]|\\.)*\''
)


def mask_tokens(source, *, keep_strings=False):
    """Keep source offsets and line boundaries stable while masking tokens."""
    def replace(match):
        value = match.group()
        if keep_strings and value[0] in "\"'":
            return value
        return re.sub(r"[^\n]", " ", value)

    return LEXICAL_TOKENS.sub(replace, source)


def method_selectors(source, terminator):
    for method in re.finditer(
        r"^\s*([+-])\s*\([^\n]+?\)\s*([^{};]+?)" + terminator,
        source,
        re.MULTILINE,
    ):
        kind, signature = method.groups()
        # Block parameter types can have nested parentheses and identifiers.
        # Only selector components at parentheses depth zero belong to the method.
        depth = 0
        top_level = []
        for char in signature:
            if char == "(":
                depth += 1
            elif char == ")":
                depth -= 1
            elif depth == 0:
                top_level.append(char)
        signature = "".join(top_level)
        keywords = re.findall(r"\b(\w+)\s*:", signature)
        selector = "".join(keyword + ":" for keyword in keywords)
        yield kind, selector or re.match(r"\w+", signature).group()


class SteamWorkshopStaticTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.header = mask_tokens((WORKSHOP / "PSSteamWorkshop.h").read_text(encoding="utf-8"))
        implementation = (WORKSHOP / "PSSteamWorkshop.mm").read_text(encoding="utf-8")
        cls.code = mask_tokens(implementation)
        cls.source = mask_tokens(implementation, keep_strings=True)
        cls.export = mask_tokens(EXPORT.read_text(encoding="utf-8"), keep_strings=True)

    def test_does_not_use_objective_c_exceptions(self):
        self.assertNotRegex(self.code, r"@\s*(?:try|catch|finally|throw)\b")

    def test_static_functions_are_visible_before_their_first_call(self):
        declarations = {}
        for match in re.finditer(
            r"^\s*static\s+(?:(?!\bstatic\b)[\w\s*])+?\b(\w+)\s*\(",
            self.code,
            re.MULTILINE,
        ):
            declarations.setdefault(match.group(1), match.start(1))
        self.assertTrue(declarations, "Expected native static functions")
        for name, declared_at in declarations.items():
            with self.subTest(helper=name):
                calls = re.finditer(r"\b" + re.escape(name) + r"\s*\(", self.code[:declared_at])
                for call in calls:
                    line = self.code.count("\n", 0, call.start()) + 1
                    self.fail(f"{name} is used on line {line} before its declaration")

    def test_client_implements_public_api(self):
        client = re.search(r"@implementation\s+PSSteamWorkshopClient\b([\s\S]*?)@end", self.code)
        self.assertIsNotNone(client, "Workshop client implementation is missing")
        implemented = set(method_selectors(client.group(1), r"\{"))
        declared = set(method_selectors(self.header, ";"))
        self.assertTrue(declared, "Expected public Workshop client methods")
        self.assertFalse(declared - implemented, f"Missing methods: {sorted(declared - implemented)}")

        properties = re.findall(r"@property\s*\([^)]*\)[^;]*\b(\w+)\s*;", self.header)
        self.assertTrue(properties, "Expected public Workshop client properties")
        for name in properties:
            with self.subTest(property=name):
                # A property may have an explicit getter or be synthesized.
                self.assertTrue(
                    ("-", name) in implemented
                    or re.search(r"@synthesize\s+" + re.escape(name) + r"\b", client.group(1))
                    or re.search(
                        r"@property\s*\([^)]*\)[^;]*\b" + re.escape(name) + r"\s*;",
                        self.code,
                    ),
                    f"Missing getter for {name}",
                )

    def test_export_registers_native_sources_and_dependencies(self):
        unity_target = re.search(r"\b(\w+)\s*=\s*\w+\.GetUnityFrameworkTargetGuid\s*\(", self.export)
        self.assertIsNotNone(unity_target, "UnityFramework target is missing")
        target = unity_target.group(1)
        for dependency in ("Security.framework", "CoreImage.framework"):
            with self.subTest(dependency=dependency):
                self.assertRegex(
                    self.export,
                    r'\bAddFrameworkToProject\s*\(\s*' + target + r'\s*,\s*"' + re.escape(dependency) + '"',
                )
        self.assertRegex(
            self.export,
            r'\bAddSdkLibrary\s*\(\s*\w+\s*,\s*' + target + r'\s*,\s*"libcompression\.tbd"',
        )
        variables = {}
        for name in (
            "PSSteamWorkshop.h", "PSSteamWorkshop.mm", "PSZstdDecode.h", "PSZstdDecode.c",
            "PSZstdCore.inc", "PSZstdLICENSE.txt",
        ):
            with self.subTest(source=name):
                declaration = re.search(r'\b(\w+)\s*=\s*"Classes[/\\]' + re.escape(name) + '"', self.export)
                self.assertIsNotNone(declaration, f"Export path for {name} is missing")
                variables[name] = declaration.group(1)
                self.assertRegex(
                    self.export, r"\bCopyWorkshopFile\s*\(\s*\w+\s*,\s*" + variables[name] + r"\s*\)"
                )
        copy_body = re.search(
            r"\bvoid\s+CopyWorkshopFile\s*\([^)]*\)\s*\{([\s\S]*?)^\s*\}", self.export, re.MULTILINE
        )
        self.assertIsNotNone(copy_body)
        self.assertRegex(copy_body.group(1), r"\bFile\.Copy\s*\(")

        self.assertRegex(self.export, r"\bAddFile\s*\(\s*" + variables["PSSteamWorkshop.h"] + r"\b")
        file_guid = re.search(
            r"\b(\w+)\s*=\s*\w+\.AddFile\s*\(\s*" + variables["PSSteamWorkshop.mm"] + r"\b", self.export
        )
        self.assertIsNotNone(file_guid, "Workshop source is missing from the Xcode project")
        self.assertRegex(
            self.export,
            rf'\bAddFileToBuildWithFlags\s*\(\s*{target}\s*,\s*{file_guid.group(1)}\s*,\s*"-fobjc-arc"',
        )
        decoder_guid = re.search(
            r"\b(\w+)\s*=\s*\w+\.AddFile\s*\(\s*" + variables["PSZstdDecode.c"] + r"\b", self.export
        )
        self.assertIsNotNone(decoder_guid, "Decoder source is missing from the Xcode project")
        self.assertRegex(
            self.export,
            rf"\bAddFileToBuild\s*\(\s*{target}\s*,\s*{decoder_guid.group(1)}\s*\)",
        )
        license_guid = re.search(
            r"\b(\w+)\s*=\s*\w+\.AddFile\s*\(\s*" + variables["PSZstdLICENSE.txt"] + r"\b", self.export
        )
        self.assertIsNotNone(license_guid, "Decoder license is missing from the Xcode project")
        self.assertRegex(
            self.export,
            rf"\bAddFileToBuild\s*\(\s*\w+\.GetUnityMainTargetGuid\s*\(\s*\)\s*,\s*{license_guid.group(1)}\s*\)",
        )

    def test_zstandard_dispatch_precedes_legacy_vzip_and_raw_fallback(self):
        self.assertRegex(self.source, r'#\s*(?:include|import)\s+"PSZstdDecode\.h"')
        unpack = re.search(r"static NSData \*PSUnpackChunk\([^\n]*\)\s*\{([\s\S]*?)^\}", self.code, re.MULTILINE)
        self.assertIsNotNone(unpack, "Missing chunk decompression dispatch")
        dispatch = unpack.group(1)
        zstd = re.search(
            r"if\s*\([^{}]*\b(?:0xFD2FB528[^{}]*0x615A5356|0x615A5356[^{}]*0xFD2FB528)\b[^{}]*\)\s*return\s+PSDecodeVZstd\s*\(",
            dispatch,
            re.IGNORECASE,
        )
        self.assertIsNotNone(zstd, "Expected raw Zstandard and VSZa dispatch")
        legacy = re.search(r"\bPSDecodeVZip\s*\(", dispatch)
        fallback = re.search(r"\bdata\.length\s*==\s*size\b", dispatch)
        self.assertIsNotNone(legacy)
        self.assertIsNotNone(fallback)
        self.assertLess(zstd.start(), min(legacy.start(), fallback.start()))
        helper = re.search(r"static NSData \*PSDecodeVZstd\([^\n]*\)\s*\{([\s\S]*?)^\}", self.code, re.MULTILINE)
        self.assertIsNotNone(helper, "Missing Zstandard chunk helper")
        self.assertRegex(helper.group(1), r"\bPSZstdDecode\s*\(")

    def test_depot_download_limits_concurrent_chunks_and_uses_positioned_writes(self):
        self.assertRegex(
            self.code, r"(?m)^static\s+const\s+NSInteger\s+PSMaxConcurrentChunks\s*=\s*4\s*;"
        )
        write_depot = re.search(
            r"^static BOOL PSWriteDepot\([^;{}]*\)\s*\{([\s\S]*?)^\}",
            self.code,
            re.MULTILINE,
        )
        self.assertIsNotNone(write_depot, "Missing depot writer")
        body = write_depot.group(1)
        self.assertRegex(body, r"\bdispatch_semaphore_create\s*\(\s*PSMaxConcurrentChunks\s*\)")
        self.assertRegex(body, r"\bdispatch_group_wait\s*\(\s*group\s*,\s*DISPATCH_TIME_FOREVER\s*\)")
        self.assertRegex(body, r"\bpwrite\s*\(")
        self.assertRegex(body, r"\bO_NOFOLLOW\b")

    def test_credentials_stay_device_local(self):
        self.assertIn("kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly", self.code)
        self.assertNotRegex(self.code, r"\bkSecAttrSynchronizable(?:Any)?\b")

    def test_hardcoded_http_urls_use_steam_hosts(self):
        for url in re.findall(r'(?:https?|wss?)://[^"\s]+', self.source):
            with self.subTest(url=url):
                hostname = urlsplit(url).hostname or ""
                domains = ("steampowered.com", "steamcommunity.com", "steamcontent.com", "steamserver.net", "s.team")
                self.assertTrue(
                    any(hostname == domain or hostname.endswith("." + domain) for domain in domains),
                    "Native Workshop URLs must use Steam hosts",
                )

    def test_client_dispatches_callbacks_to_main_queue(self):
        self.assertRegex(self.code, r"\bdispatch_a?sync\s*\(\s*dispatch_get_main_queue\s*\(")

    def test_blocks_qualify_client_instance_variables(self):
        client = self.code.split("@implementation PSSteamWorkshopClient", 1)[1]
        block_depth = 0
        pending_block = False
        braces = []
        ivars = {"_auth", "_download", "_accountName", "_refreshToken", "_steamID64"}
        tokens = re.finditer(r"\^(?=\s*[{(])|[{}]|\b_(?:auth|download|accountName|refreshToken|steamID64)\b", client)
        for token in tokens:
            value = token.group()
            if value == "^":
                pending_block = True
            elif value == "{":
                braces.append(pending_block)
                block_depth += pending_block
                pending_block = False
            elif value == "}":
                block_depth -= braces.pop()
            elif block_depth and value in ivars:
                self.assertTrue(client[:token.start()].rstrip().endswith("->"), f"Implicit ivar {value} in a block")

    def test_steam_protobuf_and_crypto_contract(self):
        for endpoint in (
            "BeginAuthSessionViaQR", "GetPasswordRSAPublicKey", "BeginAuthSessionViaCredentials",
            "UpdateAuthSessionWithSteamGuardCode", "PollAuthSessionStatus", "GetPublishedFileDetails",
            "GetCMListForConnect", "GetServersForSteamPipe", "ContentServerDirectory.GetManifestRequestCode#1",
        ):
            self.assertIn(endpoint, self.source)
        self.assertRegex(self.code, r"PBWriteFixed64\(request,\s*2,\s*auth\.steamID\)")
        self.assertRegex(self.code, r"PBWriteBytes\(request,\s*3,\s*PSDeviceDetails\(\)\)")
        for primitive in (
            "kSecKeyAlgorithmRSAEncryptionPKCS1", "kCCOptionECBMode", "kCCOptionPKCS7Padding",
            "0x71f617d0", "16 + MAX_WBITS", "PSLzmaDecode", "CC_SHA1",
        ):
            self.assertIn(primitive, self.code)

    @unittest.skipUnless(sys.platform == "darwin" and shutil.which("xcrun"), "requires the Xcode iOS SDK")
    def test_ios_sdk_syntax(self):
        sdk = subprocess.check_output(["xcrun", "--sdk", "iphoneos", "--show-sdk-path"], text=True).strip()
        result = subprocess.run(
            [
                "xcrun", "--sdk", "iphoneos", "clang++", "-std=c++11", "-fsyntax-only",
                "-target", "arm64-apple-ios13.0", "-isysroot", sdk, "-fobjc-arc", "-fno-objc-exceptions",
                "-Werror=implicit-retain-self", "-Werror=unguarded-availability-new",
                str(WORKSHOP / "PSSteamWorkshop.mm"),
            ],
            text=True, capture_output=True,
        )
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        result = subprocess.run(
            [
                "xcrun", "--sdk", "iphoneos", "clang", "-fsyntax-only",
                "-target", "arm64-apple-ios13.0", "-isysroot", sdk,
                str(WORKSHOP / "PSZstdDecode.c"),
            ],
            text=True, capture_output=True,
        )
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
