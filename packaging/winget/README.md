# WinGet Manifest Generation & Submission (`winget-pkgs`)

WinGovernor ships a deterministic generator ([`scripts/generate_winget_manifest.py`](../../scripts/generate_winget_manifest.py)) that produces schema-valid [`microsoft/winget-pkgs`](https://github.com/microsoft/winget-pkgs) **v1.6.0** multi-file manifests (`AaradhyaDevTamrakar.WinGovernor`) for published Stable releases.

## Why `InstallerType: exe` is the default

WinGovernor (`v2.6.5+`) is a self-installing single-file executable rather than a bare portable binary:

- **Silent managed install (`--install --quiet`):** Copies the binary into the administrator-protected `%ProgramFiles%\WinGovernor\WinGovernor.exe` directory (`Services/ManagedInstall.cs`), verifies ACL ownership (`Administrators` / `SYSTEM` / `TrustedInstaller` write-only), repairs Start Menu shortcuts, and preserves any existing `WinGovernor_Autostart` scheduled-task preference without opening a GUI window.
- **Unattended uninstall (`--uninstall --quiet`):** `Services/Uninstaller.cs` registers `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\WinGovernor` (`ProductCode: WinGovernor` in `AppsAndFeaturesEntries`) with:
  - `UninstallString`: `"<ProgramFiles>\WinGovernor\WinGovernor.exe" --uninstall`
  - `QuietUninstallString`: `"<ProgramFiles>\WinGovernor\WinGovernor.exe" --uninstall --quiet`
- **No Authenticode blocker:** `winget-pkgs` validates every installer against the manifest's `InstallerSha256` digest and verifies unattended install/uninstall in an automated sandbox (`exit 0` with zero modal dialogs). Using `InstallerType: exe` keeps Program Files ACL protection, Task Scheduler autostart, and SHA-256 verified in-app updates working identically to `install.ps1`.

> `--installer-type portable` is also supported by the generator (`Commands: [wingovernor]`, `Custom: --portable`) for testing portable layouts, but submissions to `microsoft/winget-pkgs` must use the default `exe` mode.

---

## 1. Generate manifests from a published GitHub Release

Never hardcode or invent SHA-256 digests. Download the `.sha256` sidecar assets emitted by [`.github/workflows/release.yml`](../../.github/workflows/release.yml) for the target Stable tag (`vX.Y.Z`) and pass them directly to the generator.

### Dual-architecture release (`x64` + `x86`)

```powershell
$ver = "2.6.7"
$base = "https://github.com/Aaradhya-Dev-Tamrakar/WinGovernor/releases/download/v$ver"
$stage = Join-Path $env:TEMP "wingovernor-winget-$ver"
New-Item -ItemType Directory -Force -Path $stage | Out-Null

Invoke-WebRequest "$base/WinGovernor.exe.sha256" -OutFile "$stage\WinGovernor.exe.sha256"
Invoke-WebRequest "$base/WinGovernor-x86.exe.sha256" -OutFile "$stage\WinGovernor-x86.exe.sha256"

python scripts/generate_winget_manifest.py `
  --version $ver `
  --check-csproj `
  --x64-sha256-file "$stage\WinGovernor.exe.sha256" `
  --x86-sha256-file "$stage\WinGovernor-x86.exe.sha256" `
  --winget-pkgs-layout `
  --output-dir $stage
```

### 64-bit-only release (`x64`)

Omit `--x86-sha256-file` if an older tag only published `WinGovernor.exe`:

```powershell
python scripts/generate_winget_manifest.py `
  --version $ver `
  --x64-sha256-file "$stage\WinGovernor.exe.sha256" `
  --winget-pkgs-layout `
  --output-dir $stage
```

This writes three UTF-8 LF manifest files under `manifests/a/AaradhyaDevTamrakar/WinGovernor/<version>/`:

1. `AaradhyaDevTamrakar.WinGovernor.yaml` (`ManifestType: version`)
2. `AaradhyaDevTamrakar.WinGovernor.installer.yaml` (`ManifestType: installer`)
3. `AaradhyaDevTamrakar.WinGovernor.locale.en-US.yaml` (`ManifestType: defaultLocale`)

---

## 2. Validate and smoke-test locally

Run the official Windows Package Manager schema and guideline validator against the generated version folder:

```powershell
$manifestDir = Join-Path $stage "manifests\a\AaradhyaDevTamrakar\WinGovernor\$ver"
winget validate --manifest $manifestDir
```

To test silent install and silent uninstall locally (recommended inside a disposable Windows 10/11 VM from an elevated PowerShell prompt):

```powershell
winget settings --enable LocalManifestFiles
winget install --manifest $manifestDir --silent
winget list --id AaradhyaDevTamrakar.WinGovernor
winget uninstall --id AaradhyaDevTamrakar.WinGovernor --silent
```

Confirm after `winget uninstall --silent` that:

- `%ProgramFiles%\WinGovernor\WinGovernor.exe` and `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\WinGovernor` are removed.
- `WinGovernor_Autostart` is unregistered from Task Scheduler.
- Existing user preferences (`HKCU\Software\WinGovernor`) and saved tweak originals (`HKLM\SOFTWARE\WinGovernor\Originals`) remain untouched by quiet uninstall.

---

## 3. Submit to `microsoft/winget-pkgs`

1. Fork and clone [`microsoft/winget-pkgs`](https://github.com/microsoft/winget-pkgs), then sync `master` from upstream.
2. Create a release branch named `wingovernor-<version>` (for example, `wingovernor-2.6.7`).
3. Copy `manifests/a/AaradhyaDevTamrakar/WinGovernor/<version>/` into the `winget-pkgs` clone at the identical relative path.
4. Run `winget validate --manifest .\manifests\a\AaradhyaDevTamrakar\WinGovernor\<version>` inside the clone.
5. Commit with `New version: AaradhyaDevTamrakar.WinGovernor version <version>` (or `New package: AaradhyaDevTamrakar.WinGovernor version <version>` on the initial submission) and open a pull request against `microsoft/winget-pkgs`.
