using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WinGovernor.Models;
using WinGovernor.Services;
using WinGovernor.Views;

namespace WinGovernor.Tests;

[Collection("WPF")]
public sealed class SettingsViewTests
{
    [Fact]
    public void Constructing_SettingsView_does_not_overwrite_persisted_slider_values()
    {
        int origWorkers = AppPreferences.StorageMaxWorkers;
        int origWorkerTimeout = AppPreferences.StorageWorkerTimeoutSeconds;

        using var ram = new RamOptimizerService();
        using var cpu = new CpuOptimizerService();
        using var hung = new HungProcessWatchdogService();
        var startup = new StartupManagerService();
        int origHungTimeout = hung.AutoKillTimeoutSeconds;

        try
        {
            AppPreferences.StorageMaxWorkers = 4;
            AppPreferences.StorageWorkerTimeoutSeconds = 180;
            hung.AutoKillTimeoutSeconds = 45;

            WpfTestHost.Run(() =>
            {
                var view = new SettingsView(ram, cpu, hung, startup);
                Assert.NotNull(view);
                Assert.Equal(4, AppPreferences.StorageMaxWorkers);
                Assert.Equal(180, AppPreferences.StorageWorkerTimeoutSeconds);
                Assert.Equal(45, hung.AutoKillTimeoutSeconds);

                var slider = Assert.IsType<Slider>(view.FindName("SliderMaxWorkers"));
                Assert.Equal(StorageScanOptions.MinWorkers, slider.Minimum);
                Assert.Equal(StorageScanOptions.MaxSupportedWorkers, slider.Maximum);
            });
        }
        finally
        {
            AppPreferences.StorageMaxWorkers = origWorkers;
            AppPreferences.StorageWorkerTimeoutSeconds = origWorkerTimeout;
            hung.AutoKillTimeoutSeconds = origHungTimeout;
        }
    }

    [Fact]
    public void SettingsView_switches_color_palette_and_persists_selection()
    {
        AppTheme origTheme = ThemeService.Current;
        AppPalette origPalette = ThemeService.CurrentPalette;
        AppPalette origSavedPalette = AppPreferences.Palette;

        using var ram = new RamOptimizerService();
        using var cpu = new CpuOptimizerService();
        using var hung = new HungProcessWatchdogService();
        var startup = new StartupManagerService();

        try
        {
            WpfTestHost.Run(() =>
            {
                ThemeService.Apply(AppTheme.Dark, AppPalette.Clay, persist: true);
                var view = new SettingsView(ram, cpu, hung, startup);

                var clayRadio = Assert.IsType<RadioButton>(view.FindName("RadPaletteClay"));
                var blueRadio = Assert.IsType<RadioButton>(view.FindName("RadPaletteBlue"));
                Assert.True(clayRadio.IsChecked);
                Assert.False(blueRadio.IsChecked);

                blueRadio.IsChecked = true;
                Assert.Equal(AppPalette.Blue, ThemeService.CurrentPalette);
                Assert.Equal(AppPalette.Blue, AppPreferences.Palette);

                clayRadio.IsChecked = true;
                Assert.Equal(AppPalette.Clay, ThemeService.CurrentPalette);
                Assert.Equal(AppPalette.Clay, AppPreferences.Palette);
            });
        }
        finally
        {
            WpfTestHost.Run(() => ThemeService.Apply(origTheme, origPalette, persist: false));
            AppPreferences.Palette = origSavedPalette;
        }
    }
}
