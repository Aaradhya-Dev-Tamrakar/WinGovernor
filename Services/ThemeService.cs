using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace WinGovernor.Services
{
    public enum AppTheme
    {
        Dark,
        Light
    }

    public enum AppPalette
    {
        Clay,
        Blue
    }

    /// <summary>
    /// Runtime Light/Dark theme engine with selectable color palettes (Clay default, Blue optional).
    /// Recolors the shared brushes declared in App.xaml in place, so every StaticResource/DynamicResource
    /// consumer updates without reloading views.
    /// </summary>
    public static class ThemeService
    {
        private const string RegistryPath = @"Software\WinGovernor";
        private const string RegistryValue = "Theme";

        public static AppTheme Current { get; private set; } = AppTheme.Dark;
        public static AppPalette CurrentPalette { get; private set; } = AppPalette.Clay;
        public static event Action<AppTheme>? ThemeChanged;
        public static event Action<AppPalette>? PaletteChanged;

        private static readonly Dictionary<string, string> Dark = new()
        {
            ["BgDark"] = "#262624",
            ["BgSidebar"] = "#1F1E1D",
            ["BgCard"] = "#30302E",
            ["BgCardHover"] = "#393937",
            ["BgCardSubtle"] = "#2A2A28",
            ["BgSurface"] = "#393937",
            ["BgCardActive"] = "#3A2E29",
            ["BorderSubtle"] = "#34342F",
            ["BorderCard"] = "#3E3E38",
            ["BorderCardHover"] = "#4F4E47",
            ["BorderCardActive"] = "#65635A",
            ["AccentPrimary"] = "#E58F70",
            ["AccentPrimaryHover"] = "#EDA88E",
            ["AccentPrimaryDark"] = "#D97757",
            ["AccentFill"] = "#B5532F",
            ["AccentFillHover"] = "#9E4627",
            ["DangerFill"] = "#A8261E",
            ["AccentCyan"] = "#E58F70",
            ["AccentBlue"] = "#9DB4D1",
            ["AccentIndigo"] = "#8FA8C8",
            ["AccentPurple"] = "#8FA8C8",
            ["AccentGreen"] = "#6FBF7F",
            ["AccentYellow"] = "#E5BD5A",
            ["AccentOrange"] = "#EBA55C",
            ["AccentRed"] = "#F08A7D",
            ["BadgeBgPrimary"] = "#3A2B25",
            ["BadgeBorderPrimary"] = "#5C3F33",
            ["BadgeBgSuccess"] = "#26332A",
            ["BadgeBorderSuccess"] = "#3B5442",
            ["BadgeBgWarning"] = "#3A3222",
            ["BadgeBorderWarning"] = "#5E4F2E",
            ["BadgeBgDanger"] = "#3C2624",
            ["BadgeBorderDanger"] = "#62382F",
            ["BadgeBgInfo"] = "#2C3138",
            ["BadgeBorderInfo"] = "#434C58",
            ["BadgeBgDefault"] = "#30302E",
            ["BadgeBorderDefault"] = "#3E3E38",
            ["TextPrimary"] = "#FAF9F5",
            ["TextSecondary"] = "#C2C0B6",
            ["TextMuted"] = "#AAA8A0",
            ["TextDisabled"] = "#6E6C66",
            ["DangerHoverBg"] = "#4A2A26",
            ["ScrollThumb"] = "#4F4E47",
            ["ScrollThumbHover"] = "#65635A"
        };

        private static readonly Dictionary<string, string> Light = new()
        {
            ["BgDark"] = "#FAF9F5",
            ["BgSidebar"] = "#F0EEE6",
            ["BgCard"] = "#FFFFFF",
            ["BgCardHover"] = "#F5F3EC",
            ["BgCardSubtle"] = "#F7F6F1",
            ["BgSurface"] = "#FFFFFF",
            ["BgCardActive"] = "#F7E9E2",
            ["BorderSubtle"] = "#EEECE3",
            ["BorderCard"] = "#E8E6DC",
            ["BorderCardHover"] = "#D6D3C6",
            ["BorderCardActive"] = "#B8B4A6",
            ["AccentPrimary"] = "#9E4A2A",
            ["AccentPrimaryHover"] = "#924326",
            ["AccentPrimaryDark"] = "#7A381F",
            ["AccentFill"] = "#B5532F",
            ["AccentFillHover"] = "#9E4627",
            ["DangerFill"] = "#A8261E",
            ["AccentCyan"] = "#9E4A2A",
            ["AccentBlue"] = "#3A5A85",
            ["AccentIndigo"] = "#7F93B3",
            ["AccentPurple"] = "#7F93B3",
            ["AccentGreen"] = "#2F6B35",
            ["AccentYellow"] = "#7D5A0E",
            ["AccentOrange"] = "#8F4A12",
            ["AccentRed"] = "#A8261E",
            ["BadgeBgPrimary"] = "#F7E6DE",
            ["BadgeBorderPrimary"] = "#EBC3B1",
            ["BadgeBgSuccess"] = "#E4EFE2",
            ["BadgeBorderSuccess"] = "#B9D4B5",
            ["BadgeBgWarning"] = "#F6EDD8",
            ["BadgeBorderWarning"] = "#E3CE9C",
            ["BadgeBgDanger"] = "#F7E1DE",
            ["BadgeBorderDanger"] = "#E8B4AC",
            ["BadgeBgInfo"] = "#E6EBF1",
            ["BadgeBorderInfo"] = "#C3CEDD",
            ["BadgeBgDefault"] = "#F0EEE6",
            ["BadgeBorderDefault"] = "#E8E6DC",
            ["TextPrimary"] = "#141413",
            ["TextSecondary"] = "#3D3D3A",
            ["TextMuted"] = "#64635E",
            ["TextDisabled"] = "#9C9A92",
            ["DangerHoverBg"] = "#F1D0CA",
            ["ScrollThumb"] = "#D6D3C6",
            ["ScrollThumbHover"] = "#B8B4A6"
        };

        private static readonly Dictionary<string, string> BlueDark = new()
        {
            ["BgDark"] = "#1F2023",
            ["BgSidebar"] = "#1A1B1E",
            ["BgCard"] = "#2A2B2F",
            ["BgCardHover"] = "#323338",
            ["BgCardSubtle"] = "#242529",
            ["BgSurface"] = "#323338",
            ["BgCardActive"] = "#1F3044",
            ["BorderSubtle"] = "#2E3035",
            ["BorderCard"] = "#3A3C41",
            ["BorderCardHover"] = "#4B4E56",
            ["BorderCardActive"] = "#60646E",
            ["AccentPrimary"] = "#8CC8FF",
            ["AccentPrimaryHover"] = "#A8D6FF",
            ["AccentPrimaryDark"] = "#6BB6FF",
            ["AccentFill"] = "#0067C0",
            ["AccentFillHover"] = "#005AA8",
            ["DangerFill"] = "#B3261A",
            ["AccentCyan"] = "#8CC8FF",
            ["AccentBlue"] = "#8CC8FF",
            ["AccentIndigo"] = "#C8BCF5",
            ["AccentPurple"] = "#C8BCF5",
            ["AccentGreen"] = "#6CCB5F",
            ["AccentYellow"] = "#F5D547",
            ["AccentOrange"] = "#F5B35A",
            ["AccentRed"] = "#FF99A4",
            ["BadgeBgPrimary"] = "#1B3450",
            ["BadgeBorderPrimary"] = "#2B4F78",
            ["BadgeBgSuccess"] = "#20351F",
            ["BadgeBorderSuccess"] = "#325731",
            ["BadgeBgWarning"] = "#3A3317",
            ["BadgeBorderWarning"] = "#5C5124",
            ["BadgeBgDanger"] = "#442A2D",
            ["BadgeBorderDanger"] = "#6A3D42",
            ["BadgeBgInfo"] = "#322E45",
            ["BadgeBorderInfo"] = "#4D466A",
            ["BadgeBgDefault"] = "#2A2B2F",
            ["BadgeBorderDefault"] = "#3A3C41",
            ["TextPrimary"] = "#F3F4F6",
            ["TextSecondary"] = "#C8CACF",
            ["TextMuted"] = "#A0A3AA",
            ["TextDisabled"] = "#6B6E76",
            ["DangerHoverBg"] = "#543236",
            ["ScrollThumb"] = "#4B4E56",
            ["ScrollThumbHover"] = "#60646E"
        };

        private static readonly Dictionary<string, string> BlueLight = new()
        {
            ["BgDark"] = "#F3F5F9",
            ["BgSidebar"] = "#EBEEF4",
            ["BgCard"] = "#FFFFFF",
            ["BgCardHover"] = "#F6F8FB",
            ["BgCardSubtle"] = "#F8FAFC",
            ["BgSurface"] = "#FFFFFF",
            ["BgCardActive"] = "#E5F0FC",
            ["BorderSubtle"] = "#E6EAF0",
            ["BorderCard"] = "#DDE1E8",
            ["BorderCardHover"] = "#C5CCD6",
            ["BorderCardActive"] = "#A5AFBD",
            ["AccentPrimary"] = "#005FB8",
            ["AccentPrimaryHover"] = "#0052A3",
            ["AccentPrimaryDark"] = "#00468C",
            ["AccentFill"] = "#0067C0",
            ["AccentFillHover"] = "#005AA8",
            ["DangerFill"] = "#B3261A",
            ["AccentCyan"] = "#005FB8",
            ["AccentBlue"] = "#005FB8",
            ["AccentIndigo"] = "#5B4B9A",
            ["AccentPurple"] = "#5B4B9A",
            ["AccentGreen"] = "#0F6B0F",
            ["AccentYellow"] = "#855000",
            ["AccentOrange"] = "#8F4A00",
            ["AccentRed"] = "#B3261A",
            ["BadgeBgPrimary"] = "#DCEAFB",
            ["BadgeBorderPrimary"] = "#B3D2F5",
            ["BadgeBgSuccess"] = "#DFF6DD",
            ["BadgeBorderSuccess"] = "#B1E0AD",
            ["BadgeBgWarning"] = "#FFF4CE",
            ["BadgeBorderWarning"] = "#E6D08A",
            ["BadgeBgDanger"] = "#FDE7E9",
            ["BadgeBorderDanger"] = "#F0B9BF",
            ["BadgeBgInfo"] = "#ECE8F8",
            ["BadgeBorderInfo"] = "#CFC6EC",
            ["BadgeBgDefault"] = "#EBEEF4",
            ["BadgeBorderDefault"] = "#DDE1E8",
            ["TextPrimary"] = "#1B1B1B",
            ["TextSecondary"] = "#45484E",
            ["TextMuted"] = "#5F636B",
            ["TextDisabled"] = "#8E939E",
            ["DangerHoverBg"] = "#F8D0D5",
            ["ScrollThumb"] = "#C5CCD6",
            ["ScrollThumbHover"] = "#A5AFBD"
        };

        /// <summary>Applies the saved theme and palette, or follows the Windows app theme with Clay on first run.</summary>
        public static void Initialize()
        {
            AppTheme theme = LoadSaved() ?? DetectSystemTheme();
            AppPalette palette = AppPreferences.Palette;
            Apply(theme, palette, persist: false);
        }

        public static void Toggle() => Apply(Current == AppTheme.Dark ? AppTheme.Light : AppTheme.Dark, CurrentPalette, persist: true);

        public static void SetPalette(AppPalette palette, bool persist = true) => Apply(Current, palette, persist);

        public static void Apply(AppTheme theme, bool persist) => Apply(theme, CurrentPalette, persist);

        public static void Apply(AppTheme theme, AppPalette palette, bool persist)
        {
            var app = Application.Current;
            if (app == null) return;

            IReadOnlyDictionary<string, string> colors = GetPaletteColors(theme, palette);
            foreach (var kv in colors)
            {
                var color = (Color)ColorConverter.ConvertFromString(kv.Value);
                var brush = new SolidColorBrush(color);
                brush.Freeze();
                app.Resources[kv.Key] = brush;
            }

            bool paletteChanged = CurrentPalette != palette;
            Current = theme;
            CurrentPalette = palette;
            if (persist)
            {
                Save(theme);
                AppPreferences.Palette = palette;
            }

            ThemeChanged?.Invoke(theme);
            if (paletteChanged)
                PaletteChanged?.Invoke(palette);
        }

        internal static IReadOnlyDictionary<string, string> GetPaletteColors(AppTheme theme, AppPalette palette) =>
            (palette, theme) switch
            {
                (AppPalette.Blue, AppTheme.Dark) => BlueDark,
                (AppPalette.Blue, AppTheme.Light) => BlueLight,
                (_, AppTheme.Dark) => Dark,
                _ => Light,
            };

        private static AppTheme DetectSystemTheme()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                if (key?.GetValue("AppsUseLightTheme") is int v) return v == 0 ? AppTheme.Dark : AppTheme.Light;
            }
            catch { }
            return AppTheme.Dark;
        }

        private static AppTheme? LoadSaved()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RegistryPath);
                if (key?.GetValue(RegistryValue) is string s && Enum.TryParse<AppTheme>(s, out var t)) return t;
            }
            catch { }
            return null;
        }

        private static void Save(AppTheme theme)
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(RegistryPath);
                key?.SetValue(RegistryValue, theme.ToString());
            }
            catch { }
        }
    }
}
