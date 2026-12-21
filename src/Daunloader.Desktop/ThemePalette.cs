// Maps each color theme to the brushes used by windows and controls.
using Avalonia.Media;
using Daunloader.Core;

namespace Daunloader.Desktop;

internal sealed record ThemePalette(string Surface, string Side, string Input, string Hover, string Track,
    string Text, string Muted, string Line, string Accent, bool Dark = false)
{
    private static readonly Dictionary<BaseTheme, ThemePalette> Palettes = new()
    {
        [BaseTheme.PastelPink] = new("#FFF0F5", "#FAD6E5", "#FFF8FB", "#FADCE8", "#F2C2D6",
            "#502339", "#80445F", "#DBA7BF", "#9E3062"),
        [BaseTheme.PowderBlue] = new("#EBF5FF", "#CFE6FC", "#F7FBFF", "#D6EBFF", "#B9D7F6",
            "#153757", "#3C5978", "#9EBFDE", "#165A9D"),
        [BaseTheme.Lavender] = new("#F4EFFF", "#E5D9FC", "#FCF9FF", "#E8DDFE", "#D5C5F5",
            "#392651", "#625080", "#BEAADF", "#6E3CA8"),
        [BaseTheme.MintGreen] = new("#EAF9F1", "#CCEDDF", "#F6FFFA", "#D2F1E3", "#B2E1CD",
            "#183F35", "#3B6358", "#98C9B6", "#106754"),
        [BaseTheme.DeepBlue] = new("#12294A", "#0B1E3A", "#19355D", "#21446E", "#30517A",
            "#ECF5FF", "#B6D0F2", "#416793", "#8BC9FF", Dark: true)
    };

    public static ThemePalette? For(BaseTheme theme) => Palettes.GetValueOrDefault(theme);

    // Window-local overrides include Fluent control resources so popups and inputs follow the palette.
    public Dictionary<string, IBrush> Brushes(IBrush accent, IBrush selection)
    {
        var values = new Dictionary<string, IBrush>();
        void Set(IBrush brush, params string[] keys)
        {
            foreach (var key in keys)
            {
                values[key] = brush;
            }
        }

        Set(Brush.Parse(Surface), "SurfaceBrush", "ComboBoxDropDownBackground", "MenuFlyoutPresenterBackground",
            "FlyoutPresenterBackground", "ToolTipBackground");
        Set(Brush.Parse(Side), "SideBrush", "ButtonBackground", "ButtonBackgroundDisabled");
        Set(Brush.Parse(Input), "InputBrush", "TextControlBackground", "TextControlBackgroundFocused",
            "ComboBoxBackground", "ComboBoxBackgroundFocused", "NumericUpDownBackground");
        Set(Brush.Parse(Hover), "HoverBrush", "ButtonBackgroundPointerOver", "ComboBoxBackgroundPointerOver",
            "TextControlBackgroundPointerOver", "ComboBoxItemBackgroundPointerOver", "MenuFlyoutItemBackgroundPointerOver");
        Set(Brush.Parse(Track), "TrackBrush", "ButtonBackgroundPressed", "ComboBoxBackgroundPressed");
        Set(Brush.Parse(Text), "TextBrush", "ButtonForeground", "ButtonForegroundPointerOver", "ButtonForegroundPressed",
            "TextControlForeground", "TextControlForegroundFocused", "ComboBoxForeground", "ComboBoxItemForeground",
            "ToolTipForeground", "MenuFlyoutItemForeground");
        Set(Brush.Parse(Muted), "MutedBrush", "StatusBrush", "TextControlPlaceholderForeground", "ComboBoxDropDownGlyphForeground");
        Set(Brush.Parse(Line), "LineBrush", "ButtonBorderBrush", "TextControlBorderBrush", "ComboBoxBorderBrush",
            "ComboBoxDropDownBorderBrush", "MenuFlyoutPresenterBorderBrush");
        Set(accent, "AccentBrush", "ButtonBorderBrushPointerOver", "TextControlBorderBrushFocused",
            "ComboBoxBorderBrushPointerOver", "SystemControlHighlightAccentBrush", "CheckBoxCheckBackgroundFillChecked");
        Set(selection, "SelectionBrush", "ComboBoxItemBackgroundSelected", "ComboBoxItemBackgroundSelectedPointerOver");
        return values;
    }
}
