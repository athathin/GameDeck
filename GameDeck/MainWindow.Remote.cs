using GameDeck.Models;
using GameDeck.Services;
using GameDeck.Views;

namespace GameDeck;

/// <summary>Remote (Settings › Remote): what the phone app may see and do, answered from the main window's library.</summary>
public partial class MainWindow
{
    private RemoteHost? _remoteHost;

    private RemoteHost RemoteHost => _remoteHost ??= new RemoteHost
    {
        Games = () => _library.Games.Where(g => !g.IsHidden && !g.IsAddOn).OrderBy(g => g.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList(),
        NowPlaying = () => _tracker.RunningGame is { } game && _tracker.RunningSinceUtc is { } since ? (game, since) : null,
        Launch = LaunchFromRemoteAsync,
        AskToPair = (device, code) => new RemotePairWindow(device, code).AskAsync(),
        AllGames = () => _library.Games.ToList(),
        PlaytimeParts = _userData.PlaytimeParts,
        Sessions = _sessions,
        Edit = EditFromRemote,
        HiddenKeys = () => _library.Games.Where(g => g.IsHidden).Select(g => g.LaunchTarget).ToHashSet(StringComparer.OrdinalIgnoreCase),
        SessionsChanged = () =>
        {
            if (_view == "Stats") Refresh();   // (the phone's play shows up at once)
        },
        CloseGame = CloseFromRemote,
        Power = PowerCountdownWindow.StartFromRemote
    };

    /// <summary>
    /// "Close game" on the phone: the running game is asked to close the normal way (it may ask to save), or with
    /// <paramref name="force"/> its programs are ended ("Close anyway", after it didn't close). Started here, not waited for:
    /// the phone sees it end in Now Playing. False when no game runs that GameDeck can close.
    /// </summary>
    private bool CloseFromRemote(bool force)
    {
        if (_tracker.RunningGame is not { TrackingFolder: { } folder }) return false;

        _ = force ? RunningGame.ForceCloseAsync(folder) : RunningGame.CloseAsync(folder);
        return true;
    }

    /// <summary>Favorite, rating, status or notes changed on the phone: saved the same way the game's menu saves them.</summary>
    private void EditFromRemote(Game game, GameEdit edit)
    {
        if (edit.Favorite is { } favorite) _userData.SetFavorite(game, favorite);
        if (edit.Status is { } status) _userData.SetStatus(game, status);
        if (edit.Notes is { } notes) _userData.SetNotes(game, notes);
        if (edit.Rating is { } rating) _userData.SetRating(game, rating);

        Refresh();   // the game may move, or leave a filtered view (its open page follows by itself)
    }

    /// <summary>Starts or stops Remote to match its setting (at start-up, and when it is switched in Settings).</summary>
    private void ApplyRemote() => RemoteServer.Apply(Dispatcher, RemoteHost);

    private void SettingsPanel_RemoteChanged(object? sender, EventArgs e) => ApplyRemote();

    /// <summary>
    /// Play pressed on the phone. Another game running: nothing starts ("busy"), so a press on the couch never piles a second
    /// game on the first. Big Picture open: it starts from there, like its own Play (Big Picture steps aside for the game).
    /// </summary>
    private async Task<string> LaunchFromRemoteAsync(Game game)
    {
        if (_tracker.RunningGame is { } running)
            return ReferenceEquals(running, game) ? "running" : "busy";

        if (_launching) return "busy";

        if (_bigPicture is not null)
        {
            _bigPicture.LaunchFromRemote(game);
            return "started";
        }

        return await LaunchCoreAsync(game, null) ? "started" : "cancelled";
    }
}
