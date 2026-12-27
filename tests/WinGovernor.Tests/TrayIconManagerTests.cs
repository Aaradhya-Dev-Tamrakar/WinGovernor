using System.Threading.Tasks;
using System.Windows;
using WinGovernor.Native;
using WinGovernor.Services;

namespace WinGovernor.Tests;

[Collection("WPF")]
public sealed class TrayIconManagerTests
{
    [Fact]
    public void ClampBalloonText_handles_null_empty_and_non_positive_limits()
    {
        Assert.Equal(string.Empty, TrayIconManager.ClampBalloonText(null, 63));
        Assert.Equal(string.Empty, TrayIconManager.ClampBalloonText(string.Empty, 63));
        Assert.Equal(string.Empty, TrayIconManager.ClampBalloonText("hello", 0));
        Assert.Equal(string.Empty, TrayIconManager.ClampBalloonText("hello", -5));
    }

    [Fact]
    public void ClampBalloonText_clamps_title_text_and_tooltip_within_win32_limits()
    {
        string longTitle = new('T', 200);
        string clampedTitle = TrayIconManager.ClampBalloonText(longTitle, TrayIconManager.MaxInfoTitleLength);
        Assert.Equal(63, clampedTitle.Length);

        string longText = new('B', 500);
        string clampedText = TrayIconManager.ClampBalloonText(longText, TrayIconManager.MaxInfoTextLength);
        Assert.Equal(255, clampedText.Length);

        string longTip = new('P', 300);
        string clampedTip = TrayIconManager.ClampBalloonText(longTip, TrayIconManager.MaxTooltipLength);
        Assert.Equal(127, clampedTip.Length);

        string exact = new('E', 63);
        Assert.Same(exact, TrayIconManager.ClampBalloonText(exact, TrayIconManager.MaxInfoTitleLength));
    }

    [Fact]
    public void ClampBalloonText_does_not_split_surrogate_pairs()
    {
        string prefix = new('a', 62);
        string value = prefix + "\U0001F600" + "tail";

        string clamped = TrayIconManager.ClampBalloonText(value, 63);
        Assert.Equal(62, clamped.Length);
        Assert.Equal(prefix, clamped);
    }

    [Fact]
    public void OnThemeChanged_from_background_thread_marshals_safely_to_dispatcher()
    {
        WpfTestHost.RunAsync(async () =>
        {
            var window = new Window();
            using var tray = new TrayIconManager(window);

            await Task.Run(() => tray.OnThemeChanged(AppTheme.Dark));
            await Task.Yield();

            // Calling again after Dispose must be a safe no-op even off-thread.
            tray.Dispose();
            await Task.Run(() => tray.OnThemeChanged(AppTheme.Light));

            window.Close();
        });
    }
}
