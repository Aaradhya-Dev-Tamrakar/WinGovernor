#!/usr/bin/env python3
"""
scripts/generate_winget_manifest.py - Deterministic winget-pkgs v1.6.0 manifest generator.

Generates multi-file Windows Package Manager manifests (<PackageId>.yaml,
<PackageId>.installer.yaml, <PackageId>.locale.en-US.yaml) for WinGovernor
from explicit release version, SHA-256 digests, and HTTPS release URLs.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import re
import sys
import xml.etree.ElementTree as ET
from dataclasses import dataclass
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent

MANIFEST_VERSION = "1.6.0"
DEFAULT_PACKAGE_ID = "AaradhyaDevTamrakar.WinGovernor"
DEFAULT_PACKAGE_NAME = "WinGovernor"
DEFAULT_LOCALE = "en-US"
DEFAULT_PUBLISHER = "Aaradhya Dev Tamrakar"
DEFAULT_PUBLISHER_URL = "https://aaradhyadt.github.io"
DEFAULT_PUBLISHER_SUPPORT_URL = "https://github.com/Aaradhya-Dev-Tamrakar/WinGovernor/issues"
DEFAULT_PRIVACY_URL = "https://github.com/Aaradhya-Dev-Tamrakar/WinGovernor/blob/main/PRIVACY.md"
DEFAULT_PACKAGE_URL = "https://aaradhyadt.github.io/WinGovernor/"
DEFAULT_LICENSE = "MIT"
DEFAULT_LICENSE_URL = "https://github.com/Aaradhya-Dev-Tamrakar/WinGovernor/blob/main/LICENSE"
DEFAULT_REPO_URL = "https://github.com/Aaradhya-Dev-Tamrakar/WinGovernor"
DEFAULT_MONIKER = "wingovernor"
DEFAULT_MIN_OS_VERSION = "10.0.14393.0"

ARP_PRODUCT_CODE = "WinGovernor"
ARP_UNINSTALL_SUBKEY = r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\WinGovernor"
SILENT_INSTALL_SWITCHES = "--install --quiet"
INTERACTIVE_INSTALL_SWITCHES = "--install"
PORTABLE_SWITCH = "--portable"
QUIET_UNINSTALL_SWITCHES = "--uninstall --quiet"
INTERACTIVE_UNINSTALL_SWITCHES = "--uninstall"

DEFAULT_SHORT_DESCRIPTION = (
    "Native Windows 10/11 system optimizer for standby-list RAM purging, "
    "EcoQoS background CPU throttling, service boost profiles, and hung-app diagnostics."
)
DEFAULT_DESCRIPTION = (
    "WinGovernor is a native C# / .NET 10 WPF system optimizer for Windows 10 (1607+) "
    "and Windows 11. It purges the NT standby memory list, throttles background CPU hogs "
    "with EcoQoS, pauses non-essential services during boost profiles with crash-safe "
    "recovery, manages reversible registry tweaks, and logs hung desktop applications."
)
DEFAULT_TAGS = (
    "memory",
    "optimizer",
    "performance",
    "process-manager",
    "ram",
    "system-utilities",
    "windows",
)

PACKAGE_ID_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9+\-_]*(?:\.[A-Za-z0-9][A-Za-z0-9+\-_]*)+$")
VERSION_RE = re.compile(r"^\d+\.\d+\.\d+(?:\.\d+)?$")
SHA256_RE = re.compile(r"^[A-Fa-f0-9]{64}$")
SYNTHETIC_TOKEN_RE = re.compile(
    r"\b(rel\d+|upg\d+|xtool\d+|dummy" + r"_sha|fake" + r"_sha|placeholder" + r"_sha)\b",
    re.IGNORECASE,
)
PERSONAL_PATH_RE = re.compile(r"(?:[A-Za-z]:\\Users\\|/Users/|/home/)", re.IGNORECASE)


@dataclass(frozen=True)
class InstallerTarget:
    architecture: str
    url: str
    sha256: str


@dataclass(frozen=True)
class ManifestSpec:
    package_id: str
    version: str
    installers: tuple[InstallerTarget, ...]
    installer_type: str = "exe"
    upgrade_behavior: str = "install"
    elevation_requirement: str = "elevatesSelf"
    minimum_os_version: str = DEFAULT_MIN_OS_VERSION
    repo_url: str = DEFAULT_REPO_URL


def read_csproj_version(csproj_path: Path) -> str:
    if not csproj_path.is_file():
        raise FileNotFoundError(f"Missing .csproj file: {csproj_path}")
    tree = ET.parse(csproj_path)
    for elem in tree.getroot().iter():
        tag = elem.tag.split("}", 1)[-1]
        if tag == "Version" and elem.text and elem.text.strip():
            return normalize_version(elem.text.strip())
    raise ValueError(f"No <Version> element found in {csproj_path}")


def normalize_package_id(package_id: str) -> str:
    cleaned = package_id.strip()
    if len(cleaned) > 128 or not PACKAGE_ID_RE.match(cleaned):
        raise ValueError(
            f"Invalid PackageIdentifier {package_id!r}: expected dot-separated publisher.package segments."
        )
    return cleaned


def normalize_version(version: str) -> str:
    cleaned = version.strip()
    if cleaned.startswith(("v", "V")):
        cleaned = cleaned[1:]
    if not VERSION_RE.match(cleaned):
        raise ValueError(
            f"Invalid PackageVersion {version!r}: expected numeric version such as '2.6.7'."
        )
    return cleaned


def normalize_sha256(raw_digest: str, label: str = "InstallerSha256") -> str:
    cleaned = raw_digest.strip()
    if not cleaned:
        raise ValueError(f"Empty {label}: a real 64-character hex SHA-256 digest is required.")
    first_token = cleaned.split()[0]
    if SYNTHETIC_TOKEN_RE.search(cleaned):
        raise ValueError(f"Synthetic SHA placeholder rejected in {label}.")
    if not SHA256_RE.match(first_token):
        raise ValueError(
            f"Invalid {label} {raw_digest!r}: expected a 64-character hexadecimal SHA-256 digest."
        )
    upper = first_token.upper()
    if upper == "0" * 64:
        raise ValueError(f"Invalid {label}: all-zero placeholder SHA-256 digest is not permitted.")
    return upper


def read_sha256_file(path: Path, label: str = "InstallerSha256") -> str:
    if not path.is_file():
        raise FileNotFoundError(f"Missing SHA-256 file for {label}: {path}")
    return normalize_sha256(path.read_text(encoding="utf-8-sig"), label=label)


def compute_binary_sha256(path: Path) -> str:
    if not path.is_file():
        raise FileNotFoundError(f"Missing installer binary: {path}")
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(65536), b""):
            digest.update(chunk)
    return normalize_sha256(digest.hexdigest(), label=path.name)


def validate_https_url(url: str, label: str = "URL") -> str:
    cleaned = url.strip()
    if not cleaned.startswith("https://"):
        raise ValueError(f"Invalid {label} {url!r}: winget manifests require an https:// URL.")
    remainder = cleaned[len("https://") :]
    if "/" not in remainder or not remainder.split("/", 1)[0] or any(ch.isspace() for ch in cleaned):
        raise ValueError(f"Invalid {label} {url!r}: expected host and path in https:// URL.")
    if SYNTHETIC_TOKEN_RE.search(cleaned) or PERSONAL_PATH_RE.search(cleaned):
        raise ValueError(f"Invalid {label} {url!r}: contains prohibited placeholder or local path.")
    return cleaned


def default_installer_url(version: str, architecture: str, repo_url: str = DEFAULT_REPO_URL) -> str:
    base = repo_url.rstrip("/")
    ver = normalize_version(version)
    if architecture == "x64":
        filename = "WinGovernor.exe"
    elif architecture == "x86":
        filename = "WinGovernor-x86.exe"
    else:
        raise ValueError(f"Unsupported architecture {architecture!r}: expected 'x64' or 'x86'.")
    return validate_https_url(f"{base}/releases/download/v{ver}/{filename}", label=f"{architecture} InstallerUrl")


def verify_repo_contract(repo_root: Path = ROOT) -> dict[str, str]:
    """Verifies that WinGovernor's C# installer/uninstaller matches the winget switch contract."""
    installer_cs = repo_root / "Services" / "Installer.cs"
    uninstaller_cs = repo_root / "Services" / "Uninstaller.cs"
    if not installer_cs.is_file() or not uninstaller_cs.is_file():
        raise FileNotFoundError(
            "Missing Services/Installer.cs or Services/Uninstaller.cs needed to verify winget switch contract."
        )

    installer_src = installer_cs.read_text(encoding="utf-8")
    uninstaller_src = uninstaller_cs.read_text(encoding="utf-8")

    required_installer_tokens = (
        'Argument = "--install"',
        'PortableArgument = "--portable"',
    )
    for token in required_installer_tokens:
        if token not in installer_src:
            raise ValueError(f"Services/Installer.cs is missing expected switch token: {token}")

    required_uninstaller_tokens = (
        'Argument = "--uninstall"',
        'QuietArgument = "--quiet"',
        ARP_UNINSTALL_SUBKEY,
        '"UninstallString"',
        '"QuietUninstallString"',
    )
    for token in required_uninstaller_tokens:
        if token not in uninstaller_src:
            raise ValueError(f"Services/Uninstaller.cs is missing expected contract token: {token}")

    return {
        "productCode": ARP_PRODUCT_CODE,
        "arpRegistryKey": rf"HKLM\{ARP_UNINSTALL_SUBKEY}",
        "silentInstallSwitches": SILENT_INSTALL_SWITCHES,
        "interactiveInstallSwitches": INTERACTIVE_INSTALL_SWITCHES,
        "portableSwitch": PORTABLE_SWITCH,
        "quietUninstallSwitches": QUIET_UNINSTALL_SWITCHES,
        "interactiveUninstallSwitches": INTERACTIVE_UNINSTALL_SWITCHES,
    }


def _yaml_scalar(value: str | int) -> str:
    if isinstance(value, int):
        return str(value)
    text = str(value)
    if (
        not text
        or text != text.strip()
        or any(ch in text for ch in ("\n", "\r", "\t"))
        or text[0] in ("-", "?", ":", "@", "`", "*", "&", "!", "|", ">", "'", '"', "%", "{", "[", "#")
        or ": " in text
        or " #" in text
    ):
        escaped = text.replace("\\", "\\\\").replace('"', '\\"')
        return f'"{escaped}"'
    return text


def _assert_clean_output(filename: str, content: str) -> None:
    if SYNTHETIC_TOKEN_RE.search(content):
        raise ValueError(f"Generated {filename} failed synthetic SHA check.")
    if PERSONAL_PATH_RE.search(content):
        raise ValueError(f"Generated {filename} contains a prohibited personal path.")


def render_version_manifest(spec: ManifestSpec) -> str:
    lines = [
        f"# yaml-language-server: $schema=https://aka.ms/winget-manifest.version.{MANIFEST_VERSION}.schema.json",
        "",
        f"PackageIdentifier: {_yaml_scalar(spec.package_id)}",
        f"PackageVersion: {_yaml_scalar(spec.version)}",
        f"DefaultLocale: {_yaml_scalar(DEFAULT_LOCALE)}",
        "ManifestType: version",
        f"ManifestVersion: {_yaml_scalar(MANIFEST_VERSION)}",
        "",
    ]
    return "\n".join(lines)


def render_installer_manifest(spec: ManifestSpec) -> str:
    if spec.installer_type not in ("exe", "portable"):
        raise ValueError(f"Unsupported installer_type {spec.installer_type!r}: expected 'exe' or 'portable'.")
    if spec.upgrade_behavior not in ("install", "uninstallPrevious"):
        raise ValueError(
            f"Unsupported upgrade_behavior {spec.upgrade_behavior!r}: expected 'install' or 'uninstallPrevious'."
        )
    if spec.elevation_requirement not in ("elevatesSelf", "elevationRequired", "elevationProhibited"):
        raise ValueError(f"Unsupported elevation_requirement {spec.elevation_requirement!r}.")
    if not spec.installers:
        raise ValueError("At least one architecture installer target is required.")

    seen_arches: set[str] = set()
    for target in spec.installers:
        if target.architecture not in ("x64", "x86"):
            raise ValueError(f"Unsupported installer architecture {target.architecture!r}.")
        if target.architecture in seen_arches:
            raise ValueError(f"Duplicate installer architecture entry: {target.architecture}.")
        seen_arches.add(target.architecture)

    lines = [
        f"# yaml-language-server: $schema=https://aka.ms/winget-manifest.installer.{MANIFEST_VERSION}.schema.json",
        "",
        f"PackageIdentifier: {_yaml_scalar(spec.package_id)}",
        f"PackageVersion: {_yaml_scalar(spec.version)}",
        f"InstallerLocale: {_yaml_scalar(DEFAULT_LOCALE)}",
        f"MinimumOSVersion: {_yaml_scalar(spec.minimum_os_version)}",
        f"InstallerType: {_yaml_scalar(spec.installer_type)}",
    ]

    if spec.installer_type == "exe":
        lines.extend(
            [
                "Scope: machine",
                "InstallModes:",
                "  - interactive",
                "  - silent",
                "  - silentWithProgress",
                "InstallerSwitches:",
                f"  Silent: {_yaml_scalar(SILENT_INSTALL_SWITCHES)}",
                f"  SilentWithProgress: {_yaml_scalar(SILENT_INSTALL_SWITCHES)}",
                f"  Interactive: {_yaml_scalar(INTERACTIVE_INSTALL_SWITCHES)}",
                f"  Upgrade: {_yaml_scalar(SILENT_INSTALL_SWITCHES)}",
                "ExpectedReturnCodes:",
                "  - InstallerReturnCode: 2",
                "    ReturnResponse: cancelledByUser",
                f"UpgradeBehavior: {_yaml_scalar(spec.upgrade_behavior)}",
                f"ElevationRequirement: {_yaml_scalar(spec.elevation_requirement)}",
                "AppsAndFeaturesEntries:",
                f"  - DisplayName: {_yaml_scalar(DEFAULT_PACKAGE_NAME)}",
                f"    Publisher: {_yaml_scalar(DEFAULT_PUBLISHER)}",
                f"    DisplayVersion: {_yaml_scalar(spec.version)}",
                f"    ProductCode: {_yaml_scalar(ARP_PRODUCT_CODE)}",
                "    InstallerType: exe",
            ]
        )
    else:
        lines.extend(
            [
                "Commands:",
                f"  - {_yaml_scalar(DEFAULT_MONIKER)}",
                "InstallerSwitches:",
                f"  Custom: {_yaml_scalar(PORTABLE_SWITCH)}",
                f"ElevationRequirement: {_yaml_scalar(spec.elevation_requirement)}",
            ]
        )

    lines.append("Installers:")
    for target in spec.installers:
        url = validate_https_url(target.url, label=f"{target.architecture} InstallerUrl")
        sha = normalize_sha256(target.sha256, label=f"{target.architecture} InstallerSha256")
        lines.extend(
            [
                f"  - Architecture: {_yaml_scalar(target.architecture)}",
                f"    InstallerUrl: {_yaml_scalar(url)}",
                f"    InstallerSha256: {_yaml_scalar(sha)}",
            ]
        )

    lines.extend(
        [
            "ManifestType: installer",
            f"ManifestVersion: {_yaml_scalar(MANIFEST_VERSION)}",
            "",
        ]
    )
    return "\n".join(lines)


def render_default_locale_manifest(spec: ManifestSpec) -> str:
    if not (3 <= len(DEFAULT_SHORT_DESCRIPTION) <= 256):
        raise ValueError("ShortDescription must be between 3 and 256 characters.")
    release_notes_url = validate_https_url(
        f"{spec.repo_url.rstrip('/')}/releases/tag/v{spec.version}",
        label="ReleaseNotesUrl",
    )
    lines = [
        f"# yaml-language-server: $schema=https://aka.ms/winget-manifest.defaultLocale.{MANIFEST_VERSION}.schema.json",
        "",
        f"PackageIdentifier: {_yaml_scalar(spec.package_id)}",
        f"PackageVersion: {_yaml_scalar(spec.version)}",
        f"PackageLocale: {_yaml_scalar(DEFAULT_LOCALE)}",
        f"Publisher: {_yaml_scalar(DEFAULT_PUBLISHER)}",
        f"PublisherUrl: {_yaml_scalar(DEFAULT_PUBLISHER_URL)}",
        f"PublisherSupportUrl: {_yaml_scalar(DEFAULT_PUBLISHER_SUPPORT_URL)}",
        f"PrivacyUrl: {_yaml_scalar(DEFAULT_PRIVACY_URL)}",
        f"Author: {_yaml_scalar(DEFAULT_PUBLISHER)}",
        f"PackageName: {_yaml_scalar(DEFAULT_PACKAGE_NAME)}",
        f"PackageUrl: {_yaml_scalar(DEFAULT_PACKAGE_URL)}",
        f"License: {_yaml_scalar(DEFAULT_LICENSE)}",
        f"LicenseUrl: {_yaml_scalar(DEFAULT_LICENSE_URL)}",
        f"ShortDescription: {_yaml_scalar(DEFAULT_SHORT_DESCRIPTION)}",
        f"Description: {_yaml_scalar(DEFAULT_DESCRIPTION)}",
        f"Moniker: {_yaml_scalar(DEFAULT_MONIKER)}",
        "Tags:",
    ]
    for tag in DEFAULT_TAGS:
        lines.append(f"  - {_yaml_scalar(tag)}")
    lines.extend(
        [
            f"ReleaseNotesUrl: {_yaml_scalar(release_notes_url)}",
            "ManifestType: defaultLocale",
            f"ManifestVersion: {_yaml_scalar(MANIFEST_VERSION)}",
            "",
        ]
    )
    return "\n".join(lines)


def build_manifests(spec: ManifestSpec) -> dict[str, str]:
    normalized_spec = ManifestSpec(
        package_id=normalize_package_id(spec.package_id),
        version=normalize_version(spec.version),
        installers=tuple(
            InstallerTarget(
                architecture=t.architecture.strip().lower(),
                url=validate_https_url(t.url, label=f"{t.architecture} InstallerUrl"),
                sha256=normalize_sha256(t.sha256, label=f"{t.architecture} InstallerSha256"),
            )
            for t in spec.installers
        ),
        installer_type=spec.installer_type,
        upgrade_behavior=spec.upgrade_behavior,
        elevation_requirement=spec.elevation_requirement,
        minimum_os_version=VERSION_RE.match(spec.minimum_os_version) and spec.minimum_os_version
        or _invalid_min_os(spec.minimum_os_version),
        repo_url=validate_https_url(spec.repo_url, label="Repository URL"),
    )

    pkg = normalized_spec.package_id
    files = {
        f"{pkg}.yaml": render_version_manifest(normalized_spec),
        f"{pkg}.installer.yaml": render_installer_manifest(normalized_spec),
        f"{pkg}.locale.{DEFAULT_LOCALE}.yaml": render_default_locale_manifest(normalized_spec),
    }
    for filename, content in files.items():
        _assert_clean_output(filename, content)
    return files


def _invalid_min_os(value: str) -> str:
    raise ValueError(f"Invalid MinimumOSVersion {value!r}: expected 4-part version like '10.0.14393.0'.")


def winget_pkgs_subdir(package_id: str, version: str) -> Path:
    pkg = normalize_package_id(package_id)
    ver = normalize_version(version)
    parts = pkg.split(".")
    partition = pkg[0].lower()
    return Path("manifests", partition, *parts, ver)


def write_manifests(
    spec: ManifestSpec,
    output_dir: Path,
    *,
    use_winget_pkgs_layout: bool = False,
) -> tuple[Path, list[Path]]:
    files = build_manifests(spec)
    target_dir = (
        output_dir / winget_pkgs_subdir(spec.package_id, spec.version)
        if use_winget_pkgs_layout
        else output_dir
    )
    target_dir.mkdir(parents=True, exist_ok=True)
    written: list[Path] = []
    for filename, content in files.items():
        dest = target_dir / filename
        dest.write_text(content, encoding="utf-8", newline="\n")
        written.append(dest)
    return target_dir, written


def _resolve_arch_sha(
    arch: str,
    sha_value: str | None,
    sha_file: Path | None,
    binary_file: Path | None,
) -> str | None:
    provided = sum(x is not None for x in (sha_value, sha_file, binary_file))
    if provided > 1:
        raise ValueError(
            f"Provide at most one of --{arch}-sha256, --{arch}-sha256-file, or --{arch}-binary."
        )
    if sha_value is not None:
        return normalize_sha256(sha_value, label=f"{arch} InstallerSha256")
    if sha_file is not None:
        return read_sha256_file(sha_file, label=f"{arch} InstallerSha256")
    if binary_file is not None:
        return compute_binary_sha256(binary_file)
    return None


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Generate winget-pkgs v1.6.0 multi-file manifests for WinGovernor."
    )
    parser.add_argument(
        "--version",
        help="Release version (e.g. 2.6.7). Defaults to <Version> in --csproj.",
    )
    parser.add_argument(
        "--csproj",
        type=Path,
        default=ROOT / "WinGovernor.csproj",
        help="Path to WinGovernor.csproj for default version lookup or --check-csproj.",
    )
    parser.add_argument(
        "--check-csproj",
        action="store_true",
        help="Fail if --version does not match <Version> in --csproj.",
    )
    parser.add_argument(
        "--package-id",
        default=DEFAULT_PACKAGE_ID,
        help=f"WinGet PackageIdentifier (default: {DEFAULT_PACKAGE_ID}).",
    )
    parser.add_argument("--x64-sha256", help="64-character hex SHA-256 of WinGovernor.exe (x64).")
    parser.add_argument(
        "--x64-sha256-file",
        type=Path,
        help="Path to WinGovernor.exe.sha256 sidecar file.",
    )
    parser.add_argument(
        "--x64-binary",
        type=Path,
        help="Path to local WinGovernor.exe to compute SHA-256 directly.",
    )
    parser.add_argument("--x64-url", help="Override HTTPS URL for x64 WinGovernor.exe.")
    parser.add_argument("--x86-sha256", help="Optional 64-character hex SHA-256 of WinGovernor-x86.exe.")
    parser.add_argument(
        "--x86-sha256-file",
        type=Path,
        help="Optional path to WinGovernor-x86.exe.sha256 sidecar file.",
    )
    parser.add_argument(
        "--x86-binary",
        type=Path,
        help="Optional path to local WinGovernor-x86.exe to compute SHA-256 directly.",
    )
    parser.add_argument("--x86-url", help="Optional override HTTPS URL for x86 WinGovernor-x86.exe.")
    parser.add_argument(
        "--installer-type",
        choices=("exe", "portable"),
        default="exe",
        help="Manifest InstallerType ('exe' self-installer in Program Files, or 'portable').",
    )
    parser.add_argument(
        "--upgrade-behavior",
        choices=("install", "uninstallPrevious"),
        default="install",
        help="UpgradeBehavior for 'exe' manifests (default: install).",
    )
    parser.add_argument(
        "--repo-url",
        default=DEFAULT_REPO_URL,
        help=f"Canonical GitHub repository URL (default: {DEFAULT_REPO_URL}).",
    )
    parser.add_argument(
        "--output-dir",
        type=Path,
        required=True,
        help="Output directory for generated YAML files.",
    )
    parser.add_argument(
        "--winget-pkgs-layout",
        action="store_true",
        help="Nest output under manifests/<letter>/<Publisher>/<Package>/<Version>/.",
    )
    parser.add_argument(
        "--skip-contract-check",
        action="store_true",
        help="Skip verifying Services/Installer.cs and Services/Uninstaller.cs switch tokens.",
    )
    parser.add_argument(
        "--json",
        action="store_true",
        help="Emit generation summary as JSON to stdout.",
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    try:
        contract = None if args.skip_contract_check else verify_repo_contract(ROOT)

        csproj_version = read_csproj_version(args.csproj) if args.csproj.is_file() else None
        if args.version:
            version = normalize_version(args.version)
            if args.check_csproj:
                if csproj_version is None:
                    raise FileNotFoundError(f"Cannot --check-csproj; file not found: {args.csproj}")
                if version != csproj_version:
                    raise ValueError(
                        f"Version {version} does not match {args.csproj.name} <Version> ({csproj_version})."
                    )
        elif csproj_version:
            version = csproj_version
        else:
            raise ValueError("Provide --version or a valid --csproj path containing <Version>.")

        x64_sha = _resolve_arch_sha("x64", args.x64_sha256, args.x64_sha256_file, args.x64_binary)
        x86_sha = _resolve_arch_sha("x86", args.x86_sha256, args.x86_sha256_file, args.x86_binary)

        if args.x64_url and x64_sha is None:
            raise ValueError("--x64-url requires --x64-sha256, --x64-sha256-file, or --x64-binary.")
        if args.x86_url and x86_sha is None:
            raise ValueError("--x86-url requires --x86-sha256, --x86-sha256-file, or --x86-binary.")
        if x64_sha is None:
            raise ValueError(
                "Missing x64 SHA-256: provide --x64-sha256, --x64-sha256-file, or --x64-binary."
            )

        installers: list[InstallerTarget] = [
            InstallerTarget(
                architecture="x64",
                url=args.x64_url or default_installer_url(version, "x64", args.repo_url),
                sha256=x64_sha,
            )
        ]
        if x86_sha is not None:
            installers.append(
                InstallerTarget(
                    architecture="x86",
                    url=args.x86_url or default_installer_url(version, "x86", args.repo_url),
                    sha256=x86_sha,
                )
            )

        spec = ManifestSpec(
            package_id=args.package_id,
            version=version,
            installers=tuple(installers),
            installer_type=args.installer_type,
            upgrade_behavior=args.upgrade_behavior,
            repo_url=args.repo_url,
        )
        manifest_dir, written = write_manifests(
            spec,
            args.output_dir,
            use_winget_pkgs_layout=args.winget_pkgs_layout,
        )

        if args.json:
            payload = {
                "packageIdentifier": spec.package_id,
                "packageVersion": spec.version,
                "manifestVersion": MANIFEST_VERSION,
                "installerType": spec.installer_type,
                "architectures": [t.architecture for t in spec.installers],
                "files": [p.name for p in written],
                "contract": contract,
            }
            print(json.dumps(payload, indent=2))
        else:
            arches = ", ".join(t.architecture for t in spec.installers)
            print(
                f"Generated {len(written)} winget v{MANIFEST_VERSION} manifests for "
                f"{spec.package_id} {spec.version} ({arches}, InstallerType={spec.installer_type}) "
                f"in {manifest_dir.name}/:"
            )
            for path in written:
                print(f"  - {path.name}")
        return 0
    except (OSError, ValueError, ET.ParseError) as exc:
        print(f"[ERROR] {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
