using System.Diagnostics;
using System.Runtime.InteropServices;
using WinGovernor.Services;

namespace WinGovernor.Tests;

public sealed class ArchitectureSupportTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "WinGovernor.csproj")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    [Theory]
    [InlineData(Architecture.X64, "WinGovernor.exe", "WinGovernor.exe.sha256")]
    [InlineData(Architecture.X86, "WinGovernor-x86.exe", "WinGovernor-x86.exe.sha256")]
    public void UpdateService_selects_expected_assets_for_supported_architectures(
        Architecture architecture, string expectedExe, string expectedSha)
    {
        var assets = UpdateService.AssetsFor(architecture);
        Assert.NotNull(assets);
        Assert.Equal(expectedExe, assets.Value.ExeAsset);
        Assert.Equal(expectedSha, assets.Value.ShaAsset);
    }

    [Theory]
    [InlineData(Architecture.Arm64)]
    [InlineData(Architecture.Arm)]
    public void UpdateService_returns_null_for_unsupported_architectures(Architecture architecture) =>
        Assert.Null(UpdateService.AssetsFor(architecture));

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", true)]
    [InlineData("0123456789abcdef", false)]
    [InlineData("", false)]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz", false)]
    [InlineData("0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF", false)]
    public void UpdateService_validates_sha256_hex_format(string candidate, bool expected) =>
        Assert.Equal(expected, UpdateService.IsValidSha256Hex(candidate));

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    public void Installer_rejects_32bit_install_on_64bit_windows(bool is64BitOs, bool is64BitProcess, bool expected) =>
        Assert.Equal(expected, Installer.IsSupportedInstallArchitecture(is64BitOs, is64BitProcess));

    [Fact]
    public void PropVariant_layout_matches_native_abi_on_x86_and_x64()
    {
        int expectedSize = IntPtr.Size == 8 ? 24 : 16;
        Assert.Equal(expectedSize, Marshal.SizeOf<ShellShortcuts.PropVariant>());
        Assert.Equal((IntPtr)8, Marshal.OffsetOf<ShellShortcuts.PropVariant>(nameof(ShellShortcuts.PropVariant.ptr)));
    }

    [Theory]
    [InlineData(true, "WinGovernor.exe", "WinGovernor.exe.sha256")]
    [InlineData(false, "WinGovernor-x86.exe", "WinGovernor-x86.exe.sha256")]
    public void InstallScript_routes_x64_and_x86_assets_by_os_architecture(
        bool is64BitOs, string expectedExe, string expectedSha)
    {
        string installScript = Path.Combine(FindRepoRoot(), "install.ps1");
        Assert.True(File.Exists(installScript));

        string flag = is64BitOs ? "$true" : "$false";
        string command =
            $"$errors = $null; " +
            $"$ast = [System.Management.Automation.Language.Parser]::ParseFile('{installScript.Replace("'", "''")}', [ref]$null, [ref]$errors); " +
            $"if ($errors.Count -gt 0) {{ throw ('Parse errors: ' + ($errors -join '; ')) }}; " +
            $"$fn = $ast.Find({{ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Get-ReleaseAssets' }}, $true); " +
            $"if ($null -eq $fn) {{ throw 'Get-ReleaseAssets not found' }}; " +
            $". ([scriptblock]::Create($fn.Extent.Text)); " +
            $"$res = Get-ReleaseAssets {flag}; " +
            $"Write-Output ($res.Exe + '|' + $res.Sha)";

        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{command.Replace("\"", "\\\"")}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        Assert.NotNull(proc);
        string stdout = proc!.StandardOutput.ReadToEnd().Trim();
        string stderr = proc.StandardError.ReadToEnd().Trim();
        Assert.True(proc.WaitForExit(15_000), "PowerShell timed out while testing install.ps1 routing.");
        Assert.True(proc.ExitCode == 0, $"PowerShell exited with {proc.ExitCode}: {stderr}");
        Assert.Equal($"{expectedExe}|{expectedSha}", stdout);
    }

    [Fact]
    public void InstallScript_preserves_acl_checks_and_sha256_failsafe_before_replacing_exe()
    {
        string script = File.ReadAllText(Path.Combine(FindRepoRoot(), "install.ps1"));

        Assert.Contains("Assert-ProtectedPath $programFiles", script);
        Assert.Contains("Assert-ProtectedPath $dir", script);
        Assert.Contains("if (Test-Path -LiteralPath $exe) { Assert-ProtectedPath $exe }", script);
        Assert.Contains("Assert-ProtectedPath $tmp", script);
        Assert.Contains("if ($expected -notmatch '^[0-9a-f]{64}$')", script);
        Assert.Contains("if ($actual -ne $expected)", script);

        int shaCheckIndex = script.IndexOf("if ($actual -ne $expected)", StringComparison.Ordinal);
        int replaceMoveIndex = script.IndexOf("Move-Item -LiteralPath $tmp -Destination $exe", StringComparison.Ordinal);
        int setupStartIndex = script.IndexOf("Start-Process -FilePath $setup", StringComparison.Ordinal);
        Assert.True(shaCheckIndex > 0 && replaceMoveIndex > shaCheckIndex && setupStartIndex > shaCheckIndex);
    }

    [Fact]
    public void ReleaseWorkflow_publishes_and_verifies_both_x64_and_x86_assets()
    {
        string workflow = File.ReadAllText(Path.Combine(FindRepoRoot(), ".github", "workflows", "release.yml"));

        Assert.Contains("bin/Publish/win-x64/WinGovernor.exe", workflow);
        Assert.Contains("bin/Publish/win-x64/WinGovernor.exe.sha256", workflow);
        Assert.Contains("bin/Publish/win-x86/WinGovernor-x86.exe", workflow);
        Assert.Contains("bin/Publish/win-x86/WinGovernor-x86.exe.sha256", workflow);
        Assert.Contains("sha256sum --check", workflow);
        Assert.Contains("win-x64/WinGovernor.exe win-x64/WinGovernor.exe.sha256", workflow);
        Assert.Contains("win-x86/WinGovernor-x86.exe win-x86/WinGovernor-x86.exe.sha256", workflow);
    }
}
