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

        if (_library.ApplyHiddenLaunchers())
            LibraryChanged();
        ShowLaunchersInSettings();
    }

    /// <summary>A launcher turned on or off (Settings › Library › Launchers, here or in Big Picture): the library follows at once.</summary>
    private async Task SetLauncherShownAsync(string source, bool shown)
    {
        SettingsService.SetLauncherShown(source, shown);
        SettingsService.AddAskedLaunchers([source]);   // (chosen in Settings: no need to ask about it any more)

        if (_library.ApplyHiddenLaunchers())
            LibraryChanged();
        else
            await ScanAsync();   // (no scan in this run yet: it finds the launcher's games)

        ShowLaunchersInSettings();
    }

    /// <summary>The launcher list of the open settings window (with "Looking…" until the first scan of this run).</summary>
    private void ShowLaunchersInSettings() =>
        SettingsPanel?.ShowLaunchers(_library.FoundLaunchers(), _library.HasScanned);

    private async void SettingsPanel_LauncherToggled(string source, bool shown) => await SetLauncherShownAsync(source, shown);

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
    }
}
