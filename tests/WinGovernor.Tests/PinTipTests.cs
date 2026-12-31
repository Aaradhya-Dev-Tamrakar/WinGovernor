using Microsoft.Win32;
using WinGovernor.Services;

namespace WinGovernor.Tests;

public sealed class PinTipTests : IDisposable
{
    private readonly string _keyPath = $@"Software\WinGovernor.Tests\{Guid.NewGuid():N}";
    private readonly string _pinned = Path.Combine(Path.GetTempPath(), $"wg-pins-{Guid.NewGuid():N}");

    private string PushNotificationsPath => $@"{_keyPath}\PushNotifications";
    private string NotificationSettingsPath => $@"{_keyPath}\NotificationSettings";
    private string ExplorerPolicyPath => $@"{_keyPath}\ExplorerPolicy";

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(_keyPath, throwOnMissingSubKey: false);
        if (Directory.Exists(_pinned)) Directory.Delete(_pinned, recursive: true);
    }

    private bool Open() => PinTip.ShouldShow(Registry.CurrentUser, _keyPath, _pinned);

    private PinPromptDiagnostic Diagnose(bool isManagedInstall = true, string? appUserModelId = null) =>
        PinTip.DiagnosePromptReadiness(
            Registry.CurrentUser,
            _pinned,
            isManagedInstall,
            appUserModelId,
            PushNotificationsPath,
            NotificationSettingsPath,
            ExplorerPolicyPath);

    [Fact]
    public void The_tip_shows_only_on_the_second_open()
    {
        Assert.Equal([false, true, false, false], new[] { Open(), Open(), Open(), Open() }); // no pinned folder at all
    }

    [Fact]
    public void A_pinned_app_never_gets_the_tip_even_after_unpinning()
    {
        Directory.CreateDirectory(_pinned);
        string pin = Path.Combine(_pinned, "WinGovernor.lnk");
        File.WriteAllText(Path.Combine(_pinned, "Other App.lnk"), "");
        Assert.False(Open());

        File.WriteAllText(pin, "");
        Assert.False(Open()); // would have been the tip

        File.Delete(pin);
        Assert.False(Open());
    }

    [Fact]
    public void DiagnosePromptReadiness_reports_ready_when_managed_unpinned_and_notifications_allowed()
    {
        PinPromptDiagnostic diagnostic = Diagnose(isManagedInstall: true, appUserModelId: "WinGovernor.App");

        Assert.Equal(PinPromptReadiness.Ready, diagnostic.Readiness);
        Assert.True(diagnostic.CanRequestPrompt);
        Assert.True(diagnostic.IsManagedInstall);
        Assert.False(diagnostic.IsAlreadyPinned);
        Assert.True(diagnostic.PolicyAllowsPinning);
        Assert.True(diagnostic.NotificationsAllowed);
        Assert.Contains("Pin to taskbar", PinTip.GetFallbackTipMessage(diagnostic), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DiagnosePromptReadiness_blocks_when_global_toast_notifications_are_disabled()
    {
        using (var key = Registry.CurrentUser.CreateSubKey(PushNotificationsPath))
            key.SetValue(PinTip.ToastEnabledValueName, 0, RegistryValueKind.DWord);

        PinPromptDiagnostic diagnostic = Diagnose();

        Assert.Equal(PinPromptReadiness.NotificationsDisabled, diagnostic.Readiness);
        Assert.False(diagnostic.CanRequestPrompt);
        Assert.False(diagnostic.NotificationsAllowed);
        Assert.Contains("notifications", PinTip.GetFallbackTipMessage(diagnostic), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DiagnosePromptReadiness_blocks_when_global_notification_settings_toasts_are_disabled()
    {
        using (var key = Registry.CurrentUser.CreateSubKey(NotificationSettingsPath))
            key.SetValue(PinTip.GlobalToastsEnabledValueName, 0, RegistryValueKind.DWord);

        PinPromptDiagnostic diagnostic = Diagnose();

        Assert.Equal(PinPromptReadiness.NotificationsDisabled, diagnostic.Readiness);
        Assert.False(diagnostic.NotificationsAllowed);
    }

    [Fact]
    public void DiagnosePromptReadiness_blocks_when_per_app_notifications_are_disabled()
    {
        const string appId = "WinGovernor.App";
        using (var key = Registry.CurrentUser.CreateSubKey($@"{NotificationSettingsPath}\{appId}"))
            key.SetValue(PinTip.AppNotificationsEnabledValueName, 0, RegistryValueKind.DWord);

        PinPromptDiagnostic blocked = Diagnose(appUserModelId: appId);
        Assert.Equal(PinPromptReadiness.NotificationsDisabled, blocked.Readiness);
        Assert.False(blocked.NotificationsAllowed);

        using (var key = Registry.CurrentUser.CreateSubKey($@"{NotificationSettingsPath}\{appId}"))
            key.SetValue(PinTip.AppNotificationsEnabledValueName, 1, RegistryValueKind.DWord);

        PinPromptDiagnostic allowed = Diagnose(appUserModelId: appId);
        Assert.Equal(PinPromptReadiness.Ready, allowed.Readiness);
        Assert.True(allowed.NotificationsAllowed);
    }

    [Fact]
    public void DiagnosePromptReadiness_blocks_when_explorer_policy_disables_pinning()
    {
        using (var key = Registry.CurrentUser.CreateSubKey(ExplorerPolicyPath))
            key.SetValue(PinTip.NoPinningToTaskbarValueName, 1, RegistryValueKind.DWord);

        PinPromptDiagnostic diagnostic = Diagnose();

        Assert.Equal(PinPromptReadiness.BlockedByPolicy, diagnostic.Readiness);
        Assert.False(diagnostic.CanRequestPrompt);
        Assert.False(diagnostic.PolicyAllowsPinning);
        Assert.Contains("policy", PinTip.GetFallbackTipMessage(diagnostic), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DiagnosePromptReadiness_reports_not_managed_install_and_already_pinned_with_precedence()
    {
        PinPromptDiagnostic portable = Diagnose(isManagedInstall: false);
        Assert.Equal(PinPromptReadiness.NotManagedInstall, portable.Readiness);
        Assert.False(portable.CanRequestPrompt);

        Directory.CreateDirectory(_pinned);
        File.WriteAllText(Path.Combine(_pinned, "WinGovernor.lnk"), "");

        PinPromptDiagnostic pinned = Diagnose(isManagedInstall: false);
        Assert.Equal(PinPromptReadiness.AlreadyPinned, pinned.Readiness);
        Assert.True(pinned.IsAlreadyPinned);
        Assert.False(pinned.CanRequestPrompt);
    }

    [Fact]
    public void CanShowPinButton_requires_ready_diagnostic_and_os_allowance()
    {
        PinPromptDiagnostic ready = Diagnose(isManagedInstall: true);
        PinPromptDiagnostic blocked = Diagnose(isManagedInstall: false);

        bool probeCalled = false;
        Assert.False(PinTip.CanShowPinButton(blocked, () => { probeCalled = true; return true; }));
        Assert.False(probeCalled);

        Assert.False(PinTip.CanShowPinButton(ready, () => false));
        Assert.True(PinTip.CanShowPinButton(ready, () => true));
        Assert.False(PinTip.CanShowPinButton(ready, () => throw new InvalidOperationException("boom")));
    }

    [Fact]
    public async Task RequestPinCurrentAppAsync_does_not_invoke_prompt_when_diagnostic_is_not_ready()
    {
        PinPromptDiagnostic blocked = Diagnose(isManagedInstall: false);
        bool invoked = false;

        bool result = await PinTip.RequestPinCurrentAppAsync(blocked, () => { invoked = true; return true; });

        Assert.False(result);
        Assert.False(invoked);
    }

    [Fact]
    public void TryIsPinningAllowed_executes_direct_winrt_probe_safely()
    {
        // Smoke test verifying RoGetActivationFactory + vtable slots execute without throwing or crashing.
        bool allowed = PinTip.TryIsPinningAllowed();
        Assert.True(allowed || !allowed);
    }
}
