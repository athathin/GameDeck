using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using GameDeck.Services;

namespace GameDeck.Views;

/// <summary>
/// "Pixel 8 wants to use GameDeck on this PC": shown when a device asks to pair through Remote. The device shows a code; the
/// user checks it is the same here and allows it. Not answered within a minute = not allowed. It doesn't take the keyboard from
/// whatever is in front (a key pressed by chance can't allow a device): it is answered with the mouse, and "Don't allow" is the
/// safe choice for Esc.
/// </summary>
public sealed class RemotePairWindow : Window
{
    private readonly TaskCompletionSource<bool> _answer = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly TextBlock _countdown;
    private DateTime _deadline;

    public RemotePairWindow(string device, string code)
    {
        Title = AppInfo.DisplayName;
        Width = 440;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = true;
        Background = ThemeService.AppBg;

        _countdown = new TextBlock { Foreground = ThemeService.TextMuted, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };

        var deny = MakeButton("Don't allow", primary: false);
        var allow = MakeButton("Allow", primary: true);
        deny.Click += (_, _) => Finish(false);
        allow.Click += (_, _) => Finish(true);

        // "123456" shown as "123 456", easier to compare with the phone
        var spaced = code.Length == 6 ? code[..3] + " " + code[3..] : code;

        Content = new Border
        {
            BorderBrush = ThemeService.Accent, BorderThickness = new Thickness(1),
            Padding = new Thickness(28, 24, 28, 22),
            Child = new StackPanel
            {
                Children =
                {
                    new TextBlock
                    {
                        Text = $"{device} wants to use GameDeck on this PC", Foreground = ThemeService.TextPrimary,
                        FontSize = 20, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap
                    },
                    new TextBlock
                    {
                        Text = "Allow it only if the device shows this code:", Foreground = ThemeService.TextSecondary,
                        FontSize = 15, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0)
                    },
                    new TextBlock
                    {
                        Text = spaced, Foreground = ThemeService.TextPrimary, FontSize = 40, FontWeight = FontWeights.SemiBold,
                        FontFamily = new FontFamily("Consolas, Segoe UI"), Margin = new Thickness(0, 10, 0, 0)
                    },
                    new TextBlock
                    {
                        Text = "It will see your library, playtime and stats, and can start games here. You can remove it any time in Settings › Remote.",
                        Foreground = ThemeService.TextSecondary, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0)
                    },
                    new DockPanel
                    {
                        Margin = new Thickness(0, 22, 0, 0),
                        Children =
                        {
                            Docked(new StackPanel { Orientation = Orientation.Horizontal, Children = { deny, allow } }, Dock.Right),
                            _countdown
                        }
                    }
                }
            }
        };

        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Finish(false);
        };

        Closed += (_, _) =>
        {
            _timer.Stop();
            _answer.TrySetResult(false);   // closed any other way (GameDeck exiting): not allowed
        };

        _timer.Tick += (_, _) => ShowCountdown();
    }

    /// <summary>Shows the question and waits for the answer (false when refused, closed, or not answered in time).</summary>
    public Task<bool> AskAsync()
    {
        _deadline = DateTime.UtcNow + RemoteServer.PairingTimeout;
        ShowCountdown();
        _timer.Start();
        Show();
        return _answer.Task;
    }

    private void ShowCountdown()
    {
        var left = (int)Math.Ceiling((_deadline - DateTime.UtcNow).TotalSeconds);
        if (left <= 0)
        {
            Finish(false);
            return;
        }

        _countdown.Text = $"Closes in {left} s";
    }

    private void Finish(bool allowed)
    {
        _answer.TrySetResult(allowed);
        Close();
    }

    private Button MakeButton(string text, bool primary) => new()
    {
        Content = text,
        Style = (Style)FindResource("DialogButton"),
        Background = primary ? ThemeService.Accent : ThemeService.RaisedBg,
        Foreground = primary ? Brushes.White : ThemeService.TextPrimary
    };

    private static UIElement Docked(UIElement element, Dock dock)
    {
        DockPanel.SetDock(element, dock);
        return element;
    }
}
