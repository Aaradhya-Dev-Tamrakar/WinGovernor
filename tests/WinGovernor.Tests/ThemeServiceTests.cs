using System.Windows;
using System.Windows.Media;
using WinGovernor.Services;

namespace WinGovernor.Tests;

[Collection("WPF")]
public sealed class ThemeServiceTests
{
    private static readonly (AppTheme Theme, AppPalette Palette, string Label)[] AllPalettes =
    [
        (AppTheme.Dark, AppPalette.Clay, "Clay Dark"),
        (AppTheme.Light, AppPalette.Clay, "Clay Light"),
        (AppTheme.Dark, AppPalette.Blue, "Blue Dark"),
        (AppTheme.Light, AppPalette.Blue, "Blue Light"),
    ];

    [Fact]
    public void All_four_palettes_define_identical_brush_keys()
    {
        var baseline = ThemeService.GetPaletteColors(AppTheme.Dark, AppPalette.Clay).Keys
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToArray();

        foreach (var (theme, palette, label) in AllPalettes)
        {
            var keys = ThemeService.GetPaletteColors(theme, palette).Keys
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToArray();
            Assert.True(
                baseline.SequenceEqual(keys, StringComparer.Ordinal),
                $"Key mismatch in {label} palette.");
        }
    }

    [Fact]
    public void All_four_palettes_meet_wcag_aa_contrast_ratios()
    {
        string[] texts =
        [
            "TextPrimary", "TextSecondary", "TextMuted", "AccentPrimary", "AccentCyan",
            "AccentGreen", "AccentRed", "AccentOrange", "AccentYellow"
        ];
        string[] grounds = ["BgDark", "BgCard", "BgSidebar", "BgCardSubtle", "BgCardHover"];
        (string Fg, string Bg)[] badges =
        [
            ("AccentPrimary", "BadgeBgPrimary"),
            ("AccentGreen", "BadgeBgSuccess"),
            ("AccentRed", "BadgeBgDanger"),
            ("AccentOrange", "BadgeBgWarning"),
        ];
        string[] fills = ["AccentFill", "AccentFillHover", "DangerFill"];

        var failures = new List<string>();
        foreach (var (theme, palette, label) in AllPalettes)
        {
            var colors = ThemeService.GetPaletteColors(theme, palette);

            foreach (string fg in texts)
            {
                foreach (string bg in grounds)
                {
                    double r = ContrastRatio(colors[fg], colors[bg]);
                    if (r < 4.5)
                        failures.Add($"{label}: {fg} ({colors[fg]}) on {bg} ({colors[bg]}) = {r:F2}");
                }
            }

            foreach (var (fg, bg) in badges)
            {
                double r = ContrastRatio(colors[fg], colors[bg]);
                if (r < 4.5)
                    failures.Add($"{label}: {fg} ({colors[fg]}) on {bg} ({colors[bg]}) = {r:F2}");
            }

            if (palette == AppPalette.Blue)
            {
                double infoBadge = ContrastRatio(colors["AccentIndigo"], colors["BadgeBgInfo"]);
                if (infoBadge < 4.5)
                    failures.Add($"{label}: AccentIndigo ({colors["AccentIndigo"]}) on BadgeBgInfo ({colors["BadgeBgInfo"]}) = {infoBadge:F2}");
            }

            double hungBadge = ContrastRatio(colors["BgDark"], colors["AccentRed"]);
            if (hungBadge < 4.5)
                failures.Add($"{label}: BgDark on AccentRed = {hungBadge:F2}");

            foreach (string fill in fills)
            {
                double r = ContrastRatio("#FFFFFF", colors[fill]);
                if (r < 4.5)
                    failures.Add($"{label}: white on {fill} ({colors[fill]}) = {r:F2}");
            }
        }

        Assert.True(failures.Count == 0, "WCAG AA contrast failures:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void Blue_palette_keeps_AccentIndigo_distinct_from_AccentPrimary()
    {
        foreach (AppTheme theme in new[] { AppTheme.Dark, AppTheme.Light })
        {
            var colors = ThemeService.GetPaletteColors(theme, AppPalette.Blue);
            Assert.NotEqual(colors["AccentPrimary"], colors["AccentIndigo"], StringComparer.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Applying_Blue_palette_recolors_application_resources_and_preserves_palette_on_toggle()
    {
        AppTheme origTheme = ThemeService.Current;
        AppPalette origPalette = ThemeService.CurrentPalette;
        AppPalette origSavedPalette = AppPreferences.Palette;

        try
        {
            WpfTestHost.Run(() =>
            {
                var paletteEvents = new List<AppPalette>();
                void OnPalette(AppPalette p) => paletteEvents.Add(p);
                ThemeService.PaletteChanged += OnPalette;
                try
                {
                    ThemeService.Apply(AppTheme.Dark, AppPalette.Clay, persist: false);
                    ThemeService.SetPalette(AppPalette.Blue, persist: false);

                    Assert.Equal(AppPalette.Blue, ThemeService.CurrentPalette);
                    Assert.Equal(AppTheme.Dark, ThemeService.Current);
                    Assert.Contains(AppPalette.Blue, paletteEvents);

                    var bgDark = Assert.IsType<SolidColorBrush>(Application.Current.Resources["BgDark"]);
                    Assert.Equal((Color)ColorConverter.ConvertFromString("#1F2023"), bgDark.Color);

                    ThemeService.Apply(AppTheme.Light, persist: false);
                    Assert.Equal(AppPalette.Blue, ThemeService.CurrentPalette);
                    var lightBg = Assert.IsType<SolidColorBrush>(Application.Current.Resources["BgDark"]);
                    Assert.Equal((Color)ColorConverter.ConvertFromString("#F3F5F9"), lightBg.Color);
                }
                finally
                {
                    ThemeService.PaletteChanged -= OnPalette;
                }
            });
        }
        finally
        {
            WpfTestHost.Run(() => ThemeService.Apply(origTheme, origPalette, persist: false));
            AppPreferences.Palette = origSavedPalette;
        }
    }

    private static double RelativeLuminance(string hex)
    {
        double Channel(int offset)
        {
            double c = Convert.ToInt32(hex.Substring(offset, 2), 16) / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(1) + 0.7152 * Channel(3) + 0.0722 * Channel(5);
    }

    private static double ContrastRatio(string hexA, string hexB)
    {
        double lumA = RelativeLuminance(hexA);
        double lumB = RelativeLuminance(hexB);
        double hi = Math.Max(lumA, lumB);
        double lo = Math.Min(lumA, lumB);
        return (hi + 0.05) / (lo + 0.05);
    }
}
