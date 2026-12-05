using System.Windows;
using System.Windows.Controls;
using GameDeck.Services;
using GameDeck.Views;

namespace GameDeck;

public partial class MainWindow
{
    // ---------- which launchers' games are shown ----------

    private bool _askingLaunchers;

    /// <summary>
    /// After a scan: when it found games of a launcher the user wasn't asked about yet (every launcher, the first time), the
    /// pop-up asks which of them to show. Only over GameDeck's own window in front (never over a game, Big Picture or the
    /// tray): otherwise it waits until the window comes to the front again. Their games are shown meanwhile.
    /// </summary>
    private void AskAboutNewLaunchers()
    {
        if (_askingLaunchers || _bigPicture is not null || !IsVisible || WindowState == WindowState.Minimized) return;

        var owner = _settingsWindow is { IsActive: true } settings ? (Window)settings : this;
        if (!owner.IsActive) return;

        var fresh = _library.NewLaunchers();
        if (fresh.Count == 0) return;

        var firstScan = SettingsService.AskedLaunchers is not { Count: > 0 };
        var launchers = _library.FoundLaunchers().Where(l => fresh.Contains(l.Source)).ToList();

        _askingLaunchers = true;
        var dialog = new LauncherChoiceDialog(launchers, firstScan) { Owner = owner };
        try
        {
            dialog.ShowDialog();
        }
        finally
        {
            _askingLaunchers = false;
        }

        SettingsService.AddAskedLaunchers(fresh);   // (asked: closing the pop-up keeps them all shown)
        if (dialog.Hidden.Count == 0) return;

        foreach (var source in dialog.Hidden)
            SettingsService.SetLauncherShown(source, false);

        _library.ApplyHiddenLaunchers();
        LibraryChanged();
        ShowLaunchersInSettings();
    }

    /// <summary>A launcher turned on or off (Settings › Library › Launchers, here or in Big Picture): the library follows at once.</summary>
    private void SetLauncherShown(string source, bool shown)
    {
        SettingsService.SetLauncherShown(source, shown);
        if (source != Launchers.ManualSource)
            SettingsService.AddAskedLaunchers([source]);   // (chosen in Settings: no need to ask about it any more)

        _library.ApplyHiddenLaunchers();
        LibraryChanged();
        ShowLaunchersInSettings();
    }

    /// <summary>The launcher list of the open settings window (with "Looking…" until the first scan of this run).</summary>
    private void ShowLaunchersInSettings() =>
        SettingsPanel?.ShowLaunchers(_library.FoundLaunchers(), _library.HasScanned);

    private void SettingsPanel_LauncherToggled(string source, bool shown) => SetLauncherShown(source, shown);

    // ---------- the launchers bar: opens the launchers installed on this PC ----------

    /// <summary>One small button per launcher installed on this PC (its own icon), in the library's top row.</summary>
    private void BuildLauncherBar()
    {
        LauncherBar.Children.Clear();

        foreach (var source in Launchers.Installed())
        {
            var chosen = source;
            var button = new Button
            {
                Style = (Style)FindResource("IconButton"),
                Content = LauncherRows.Icon(chosen, 20),
                ToolTip = "Open " + Launchers.DisplayName(chosen),
                Margin = new Thickness(6, 0, 0, 0),
                Tag = chosen
            };
            System.Windows.Automation.AutomationProperties.SetName(button, "Open " + Launchers.DisplayName(chosen));
            button.Click += (_, _) => Launchers.Open(chosen, this);
            LauncherBar.Children.Add(button);
        }

        LauncherBarPanel.Visibility = LauncherBar.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Dispatcher.BeginInvoke(SpreadLauncherBar, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void FilterBar_SizeChanged(object sender, SizeChangedEventArgs e) => SpreadLauncherBar();

    /// <summary>
    /// Spreads the launcher buttons so the top row starts where the row below it (tile size, search, filters) starts:
    /// both rows end at the right edge, so they line up on both sides. With too many launchers they keep a small gap and
    /// the row is simply wider. The Stats tab hides the row below: the buttons stay where they were.
    /// </summary>
    private void SpreadLauncherBar()
    {
        JoinLauncherLine();

        var buttons = LauncherBar.Children.OfType<FrameworkElement>().ToList();
        if (buttons.Count == 0 || !FilterBar.IsVisible || FilterBar.ActualWidth <= 0) return;

        const double minGap = 6;
        double launchersWidth = LauncherBar.ActualWidth;
        double others = TopButtons.ActualWidth - launchersWidth;        // the line, Big Picture and Settings
        double room = FilterBar.ActualWidth - others;                   // what the launchers may fill
        double buttonsWidth = buttons.Sum(b => b.Width);

        double gap = buttons.Count > 1 ? (room - buttonsWidth) / (buttons.Count - 1) : minGap;
        if (gap < minGap) gap = minGap;

        for (int i = 0; i < buttons.Count; i++)
            buttons[i].Margin = new Thickness(i == 0 && buttons.Count > 1 ? 0 : gap, 0, 0, 0);
    }

    /// <summary>
    /// The thin line between the launchers and Big Picture goes on down to the bottom of the search row: the row's own line
    /// (FilterLine, right under it) reaches up to where the top one ends, so the two read as one. Without launchers there is
    /// no line above: the row keeps the space, so the refresh and filter icons stay under Big Picture and Settings.
    /// </summary>
    private void JoinLauncherLine()
    {
        if (!LauncherLine.IsVisible || !FilterBar.IsVisible)
        {
            FilterLine.Visibility = LauncherBarPanel.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Hidden;
            return;
        }

        FilterLine.Visibility = Visibility.Visible;
        var rowHeight = (double)FindResource("ToolbarHeight");
        var top = LauncherLine.TranslatePoint(new Point(0, LauncherLine.ActualHeight), FilterBar).Y;   // (above the row: negative)
        FilterLine.Margin = new Thickness(14, top, 6, 0);
        FilterLine.Height = Math.Max(0, rowHeight - top);
    }
}
