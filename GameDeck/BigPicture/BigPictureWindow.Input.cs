using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using GameDeck.Models;
using GameDeck.Services;
using static GameDeck.Views.BigPictureLook;

namespace GameDeck.Views;

public partial class BigPictureWindow
{
    // ---------- what the buttons do ----------

    /// <param name="fromMouse">A hint was clicked (BigPictureWindow.Mouse.cs): the pointer stays on screen.</param>
    private void Handle(PadButton button, bool fromMouse = false)
    {
        if (!fromMouse && Mouse.OverrideCursor is null)
            HideCursor();   // a button or a key was used: no pointer needed

        // (scrolling with the right stick is silent: it repeats 20 times a second; so is a press against the end of a row)
        if (button is not (PadButton.ScrollUp or PadButton.ScrollDown) && !AgainstTheEnd(button))
            NavSounds.Play(button switch
            {
                PadButton.Confirm or PadButton.Start or PadButton.Y => NavSound.Select,
                PadButton.RightTrigger when _overlay == Overlay.None && IsGamesTab => NavSound.Select,   // (a random game; elsewhere it scrolls)
                PadButton.Back => NavSound.Back,
                _ => NavSound.Move
            });

        // an open menu / keyboard / panel takes all the input
        if (_overlay != Overlay.None)
        {
            HandleOverlay(button);
            return;
        }

        // the "Continue playing" row takes the directions while it is selected
        if (_stripFocus && HandleStrip(button))
            return;

        // the icons at the top (search, filters, settings, power) are selected with the stick: they take the directions
        if (_topFocus && HandleTopBar(button))
            return;

        // the Media tab: the stick moves through the grid of pictures
        if (_tab == MediaTab && HandleMedia(button))
            return;

        switch (button)
        {
            case PadButton.Left: Move(-1); break;
            case PadButton.Right: Move(1); break;
            case PadButton.Up: UpOrDown(-1); break;      // up to the icons at the top; scrolls the Stats tab
            case PadButton.Down: UpOrDown(1); break;
            case PadButton.Confirm when _tab == StatsTab: OpenFreeSpace(); break;   // the biggest games, to uninstall one
            case PadButton.Confirm: OpenDetails(); break;   // like desktop mode: the game's page first, Play from there
            case PadButton.Back: AskToExit(); break;   // not instantly: it could be a stray press
            case PadButton.X: if (_tab == StatsTab) RefreshStats(launchers: true); else ToggleFavorite(); break;
            case PadButton.Y: OpenSearch(); break;
            case PadButton.Select: OpenFilters(); break;
            case PadButton.Start: OpenGameMenu(); break;   // the right-click menu of the desktop library
            case PadButton.Home: OpenPower(); break;
            case PadButton.LeftTrigger or PadButton.RightTrigger when _tab == StatsTab:
                ScrollPage(StatsScroll, TriggerDirection(button));   // a page of the stats
                break;
            case PadButton.ScrollUp or PadButton.ScrollDown when _tab == StatsTab:
                ScrollSmoothly(StatsScroll, button);   // the right stick: the stats glide up / down
                break;
            case PadButton.RightTrigger when IsGamesTab: PickRandom(); break;   // (LT does nothing on the row of games)
            case PadButton.LeftShoulder: SwitchTab(-1); break;
            case PadButton.RightShoulder: SwitchTab(1); break;
        }
    }

    /// <summary>
    /// True when the press would move the selection past the end of the row it is in (the games, the Continue playing row,
    /// the Media tab's pictures): nothing moves, so no tick either. Follows the order Handle passes the press on in.
    /// </summary>
    private bool AgainstTheEnd(PadButton button)
    {
        if (_overlay != Overlay.None || button is not (PadButton.Left or PadButton.Right or PadButton.Down)) return false;

        static bool AtEnd(PadButton button, int index, int count) =>
            count == 0 || (button == PadButton.Left && index <= 0) || (button == PadButton.Right && index >= count - 1);

        if (_stripFocus && StripAvailable)
            return button != PadButton.Down && AtEnd(button, Math.Clamp(_stripIndex, 0, Math.Max(0, _continueItems.Count - 1)), _continueItems.Count);
        if (_topFocus)
            return false;   // (the icons at the top have their own ends)
        if (_tab == MediaTab)
            return button == PadButton.Down ? _mediaIndex >= _mediaCells.Count - 1 : AtEnd(button, _mediaIndex, _mediaCells.Count);
        if (IsGamesTab)
            return button != PadButton.Down && AtEnd(button, Carousel.SelectedIndex, _items.Count);

        return false;
    }

    private void HandleOverlay(PadButton button)
    {
        switch (_overlay)
        {
            case Overlay.Search: HandleSearch(button); break;
            case Overlay.Filters: HandleFilters(button); break;
            case Overlay.Power: HandlePower(button); break;
            case Overlay.Details: HandleDetails(button); break;
            case Overlay.Settings: HandleSettings(button); break;
            case Overlay.GameMenu: HandleGameMenu(button); break;
            case Overlay.Browse: HandleBrowse(button); break;
            case Overlay.Shots: HandleShots(button); break;
            case Overlay.Shortcuts: HandleShortcuts(button); break;
        }
    }

    // the button selected on a game's page, top to bottom: "← Library", Play, "Add screenshots"
    private enum DetailsButton { Library, Play, AddShots }

    private DetailsButton _detailsButton = DetailsButton.Play;

    private void HandleDetails(PadButton button)
    {
        switch (button)
        {
            case PadButton.Confirm when _detailsButton == DetailsButton.AddShots:
                if (DetailsView.DataContext is Game game) OpenShotBrowse(game);   // (the game whose page is open)
                break;
            case PadButton.Confirm when _detailsButton == DetailsButton.Library: SavePending(); CloseOverlay(); break;
            case PadButton.Confirm: _ = PressPlayThenLaunch(); break;

            // Down: "← Library" → Play → "Add screenshots" → then the page scrolls (history, sessions...). Up: the page
            // scrolls back until "Add screenshots" is on screen again, then Play (at the top), then "← Library"
            case PadButton.Down when _detailsButton == DetailsButton.Library: SelectDetailsButton(DetailsButton.Play); break;
            case PadButton.Down when _detailsButton == DetailsButton.Play: SelectDetailsButton(DetailsButton.AddShots); break;
            case PadButton.Down: ScrollPage(DetailsView.Scroller, 1, part: 1 / 3.0); break;
            case PadButton.Up when _detailsButton == DetailsButton.AddShots:
                if (DetailsView.AddShotsInView || !ScrollPage(DetailsView.Scroller, -1, part: 1 / 3.0))
                {
                    SelectDetailsButton(DetailsButton.Play);
                    DetailsView.ScrollToTop();
                }
                break;
            case PadButton.Up when _detailsButton == DetailsButton.Play: SelectDetailsButton(DetailsButton.Library); break;

            // the triggers scroll a page at a time, whichever button is selected; the right stick glides
            case PadButton.LeftTrigger or PadButton.RightTrigger: ScrollPage(DetailsView.Scroller, TriggerDirection(button)); break;
            case PadButton.ScrollUp or PadButton.ScrollDown: ScrollSmoothly(DetailsView.Scroller, button); break;
            case PadButton.Y when DetailsView.Shots.Count > 0: OpenShots(DetailsView.Shots, 0); break;
            case PadButton.X: if (DetailsView.DataContext is Game shown) FavoriteOnDetails(shown); break;
            case PadButton.Left: RateOnDetails(-1); break;
            case PadButton.Right: RateOnDetails(1); break;
            case PadButton.Back: SavePending(); CloseOverlay(); break;
        }
    }

    private void SelectDetailsButton(DetailsButton selected)
    {
        _detailsButton = selected;

        switch (selected)
        {
            case DetailsButton.Library: DetailsView.SelectBack(); break;
            case DetailsButton.AddShots: DetailsView.SelectAddShots(); break;
            default: DetailsView.SelectPlay(); break;
        }

        FillDetailsHints();
    }

    private bool _pressingPlay;

    /// <summary>Shows the Play button being pressed for a moment, then starts the game.</summary>
    private async Task PressPlayThenLaunch()
    {
        if (_pressingPlay || _closing) return;

        _pressingPlay = true;
        DetailsView.PressPlay();
        await Task.Delay(180);

        // the launch sound plays to its end before this screen closes and the game starts (closing cut it off halfway)
        if (!_closing && _overlay == Overlay.Details && SettingsService.NavSounds)
        {
            NavSounds.Play(NavSound.Launch);
            await Task.Delay(NavSounds.LaunchMilliseconds);
        }

        _pressingPlay = false;

        if (!_closing && _overlay == Overlay.Details)
            LaunchSelected();
    }

    private void OpenDetails()
    {
        if (Carousel.SelectedItem is Game game)
            OpenDetails(game);
    }

    /// <summary>A game's page (from its tile, or from a picture of the Media tab). Back closes it.</summary>
    private void OpenDetails(Game game)
    {
        var ranked = _library.Where(g => !g.IsHidden && g.PlaytimeSeconds > 0).OrderByDescending(g => g.PlaytimeSeconds).ToList();
        DetailsView.Show(game, ranked.IndexOf(game) + 1, ranked.Count, _sessions.Recent(8, game), _sessions.History(game),
                         SteamAppInfo.AddOnsOf(_library, game));
        _detailsButton = DetailsButton.Play;
        DetailsView.SetPlayLabel(resume: ReferenceEquals(game, NowPlaying));
        DetailsView.SelectPlay();   // the controller has no pointer: show Play as the selected button

        FillDetailsHints();
        ShowOverlay(Overlay.Details);   // (the "Scroll" hint follows once the page is laid out)
    }

    private void FillDetailsHints()
    {
        var l = Labels();
        var hints = new List<(string, string)>
        {
            (l.Confirm, _detailsButton switch { DetailsButton.AddShots => "Add screenshots", DetailsButton.Library => "Library", _ => "Play" })
        };

        if (DetailsView.Shots.Count > 0)
            hints.Add((l.Y, "Screenshots"));

        hints.Add((ShownKind == ControllerKind.None ? "← →" : "◀ ▶", "Rate"));
        hints.Add((l.X, "Favorite"));

        hints.Add((l.Back, "Back"));
        AddScrollHint(hints, Scrollable(DetailsView.Scroller));
        FillHints(DetailsHints, hints.ToArray());
    }

    /// <summary>The input device changed while a panel was open: its hints show the other device's buttons now.</summary>
    private void RefreshOpenPanelHints()
    {
        switch (_overlay)
        {
            case Overlay.Settings: FillSettingsHints(); break;
            case Overlay.Filters: FillFilterHints(); break;
            case Overlay.GameMenu when _menuPages.Count > 0: FillGameMenuHints(); break;
            case Overlay.Details: FillDetailsHints(); break;
            case Overlay.Browse: FillBrowseHints(); break;
            case Overlay.Shots: FillShotHints(); break;
            case Overlay.Shortcuts: RenderShortcuts(); break;   // (the card shows the buttons of the controller in use)
        }
    }

    private void DetailsView_BackRequested(object? sender, EventArgs e) => CloseOverlay();

    /// <summary>
    /// The page ends just above the hints (they lie over the game's picture, which fills the screen). (The page has 24 of its
    /// own around it, room for a selected button's glow: 56 / 36 from the screen's edges, 16 above the hints, as before.)
    /// </summary>
    private void DetailsHints_SizeChanged(object sender, SizeChangedEventArgs e) =>
        DetailsView.PageMargin = new Thickness(32, 12, 32, 32 + 16 + DetailsHints.ActualHeight - 24);

    private void DetailsView_FavoriteRequested(object? sender, Game game) => FavoriteOnDetails(game);

    private void FavoriteOnDetails(Game game)
    {
        if (ReferenceEquals(Carousel.SelectedItem, game))
        {
            ToggleFavorite();
            return;
        }

        // (opened from a picture, or already gone from the Favorites row behind the page)
        _toggleFavorite(game);
        if (_tab == 1) ApplyTab(preserveSelection: true);
    }

    /// <summary>A star on the game's page was clicked with the mouse.</summary>
    private void DetailsView_RatingRequested(object? sender, (Game Game, int Rating) e)
    {
        e.Game.Rating = e.Rating;   // (shown at once; saved a moment later, like left / right)
        SaveSoon(() => _gameActions.SetRating(e.Game, e.Game.Rating));
    }

    /// <summary>Left / right on a game's page: one star less / more (shown at once, saved once the presses stop).</summary>
    private void RateOnDetails(int step)
    {
        if (DetailsView.DataContext is not Game game) return;

        game.Rating = Math.Clamp(game.Rating + step, 0, 5);
        DetailsView.ShowRating(game);
        SaveSoon(() => _gameActions.SetRating(game, game.Rating));
    }

    private void DetailsView_PlayRequested(object? sender, Game game) => _ = PressPlayThenLaunch();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (WakeFromScreenSaver())
        {
            e.Handled = true;   // the key only woke the screen
            return;
        }

        SetPadInUse(false);

        // choosing a new quick launch shortcut: every key press is part of it
        if (_capturingShortcut && _overlay == Overlay.Settings)
        {
            CaptureShortcut(e);
            e.Handled = true;
            return;
        }

        // typing in the search box: letters arrive as text (Window_PreviewTextInput); only the keys below are handled here
        PadButton? pad = e.Key switch
        {
            Key.Left => PadButton.Left,
            Key.Right => PadButton.Right,
            Key.Up => PadButton.Up,
            Key.Down => PadButton.Down,
            Key.Enter => PadButton.Confirm,
            Key.Escape => PadButton.Back,
            Key.Space when _overlay != Overlay.Search => PadButton.Confirm,
            Key.S when _overlay == Overlay.Details => PadButton.Y,      // the game's screenshots
            Key.Back when _overlay == Overlay.Search => PadButton.X,    // backspace
            Key.F when _overlay == Overlay.Browse => PadButton.X,       // add the picked games
            Key.Delete or Key.F when _overlay == Overlay.Shots => PadButton.X,   // move the picture to the Recycle Bin (asks first)
            Key.Delete when _overlay == Overlay.None && _tab == MediaTab => PadButton.X,
            Key.PageUp when _overlay == Overlay.Search => PadButton.LeftTrigger,     // the text cursor one place left
            Key.PageDown when _overlay == Overlay.Search => PadButton.RightTrigger,  // and right
            Key.Tab => PadButton.Select,
            _ => null
        };

        // the letter shortcuts only exist while no menu is open (they would clash with typing)
        if (pad is null && _overlay == Overlay.None)
        {
            pad = e.Key switch
            {
                Key.F => PadButton.X,
                Key.S or Key.OemQuestion => PadButton.Y,
                Key.P => PadButton.Home,
                Key.M or Key.Apps => PadButton.Start,
                Key.R => PadButton.RightTrigger,
                Key.PageUp => PadButton.LeftShoulder,
                Key.PageDown => PadButton.RightShoulder,
                _ => null
            };
        }

        if (pad is null) return;

        Handle(pad.Value);
        e.Handled = true;
    }

    /// <summary>A real keyboard can type into the search box too.</summary>
    private void Window_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (_overlay != Overlay.Search) return;

        foreach (var c in e.Text)
        {
            if (char.IsLetterOrDigit(c) || " '-.,:!@#$%^&*()\"<>_=+;/?\\|".Contains(c))   // (every symbol the on-screen keys have)
                TypeText(c.ToString());   // (as typed: the real keyboard has its own Shift and Caps Lock)
        }

        e.Handled = true;
    }

    /// <summary>A click during the screen saver only wakes the screen.</summary>
    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (WakeFromScreenSaver())
            e.Handled = true;
    }

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (WakeFromScreenSaver())
        {
            e.Handled = true;
            return;
        }

        SetPadInUse(false);

        if (_overlay == Overlay.None)
        {
            if (_tab == StatsTab)
                ScrollStats(e.Delta > 0 ? -1 : 1);
            else if (_tab == MediaTab)
                MediaScroll.ScrollToVerticalOffset(Math.Max(0, MediaScroll.VerticalOffset - e.Delta));
            else
                Move(e.Delta > 0 ? -1 : 1);

            e.Handled = true;
        }

        // (with a panel open the wheel is left alone: the list under the pointer scrolls by itself)
    }

    private void SearchButton_Click(object sender, MouseButtonEventArgs e) => OpenSearch();

    private void FilterButton_Click(object sender, MouseButtonEventArgs e) => OpenFilters();

    private void PowerButton_Click(object sender, MouseButtonEventArgs e) => OpenPower();

    private void SettingsButton_Click(object sender, MouseButtonEventArgs e) => OpenSettings();

    // ---------- the mouse on the row of games ----------

    private Game? _pressedTile;
    private bool _hoverSelecting;   // the mouse chose the tile: the row must not glide to center it under the pointer

    private Game? TileUnder(object source) =>
        source is DependencyObject element &&
        ItemsControl.ContainerFromElement(Carousel, element) is ListBoxItem { DataContext: Game game }
            ? game
            : null;

    /// <summary>The tile under the mouse becomes the selected one, as with the stick (the row only follows when you move the mouse).</summary>
    private void Carousel_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        // only a real move of a visible pointer chooses a tile (not tiles gliding under the hidden one)
        if (!PointerIsChoosing) return;

        if (_overlay != Overlay.None || TileUnder(e.OriginalSource) is not { } game ||
            ReferenceEquals(game, Carousel.SelectedItem))
            return;

        if (_topFocus)
            FocusTopBar(false);
        if (_stripFocus)
            FocusStrip(false);

        _hoverSelecting = true;
        try { Carousel.SelectedItem = game; }
        finally { _hoverSelecting = false; }
    }

    // A tile can't take the keyboard focus, and a list only selects an item it can focus: so a click is handled here.
    // Like in the desktop library, a click on a tile opens the game's page.
    private void Carousel_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        _pressedTile = TileUnder(e.OriginalSource);

    private void Carousel_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var tile = TileUnder(e.OriginalSource);
        var pressed = _pressedTile;
        _pressedTile = null;

        // (pressed and released on the same tile; not on empty space, not behind an open menu)
        if (_overlay != Overlay.None || tile is null || !ReferenceEquals(tile, pressed))
            return;

        Carousel.SelectedItem = tile;
        OpenDetails();
    }

    private void Move(int step)
    {
        if (_items.Count == 0) return;

        Carousel.SelectedIndex = Math.Clamp(Math.Max(Carousel.SelectedIndex, 0) + step, 0, _items.Count - 1);
    }

    private void UpOrDown(int direction)
    {
        if (_tab == StatsTab)
        {
            // scroll the stats; at the very top, up goes on to the icons
            if (direction < 0 && StatsScroll.VerticalOffset <= 0)
                FocusTopBar(true);
            else
                ScrollStats(direction);
        }
        else if (direction < 0)
        {
            if (StripAvailable) FocusStrip(true);   // the row of last played games sits above the tiles
            else FocusTopBar(true);
        }
    }

    private void ScrollStats(int direction) =>
        StatsScroll.ScrollToVerticalOffset(Math.Max(0, StatsScroll.VerticalOffset + direction * 240));

    /// <summary>One small step of the right stick's scrolling (it repeats 20 times a second while the stick is held: ~800 px/s).</summary>
    private static void ScrollSmoothly(ScrollViewer scroller, PadButton button) =>
        scroller.ScrollToVerticalOffset(Math.Clamp(scroller.VerticalOffset + (button == PadButton.ScrollUp ? -40 : 40), 0,
                                                   scroller.ScrollableHeight));

    private void LaunchSelected()
    {
        // the game whose page is open (it may have come from the Media tab, not from a tile)
        var chosen = _overlay == Overlay.Details ? DetailsView.DataContext : Carousel.SelectedItem;
        if (chosen is Game game)
            Launch(game);
    }

    /// <summary>Starts the game (or goes back to it when it is running already), closing this screen.</summary>
    private void Launch(Game game)
    {
        if (_closing) return;

        // the game is running already: Play means going back to it
        if (ReferenceEquals(game, NowPlaying))
        {
            ResumeGame(game);
            return;
        }

        LaunchedGame = true;
        CloseScreen();
        _launch(game);   // after closing, so the game isn't started behind a full-screen window
    }

    /// <summary>Play pressed in the phone app (Remote) while Big Picture is open: the same as pressing Play here.</summary>
    public void LaunchFromRemote(Game game) => Launch(game);

    private void CloseScreen()
    {
        if (_closing) return;

        _closing = true;
        if (!LaunchedGame)
            NavSounds.Play(NavSound.Exit);   // (starting a game has its own sound, played before this)

        Close();
    }

    /// <summary>Closes this screen, then does something in the main window (minimize, exit...).</summary>
    private void CloseThen(Action after, bool keepMainHidden = true)
    {
        KeepMainHidden = keepMainHidden;
        CloseScreen();
        after();
    }

    private void ToggleFavorite()
    {
        if (Carousel.SelectedItem is not Game game) return;

        var index = Carousel.SelectedIndex;
        _toggleFavorite(game);

        // in the Favorites tab an un-favorited game leaves the list
        if (_tab == 1 && !game.IsFavorite)
        {
            _items.Remove(game);
            EmptyText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Carousel.SelectedIndex = _items.Count == 0 ? -1 : Math.Min(index, _items.Count - 1);
        }
    }

    /// <summary>RT: a game at random, one of the Up next games when the row has some (not the one selected now, when there are others).</summary>
    private void PickRandom()
    {
        if (_items.Count == 0) return;

        var upNext = Enumerable.Range(0, _items.Count).Where(i => _items[i].Status == GameStatus.UpNext).ToList();
        var pool = upNext.Count > 0 ? upNext : Enumerable.Range(0, _items.Count).ToList();
        if (pool.Count > 1)
            pool.Remove(Carousel.SelectedIndex);

        Carousel.SelectedIndex = pool[Random.Shared.Next(pool.Count)];
    }
}
