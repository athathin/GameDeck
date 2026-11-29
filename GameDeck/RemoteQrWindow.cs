using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GameDeck.Services;
using QRCoder;

namespace GameDeck.Views;

/// <summary>
/// Settings › Remote › "Pair the app": a QR code for the GameDeck app to scan. It holds this PC's addresses, the certificate's
/// fingerprint (so the app only ever trusts this PC) and a one-time secret. Works once, for five minutes; closing the window
/// cancels it. When the app has paired, the window says so and closes.
/// </summary>
public sealed class RemoteQrWindow : Window
{
    private readonly RemoteServer _server;
    private readonly Image _qr = new() { Width = 280, Height = 280, Stretch = Stretch.Uniform };
    private readonly Border _qrFrame;
    private readonly TextBlock _status;
    private readonly Button _newCode;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly TextBlock _copy;
    private DateTime _untilUtc;
    private bool _done;
    private string _link = "";

    public RemoteQrWindow(RemoteServer server)
    {
        _server = server;

        Title = $"{AppInfo.DisplayName}: pair the app";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = ThemeService.AppBg;
        TitleBarStyler.Apply(this);

        _status = new TextBlock { Foreground = ThemeService.TextMuted, FontSize = 13, TextAlignment = TextAlignment.Center,
                                  TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };

        _newCode = new Button { Content = "Show a new code", Style = (Style)FindResource("DialogButton"), Margin = new Thickness(0, 12, 0, 0),
                                HorizontalAlignment = HorizontalAlignment.Center, Background = ThemeService.Accent,
                                Foreground = Brushes.White, Visibility = Visibility.Collapsed };
        _newCode.Click += (_, _) => ShowNewCode();

        // for a phone whose camera won't read the code: the same link, to paste in the app ("Paste a pairing link")
        _copy = new TextBlock
        {
            Text = "Can't scan it? Copy the pairing link", Foreground = ThemeService.Accent, FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 0), Cursor = System.Windows.Input.Cursors.Hand
        };
        _copy.MouseLeftButtonUp += (_, _) =>
        {
            try
            {
                Clipboard.SetText(_link);
                _copy.Text = "Copied. Paste it in the app within the time left.";
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                _copy.Text = "Couldn't copy it: try again.";
            }
        };

        // the code on white with a quiet margin: phone cameras read it best that way, in the dark theme too
        _qrFrame = new Border
        {
            Background = Brushes.White, CornerRadius = new CornerRadius(12), Padding = new Thickness(14),
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 18, 0, 0), Child = _qr
        };

        Content = new StackPanel
        {
            Margin = new Thickness(28, 22, 28, 24),
            Children =
            {
                new TextBlock { Text = "Pair the GameDeck app", Foreground = ThemeService.TextPrimary, FontSize = 20, FontWeight = FontWeights.SemiBold },
                new TextBlock
                {
                    Text = "In the app on your phone, tap \"Scan the QR code\" and point the camera here. The connection is encrypted, and the app will only ever talk to this PC.",
                    Foreground = ThemeService.TextSecondary, FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0)
                },
                _qrFrame,
                _status,
                _newCode,
                _copy
            }
        };

        _timer.Tick += (_, _) => ShowTimeLeft();
        _server.QrPaired += Paired;

        Closed += (_, _) =>
        {
            _timer.Stop();
            _server.QrPaired -= Paired;
            if (!_done) _server.StopQrPairing();   // a code nobody scanned stops working when its window closes
        };

        ShowNewCode();
    }

    private void ShowNewCode()
    {
        var link = _link = _server.StartQrPairing();
        _copy.Text = "Can't scan it? Copy the pairing link";
        _copy.Visibility = Visibility.Visible;

        using var data = new QRCodeGenerator().CreateQrCode(link, QRCodeGenerator.ECCLevel.M);
        var png = new PngByteQRCode(data).GetGraphic(8, drawQuietZones: false);

        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = new MemoryStream(png);
        image.EndInit();
        image.Freeze();
        RenderOptions.SetBitmapScalingMode(_qr, BitmapScalingMode.NearestNeighbor);   // sharp squares

        _qr.Source = image;
        _qrFrame.Opacity = 1;
        _newCode.Visibility = Visibility.Collapsed;
        _untilUtc = DateTime.UtcNow + RemoteServer.QrLifetime;
        ShowTimeLeft();
        _timer.Start();
    }

    private void ShowTimeLeft()
    {
        var left = _untilUtc - DateTime.UtcNow;
        if (left <= TimeSpan.Zero)
        {
            _timer.Stop();
            _server.StopQrPairing();
            _qrFrame.Opacity = 0.15;
            _copy.Visibility = Visibility.Collapsed;
            _status.Text = "This code has expired.";
            _newCode.Visibility = Visibility.Visible;
            return;
        }

        _status.Text = $"Works once, for {left.Minutes}:{left.Seconds:00} more.";
    }

    private void Paired(string device)
    {
        _done = true;
        _timer.Stop();
        _qrFrame.Opacity = 0.15;
        _copy.Visibility = Visibility.Collapsed;
        _status.Foreground = ThemeService.TextPrimary;
        _status.FontSize = 16;
        _status.Text = $"✓  {device} is paired.";

        var close = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        close.Tick += (_, _) =>
        {
            close.Stop();
            Close();
        };
        close.Start();
    }
}
