using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GameDeck.Services;

namespace GameDeck.Views;

/// <summary>The pieces that show a launcher: its icon (or its name in a small tag) and its on/off card.</summary>
public static class LauncherRows
{
    /// <summary>The launcher's icon at <paramref name="size"/>, or (not installed: no icon) its short name in a rounded tag.</summary>
    public static FrameworkElement Icon(string source, double size)
    {
        // the games added by hand: no launcher, a plus in a rounded square
        if (source == Launchers.ManualSource)
        {
            var plus = new Border
            {
                Width = size, Height = size, CornerRadius = new CornerRadius(size / 4), VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = "", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = size * 0.5,
                    Foreground = ThemeService.TextPrimary, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                }
            };
            plus.SetResourceReference(Border.BackgroundProperty, "HoverBg");
            return plus;
        }

        if (Launchers.Icon(source) is { } icon)
        {
            var image = new Image { Source = icon, Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            return image;
        }

        var tag = new Border
        {
            MinWidth = size, Height = size, CornerRadius = new CornerRadius(size / 4), Padding = new Thickness(4, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                // (its own font: inside an icon button the Segoe MDL2 icon font would draw boxes)
                Text = Launchers.ShortName(source), FontFamily = new FontFamily("Segoe UI"),
                FontSize = Math.Max(9, size * 0.34), FontWeight = FontWeights.SemiBold,
                Foreground = ThemeService.TextPrimary, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            }
        };
        tag.SetResourceReference(Border.BackgroundProperty, "HoverBg");
        return tag;
    }

    /// <summary>
    /// One launcher as a settings card with a switch: its icon, its name and how many games it has. <paramref name="changed"/>
    /// runs when the user turns it on or off (not for the value it starts with).
    /// </summary>
    public static CheckBox Switch(string source, int games, bool isOn, Action<bool> changed)
    {
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
        text.Children.Add(new TextBlock { Text = Launchers.SettingName(source), Style = (Style)Application.Current.FindResource("SettingTitle") });
        text.Children.Add(new TextBlock
        {
            Text = games == 1 ? "1 game" : $"{games} games",
            Style = (Style)Application.Current.FindResource("SettingNote")
        });

        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(Icon(source, 30));
        content.Children.Add(text);

        var box = new CheckBox
        {
            Content = content,
            IsChecked = isOn,
            Style = (Style)Application.Current.FindResource("SettingSwitch"),
            Tag = source
        };
        AutomationName(box, Launchers.SettingName(source));

        // attached after IsChecked was set, so the start value doesn't count as a change
        box.Checked += (_, _) => changed(true);
        box.Unchecked += (_, _) => changed(false);
        return box;
    }

    private static void AutomationName(DependencyObject element, string name) =>
        System.Windows.Automation.AutomationProperties.SetName(element, name);
}
