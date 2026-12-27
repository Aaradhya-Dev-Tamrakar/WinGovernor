import hashlib
import importlib.util
import json
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "scripts"))

import generate_winget_manifest as gwm

SCRIPT_PATH = ROOT / "scripts" / "generate_winget_manifest.py"
HAS_PYYAML = importlib.util.find_spec("yaml") is not None
if HAS_PYYAML:
    import yaml  # type: ignore[import-untyped]


def sample_sha256(seed: bytes) -> str:
    return hashlib.sha256(seed).hexdigest()


def _unquote_yaml_scalar(raw: str) -> str | int:
    text = raw.strip()
    if len(text) >= 2 and text[0] == '"' and text[-1] == '"':
        inner = text[1:-1]
        return inner.replace('\\"', '"').replace("\\\\", "\\")
    if text.isdigit():
        return int(text)
    return text


def parse_manifest_yaml(content: str) -> tuple[str | None, dict]:
    """
    Deterministic stdlib parser for winget multi-file YAML manifests.
    Cross-checked against PyYAML safe_load when PyYAML is installed.
    """
    schema_line: str | None = None
    root: dict[str, object] = {}
    lines = content.splitlines()
    idx = 0

    while idx < len(lines):
        raw_line = lines[idx]
        stripped = raw_line.strip()
        if not stripped:
            idx += 1
            continue
        if stripped.startswith("#"):
            if stripped.startswith("# yaml-language-server: $schema=") and schema_line is None:
                schema_line = stripped.split("$schema=", 1)[1].strip()
            idx += 1
            continue

        if raw_line.startswith(" "):
            raise AssertionError(f"Unexpected top-level indentation at line {idx + 1}: {raw_line!r}")
        key, sep, rest = raw_line.partition(":")
        if not sep:
            raise AssertionError(f"Malformed YAML key at line {idx + 1}: {raw_line!r}")
        key = key.strip()
        rest_stripped = rest.strip()
        if rest_stripped:
            root[key] = _unquote_yaml_scalar(rest_stripped)
            idx += 1
            continue

        # Block collection under top-level key (either dict, list of scalars, or list of dicts)
        idx += 1
        block_lines: list[str] = []
        while idx < len(lines):
            candidate = lines[idx]
            if not candidate.strip() or candidate.lstrip().startswith("#"):
                idx += 1
                continue
            if not candidate.startswith("  "):
                break
            block_lines.append(candidate)
            idx += 1

        if not block_lines:
            root[key] = None
            continue

        if block_lines[0].startswith("  - "):
            first_item = block_lines[0][4:].strip()
            if ":" in first_item:
                items: list[dict[str, object]] = []
                current: dict[str, object] | None = None
                for bline in block_lines:
                    if bline.startswith("  - "):
                        if current is not None:
                            items.append(current)
                        current = {}
                        k, _, v = bline[4:].partition(":")
                        current[k.strip()] = _unquote_yaml_scalar(v)
                    elif bline.startswith("    "):
                        if current is None:
                            raise AssertionError(f"Orphan nested mapping line: {bline!r}")
                        k, _, v = bline[4:].partition(":")
                        current[k.strip()] = _unquote_yaml_scalar(v)
                    else:
                        raise AssertionError(f"Unexpected list-item indentation: {bline!r}")
                if current is not None:
                    items.append(current)
                root[key] = items
            else:
                scalars: list[object] = []
                for bline in block_lines:
                    if not bline.startswith("  - "):
                        raise AssertionError(f"Expected scalar list item, got: {bline!r}")
                    scalars.append(_unquote_yaml_scalar(bline[4:]))
                root[key] = scalars
        else:
            submap: dict[str, object] = {}
            for bline in block_lines:
                k, sep2, v = bline[2:].partition(":")
                if not sep2:
                    raise AssertionError(f"Expected nested key-value, got: {bline!r}")
                submap[k.strip()] = _unquote_yaml_scalar(v)
            root[key] = submap

    if HAS_PYYAML:
        pyyaml_parsed = yaml.safe_load(content)
        if pyyaml_parsed != root:
            raise AssertionError(f"Stdlib YAML parse mismatch with PyYAML:\n{root}\n!=\n{pyyaml_parsed}")

    return schema_line, root


def run_cli(*args: str) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        [sys.executable, str(SCRIPT_PATH), *args],
        capture_output=True,
        text=True,
        timeout=20,
        check=False,
    )


class WingetManifestTests(unittest.TestCase):
    def test_single_arch_x64_exe_manifests_have_all_required_v1_6_fields(self):
        x64_sha = sample_sha256(b"wingovernor-2.6.7-win-x64")
        spec = gwm.ManifestSpec(
            package_id="AaradhyaDevTamrakar.WinGovernor",
            version="2.6.7",
            installers=(
                gwm.InstallerTarget(
                    architecture="x64",
                    url=gwm.default_installer_url("2.6.7", "x64"),
                    sha256=x64_sha,
                ),
            ),
        )
        files = gwm.build_manifests(spec)
        self.assertEqual(
            set(files.keys()),
            {
                "AaradhyaDevTamrakar.WinGovernor.yaml",
                "AaradhyaDevTamrakar.WinGovernor.installer.yaml",
                "AaradhyaDevTamrakar.WinGovernor.locale.en-US.yaml",
            },
        )

        # 1. Version manifest
        v_schema, v_doc = parse_manifest_yaml(files["AaradhyaDevTamrakar.WinGovernor.yaml"])
        self.assertEqual(v_schema, "https://aka.ms/winget-manifest.version.1.6.0.schema.json")
        self.assertEqual(
            v_doc,
            {
                "PackageIdentifier": "AaradhyaDevTamrakar.WinGovernor",
                "PackageVersion": "2.6.7",
                "DefaultLocale": "en-US",
                "ManifestType": "version",
                "ManifestVersion": "1.6.0",
            },
        )

        # 2. Installer manifest
        i_schema, i_doc = parse_manifest_yaml(files["AaradhyaDevTamrakar.WinGovernor.installer.yaml"])
        self.assertEqual(i_schema, "https://aka.ms/winget-manifest.installer.1.6.0.schema.json")
        self.assertEqual(i_doc["PackageIdentifier"], "AaradhyaDevTamrakar.WinGovernor")
        self.assertEqual(i_doc["PackageVersion"], "2.6.7")
        self.assertEqual(i_doc["InstallerLocale"], "en-US")
        self.assertEqual(i_doc["MinimumOSVersion"], "10.0.14393.0")
        self.assertEqual(i_doc["InstallerType"], "exe")
        self.assertEqual(i_doc["Scope"], "machine")
        self.assertEqual(i_doc["ElevationRequirement"], "elevatesSelf")
        self.assertEqual(i_doc["UpgradeBehavior"], "install")
        self.assertEqual(i_doc["InstallModes"], ["interactive", "silent", "silentWithProgress"])
        self.assertEqual(
            i_doc["InstallerSwitches"],
            {
                "Silent": "--install --quiet",
                "SilentWithProgress": "--install --quiet",
                "Interactive": "--install",
                "Upgrade": "--install --quiet",
            },
        )
        self.assertEqual(
            i_doc["ExpectedReturnCodes"],
            [{"InstallerReturnCode": 2, "ReturnResponse": "cancelledByUser"}],
        )
        self.assertEqual(
            i_doc["AppsAndFeaturesEntries"],
            [
                {
                    "DisplayName": "WinGovernor",
                    "Publisher": "Aaradhya Dev Tamrakar",
                    "DisplayVersion": "2.6.7",
                    "ProductCode": "WinGovernor",
                    "InstallerType": "exe",
                }
            ],
        )
        self.assertEqual(
            i_doc["Installers"],
            [
                {
                    "Architecture": "x64",
                    "InstallerUrl": "https://github.com/Aaradhya-Dev-Tamrakar/WinGovernor/releases/download/v2.6.7/WinGovernor.exe",
                    "InstallerSha256": x64_sha.upper(),
                }
            ],
        )
        self.assertEqual(i_doc["ManifestType"], "installer")
        self.assertEqual(i_doc["ManifestVersion"], "1.6.0")

        # 3. DefaultLocale manifest
        l_schema, l_doc = parse_manifest_yaml(files["AaradhyaDevTamrakar.WinGovernor.locale.en-US.yaml"])
        self.assertEqual(l_schema, "https://aka.ms/winget-manifest.defaultLocale.1.6.0.schema.json")
        for required_key in (
            "PackageIdentifier",
            "PackageVersion",
            "PackageLocale",
            "Publisher",
            "PublisherUrl",
            "PublisherSupportUrl",
            "PrivacyUrl",
            "Author",
            "PackageName",
            "PackageUrl",
            "License",
            "LicenseUrl",
            "ShortDescription",
            "Description",
            "Moniker",
            "Tags",
            "ReleaseNotesUrl",
            "ManifestType",
            "ManifestVersion",
        ):
            self.assertIn(required_key, l_doc)
        self.assertEqual(l_doc["PackageLocale"], "en-US")
        self.assertEqual(l_doc["Publisher"], "Aaradhya Dev Tamrakar")
        self.assertEqual(l_doc["PackageName"], "WinGovernor")
        self.assertEqual(l_doc["License"], "MIT")
        self.assertLessEqual(len(str(l_doc["ShortDescription"])), 256)
        self.assertEqual(
            l_doc["ReleaseNotesUrl"],
            "https://github.com/Aaradhya-Dev-Tamrakar/WinGovernor/releases/tag/v2.6.7",
        )
        self.assertEqual(l_doc["ManifestType"], "defaultLocale")
        self.assertEqual(l_doc["ManifestVersion"], "1.6.0")

    def test_cli_multi_arch_sha256_sidecar_files_and_winget_pkgs_layout(self):
        x64_sha = sample_sha256(b"x64-release-exe")
        x86_sha = sample_sha256(b"x86-release-exe")
        expected_ver = gwm.read_csproj_version(ROOT / "WinGovernor.csproj")

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            x64_sidecar = root / "WinGovernor.exe.sha256"
            x86_sidecar = root / "WinGovernor-x86.exe.sha256"
            # Test both raw digest format and sha256sum "<digest>  <filename>" format.
            x64_sidecar.write_text(f"{x64_sha}\n", encoding="utf-8")
            x86_sidecar.write_text(f"{x86_sha}  WinGovernor-x86.exe\n", encoding="utf-8")

            out_dir = root / "out"
            res = run_cli(
                "--check-csproj",
                "--x64-sha256-file",
                str(x64_sidecar),
                "--x86-sha256-file",
                str(x86_sidecar),
                "--winget-pkgs-layout",
                "--output-dir",
                str(out_dir),
                "--json",
            )
            self.assertEqual(res.returncode, 0, res.stdout + res.stderr)
            summary = json.loads(res.stdout)
            self.assertEqual(summary["packageVersion"], expected_ver)
            self.assertEqual(summary["architectures"], ["x64", "x86"])
            self.assertEqual(summary["contract"]["quietUninstallSwitches"], "--uninstall --quiet")

            nested = out_dir / "manifests" / "a" / "AaradhyaDevTamrakar" / "WinGovernor" / expected_ver
            self.assertTrue(nested.is_dir())
            installer_file = nested / "AaradhyaDevTamrakar.WinGovernor.installer.yaml"
            self.assertTrue(installer_file.is_file())

            # Ensure LF line endings and multi-arch entries.
            raw_bytes = installer_file.read_bytes()
            self.assertNotIn(b"\r\n", raw_bytes)
            _, i_doc = parse_manifest_yaml(raw_bytes.decode("utf-8"))
            self.assertEqual(
                i_doc["Installers"],
                [
                    {
                        "Architecture": "x64",
                        "InstallerUrl": f"https://github.com/Aaradhya-Dev-Tamrakar/WinGovernor/releases/download/v{expected_ver}/WinGovernor.exe",
                        "InstallerSha256": x64_sha.upper(),
                    },
                    {
                        "Architecture": "x86",
                        "InstallerUrl": f"https://github.com/Aaradhya-Dev-Tamrakar/WinGovernor/releases/download/v{expected_ver}/WinGovernor-x86.exe",
                        "InstallerSha256": x86_sha.upper(),
                    },
                ],
            )

    def test_portable_installer_mode_uses_portable_switch_and_command_alias(self):
        x64_sha = sample_sha256(b"portable-x64")
        spec = gwm.ManifestSpec(
            package_id="AaradhyaDevTamrakar.WinGovernor",
            version="2.6.7",
            installers=(
                gwm.InstallerTarget(
                    architecture="x64",
                    url=gwm.default_installer_url("2.6.7", "x64"),
                    sha256=x64_sha,
                ),
            ),
            installer_type="portable",
        )
        files = gwm.build_manifests(spec)
        _, i_doc = parse_manifest_yaml(files["AaradhyaDevTamrakar.WinGovernor.installer.yaml"])
        self.assertEqual(i_doc["InstallerType"], "portable")
        self.assertEqual(i_doc["Commands"], ["wingovernor"])
        self.assertEqual(i_doc["InstallerSwitches"], {"Custom": "--portable"})
        self.assertNotIn("AppsAndFeaturesEntries", i_doc)
        self.assertNotIn("Scope", i_doc)

    def test_sha256_url_version_and_csproj_validation_rejects_bad_inputs(self):
        valid_sha = sample_sha256(b"valid-binary")

        # Invalid SHA-256 formats and placeholders
        for bad_sha in (
            "",
            "abc123",
            "g" * 64,
            "0" * 64,
            "a" * 63,
            "a" * 65,
            "dummy_" + "sha",
            "fake_" + "sha",
        ):
            with self.assertRaises(ValueError, msg=f"Expected rejection for {bad_sha!r}"):
                gwm.normalize_sha256(bad_sha)

        # Invalid URLs
        for bad_url in (
            "http://example.com/WinGovernor.exe",
            "file:///C:/WinGovernor.exe",
            "https://",
            "https://example.com/C:\\Users\\alice\\WinGovernor.exe",
            "https://example.com/" + "placeholder_" + "sha/WinGovernor.exe",
        ):
            with self.assertRaises(ValueError, msg=f"Expected rejection for {bad_url!r}"):
                gwm.validate_https_url(bad_url)

        # Invalid versions and package identifiers
        for bad_ver in ("", "latest", "2.6", "2.6.7-beta1", "1.2.3.4.5"):
            with self.assertRaises(ValueError):
                gwm.normalize_version(bad_ver)

        for bad_pkg in ("WinGovernor", ".LeadingDot.App", "TrailingDot.", "Space In.Name"):
            with self.assertRaises(ValueError):
                gwm.normalize_package_id(bad_pkg)

        # CLI rejects missing SHA-256, x86 URL without x86 SHA-256, and csproj version mismatch
        with tempfile.TemporaryDirectory() as tmp:
            out_dir = Path(tmp) / "out"
            res_no_sha = run_cli("--version", "2.6.7", "--output-dir", str(out_dir))
            self.assertNotEqual(res_no_sha.returncode, 0)

            res_orphan_x86 = run_cli(
                "--version",
                "2.6.7",
                "--x64-sha256",
                valid_sha,
                "--x86-url",
                "https://github.com/Aaradhya-Dev-Tamrakar/WinGovernor/releases/download/v2.6.7/WinGovernor-x86.exe",
                "--output-dir",
                str(out_dir),
            )
            self.assertNotEqual(res_orphan_x86.returncode, 0)

            fake_csproj = Path(tmp) / "WinGovernor.csproj"
            fake_csproj.write_text(
                "<Project><PropertyGroup><Version>2.6.0</Version></PropertyGroup></Project>\n",
                encoding="utf-8",
            )
            res_mismatch = run_cli(
                "--version",
                "2.6.7",
                "--csproj",
                str(fake_csproj),
                "--check-csproj",
                "--x64-sha256",
                valid_sha,
                "--output-dir",
                str(out_dir),
            )
            self.assertNotEqual(res_mismatch.returncode, 0)
            self.assertIn("does not match", res_mismatch.stderr)

    def test_repo_switch_contract_verifies_live_csharp_and_fails_closed_on_drift(self):
        contract = gwm.verify_repo_contract(ROOT)
        self.assertEqual(contract["silentInstallSwitches"], "--install --quiet")
        self.assertEqual(contract["quietUninstallSwitches"], "--uninstall --quiet")
        self.assertEqual(contract["productCode"], "WinGovernor")

        with tempfile.TemporaryDirectory() as tmp:
            fake_root = Path(tmp)
            services = fake_root / "Services"
            services.mkdir()
            (services / "Installer.cs").write_text(
                (ROOT / "Services" / "Installer.cs").read_text(encoding="utf-8"),
                encoding="utf-8",
            )
            broken_uninstaller = (
                (ROOT / "Services" / "Uninstaller.cs")
                .read_text(encoding="utf-8")
                .replace('QuietArgument = "--quiet"', 'QuietArgument = "--silent-legacy"')
            )
            (services / "Uninstaller.cs").write_text(broken_uninstaller, encoding="utf-8")
            with self.assertRaises(ValueError):
                gwm.verify_repo_contract(fake_root)

    @unittest.skipUnless(
        sys.platform == "win32" and shutil.which("winget") is not None,
        "Official winget validate integration check runs on Windows with winget installed",
    )
    def test_winget_cli_validates_generated_multi_arch_and_portable_manifests(self):
        x64_sha = sample_sha256(b"winget-validate-x64")
        x86_sha = sample_sha256(b"winget-validate-x86")

        for installer_type in ("exe", "portable"):
            with self.subTest(installer_type=installer_type), tempfile.TemporaryDirectory() as tmp:
                out_dir = Path(tmp) / "manifest"
                res_gen = run_cli(
                    "--version",
                    "2.6.7",
                    "--installer-type",
                    installer_type,
                    "--x64-sha256",
                    x64_sha,
                    "--x86-sha256",
                    x86_sha,
                    "--output-dir",
                    str(out_dir),
                )
                self.assertEqual(res_gen.returncode, 0, res_gen.stdout + res_gen.stderr)

                res_val = subprocess.run(
                    ["winget", "validate", "--manifest", str(out_dir), "--disable-interactivity"],
                    capture_output=True,
                    text=True,
                    timeout=30,
                    check=False,
                )
                self.assertEqual(
                    res_val.returncode,
                    0,
                    f"winget validate failed for {installer_type}:\n{res_val.stdout}\n{res_val.stderr}",
                )


if __name__ == "__main__":
    unittest.main()
