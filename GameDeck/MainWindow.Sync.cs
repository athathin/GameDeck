using System.Windows.Threading;
using GameDeck.Services;

namespace GameDeck;

/// <summary>Your other PCs (Settings › Remote): the play sessions sync with the linked PCs (LinkedPcs).</summary>
public partial class MainWindow
{
    private readonly DispatcherTimer _pcSyncTimer = new() { Interval = TimeSpan.FromMinutes(10) };

    /// <summary>A sync shortly after start-up, then every 10 minutes and a few seconds after each game: nothing when no PC is linked.</summary>
    private void StartPcSync()
    {
        LinkedPcs.OwnGames = () => _library.Games.ToList();
        LinkedPcs.OwnPlaytime = _userData.PlaytimeParts;
        PcGames.Changed += () =>
        {
            if (_view == "Stats") Refresh();   // (another PC's games arrived or went)
        };

        _pcSyncTimer.Tick += async (_, _) => await SyncPcsAsync();
        _pcSyncTimer.Start();

        _tracker.Ended += _ => Later(TimeSpan.FromSeconds(5));   // (the session that just ended goes to the other PCs)
        Later(TimeSpan.FromSeconds(20));                         // (once start-up is over)

        void Later(TimeSpan wait)
        {
            var once = new DispatcherTimer { Interval = wait };
            once.Tick += async (_, _) =>
            {
                once.Stop();
                await SyncPcsAsync();
            };
            once.Start();
        }
    }

    /// <summary>Syncs with every linked PC; <paramref name="manual"/> ("Sync now", or right after linking) says how it went.</summary>
    private async Task SyncPcsAsync(bool manual = false)
    {
        if (LinkedPcs.All.Count == 0) return;

        var arrived = await LinkedPcs.SyncAsync(_sessions);
        if (arrived > 0 && _view == "Stats")
            Refresh();   // (the other PCs' play shows up at once)

        if (manual)
        {
            var problems = LinkedPcs.All.Count(p => p.Problem is not null);
            SettingsPanel?.ShowLinkedStatus(problems > 0
                ? "Not every PC could be reached: see the list above."
                : arrived == 0 ? "Synced. Nothing new arrived." : arrived == 1 ? "Synced: 1 new session arrived." : $"Synced: {arrived} new sessions arrived.");
        }
    }

    private async void SettingsPanel_SyncRequested(object? sender, EventArgs e) => await SyncPcsAsync(manual: true);
}
