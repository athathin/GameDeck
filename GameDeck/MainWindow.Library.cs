using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using GameDeck.Models;
using GameDeck.Services;
using GameDeck.Views;

namespace GameDeck;

public partial class MainWindow
{
    // ---------- showing the library ----------

    /// <param name="reapplyUserData">False when only the search text changed: nothing the user saved is different, so the
    /// favorites, names, categories... don't have to be copied onto every game again for each typed letter.</param>
    private void Refresh(bool reapplyUserData = true)
    {
        if (reapplyUserData)
        {
            _userData.RecordAddedDates(_library.Games);   // games that just showed up get today's date ("Recently added")

            foreach (var game in _library.Games)
            {
                _userData.Apply(game);

                var info = GameInfoService.For(game);   // (the stores' details: description, developers, genres...)
                game.Info = info is { IsEmpty: false } ? info : null;
                game.Genres = game.Info?.Genres ?? [];
                game.NoStoreInfo = GameInfoService.NothingFound(game);
            }

            DiskUsage.ApplySaved(_library.Games);   // the sizes measured before (new games are measured in the background)
            SteamAppInfo.Apply(_library.Games, _steamApps);   // DLC and soundtracks installed as Steam apps aren't games
        }

        // a launcher / category that no longer has any games (after a scan) stops being a filter
        _sourceFilters.RemoveWhere(source => source == ManualSource
            ? SettingsService.HiddenLaunchers.Contains(ManualSource)   // ("Other" stays offered unless turned off in Settings)
            : !_library.Games.Any(g => g.Source == source));
        _categoryFilters.RemoveWhere(category => !_library.Games.Any(g => HasTag(g, category)));
        _genreFilters.RemoveWhere(genre => !_library.Games.Any(g => g.Genres.Contains(genre, StringComparer.CurrentCultureIgnoreCase)));
        UpdateFilterButtons();

        var stats = _view == "Stats";
        var media = _view == "Media";
        GameList.Visibility = stats || media ? Visibility.Collapsed : Visibility.Visible;
        StatsPanel.Visibility = stats ? Visibility.Visible : Visibility.Collapsed;
        MediaPanel.Visibility = media ? Visibility.Visible : Visibility.Collapsed;
        FilterBar.Visibility = stats || media ? Visibility.Collapsed : Visibility.Visible;
        RefreshStatsButton.Visibility = stats ? Visibility.Visible : Visibility.Collapsed;

        if (media)
        {
            UpdateContinue(false);
            EmptyText.Visibility = Visibility.Collapsed;
            if (!_mediaLoaded)
                StatusText.Text = "";
            ShowMedia();   // (only reads the folders when the tab is opened, not on every refresh)
            return;
        }

        ClearMedia();   // left the tab: let go of its pictures

        if (stats)
        {
            UpdateContinue(false);
            ShowStats();
            EmptyText.Visibility = Visibility.Collapsed;
            StatusText.Text = $"{_library.Games.Count(g => !g.IsAddOn)} games";   // (like "games in library": DLC isn't a game)
            return;
        }

        var query = SearchBox.Text.Trim();

        IEnumerable<Game> shown = _library.Games;
        if (!_showHidden)
            shown = shown.Where(g => !g.IsHidden);
        if (!_showAddOns)
            shown = shown.Where(g => !g.IsAddOn);
        if (_sourceFilters.Count > 0)
            shown = shown.Where(g => _sourceFilters.Contains(g.Source));
        if (_categoryFilters.Count > 0)
            shown = shown.Where(g => g.Tags.Any(_categoryFilters.Contains));
        if (_statusFilters.Count > 0)
            shown = shown.Where(g => _statusFilters.Contains(g.Status));
        if (_smartFilters.Count > 0)
            shown = shown.Where(g => _smartFilters.Any(f => f.Matches(g)));
        if (_genreFilters.Count > 0)
            shown = shown.Where(g => g.Genres.Any(_genreFilters.Contains));
        if (query.Length > 0)
            shown = shown.Where(g => g.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                                     g.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase));

        shown = _view switch
        {
            "Favorites" => Sort(shown.Where(g => g.IsFavorite)),
            "Recent" => shown.Where(g => g.LastPlayed is not null)
                             .OrderByDescending(g => g.LastPlayed)
                             .Take(20),
            _ => Sort(shown)
        };

        var list = shown.ToList();
        var realCount = list.Count;
        if (realCount > 0)
            list.Insert(0, RandomTile);   // the "pick a game for me" tile comes first
        SyncGames(list);

        StatusText.Text = _view switch
        {
            "Favorites" => $"{realCount} favorites",
            "Recent" => $"{realCount} recent",
            _ => $"{realCount} games"
        };

        var filtered = query.Length > 0 || _sourceFilters.Count > 0 || _categoryFilters.Count > 0 || _statusFilters.Count > 0 ||
                       _smartFilters.Count > 0 || _genreFilters.Count > 0;
        EmptyText.Text = filtered
            ? "No games found."
            : _view switch
            {
                "Favorites" => "No favorites yet. Right-click a game and choose \"Add to favorites\".",
                "Recent" => "Nothing played yet. Games you launch from GameDeck show up here.",
                _ => "No games found. Open Settings (the gear) and choose \"Scan for games\" or \"Add games\"."
            };
        EmptyText.Visibility = realCount == 0 ? Visibility.Visible : Visibility.Collapsed;

        UpdateContinue(_view is not ("Favorites" or "Recent") && !filtered && !_showHidden && !_showAddOns);
    }

    private IOrderedEnumerable<Game> Sort(IEnumerable<Game> games) => _sort switch
    {
        SortMode.Playtime => games.OrderByDescending(g => g.PlaytimeSeconds).ThenBy(ByName, StringComparer.CurrentCultureIgnoreCase),
        SortMode.LastPlayed => games.OrderByDescending(g => g.LastPlayed ?? DateTime.MinValue).ThenBy(ByName, StringComparer.CurrentCultureIgnoreCase),
        SortMode.Source => games.OrderBy(g => g.Source, StringComparer.CurrentCultureIgnoreCase).ThenBy(ByName, StringComparer.CurrentCultureIgnoreCase),
        SortMode.Size => games.OrderByDescending(g => g.SizeBytes ?? -1).ThenBy(ByName, StringComparer.CurrentCultureIgnoreCase),
        SortMode.Rating => games.OrderByDescending(g => g.Rating).ThenBy(ByName, StringComparer.CurrentCultureIgnoreCase),
        _ => games.OrderBy(ByName, StringComparer.CurrentCultureIgnoreCase)
    };

    private static string ByName(Game game) => game.DisplayName;

    private static bool HasTag(Game game, string tag) =>
        game.Tags.Contains(tag, StringComparer.CurrentCultureIgnoreCase);

    /// <summary>
    /// Makes Games match the list with as few changes as possible. Clearing and refilling the collection would throw
    /// every tile away (and its cover) each time you type a letter in the search box.
    /// </summary>
    private void SyncGames(List<Game> target)
    {
        var wanted = new HashSet<Game>(target);

        for (var i = Games.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(Games[i]))
                Games.RemoveAt(i);
        }

        for (var i = 0; i < target.Count; i++)
        {
            if (i < Games.Count && ReferenceEquals(Games[i], target[i])) continue;

            var current = Games.IndexOf(target[i]);
            if (current >= 0)
                Games.Move(current, i);
            else
                Games.Insert(i, target[i]);
        }
    }

    // ---------- covers: only tiles on screen keep their cover in memory ----------

    private void Tile_Loaded(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not Game { IsRandomTile: false } game) return;

        game.CoverWanted = true;
        if (game.Cover is null)
            _ = CoverService.LoadCoverAsync(game);
    }

    private void Tile_Unloaded(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not Game { IsRandomTile: false } game) return;
        if (_continueGames.Contains(game)) return;   // the Continue playing row still shows it

        game.CoverWanted = false;
        game.Cover = null;   // scrolled away (or filtered out): free the image, it reloads from disk when needed
    }

    private Task LoadVisibleCoversAsync() =>
        Task.WhenAll(Games.Where(g => g.CoverWanted && g.Cover is null).Select(CoverService.LoadCoverAsync));

    // ---------- search ----------

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_ready)
            Refresh(reapplyUserData: false);
    }

    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;

        SearchBox.Clear();
        Keyboard.ClearFocus();
    }

    private void ClearSearch_MouseDown(object sender, MouseButtonEventArgs e)
    {
        SearchBox.Clear();
        e.Handled = true;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // F11 opens Big Picture mode from anywhere in the window
        if (e.Key == Key.F11)
        {
            OpenBigPicture();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && FilterPopup.IsOpen)
        {
            FilterPopup.IsOpen = false;
            e.Handled = true;
            return;
        }

        // On a game's page Esc goes back, nothing else applies
        if (DetailsPanel.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                if (DetailsPanel.IsEditingNotes) DetailsPanel.CloseNotesEditor();   // (first out of the note, then the page)
                else CloseDetails();
                e.Handled = true;
            }
            return;
        }

        // Esc on the library: no games selected any more (like a click on an empty spot)
        if (e.Key == Key.Escape && GameList.SelectedItems.Count > 0 && !SearchBox.IsKeyboardFocusWithin)
        {
            GameList.UnselectAll();
            Keyboard.ClearFocus();
            e.Handled = true;
            return;
        }

        // Ctrl+F jumps to the search box
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (_view is "Stats" or "Media")
                AllTab.IsChecked = true;

            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
    }

    private void ViewTab_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready || sender is not RadioButton { Tag: string view }) return;

        _view = view;
        Refresh();
    }

    // ---------- sort and filters ----------

    private void UpdateFilterButtons()
    {
        // the icon turns purple while a launcher / category filter or "show hidden" is on
        var active = HasActiveFilters;
        FilterButton.Foreground = active ? ThemeService.Accent : ThemeService.TextPrimary;
        UpdateFilterChips();
    }

    private void UpdateTileSizeButton()
    {
        if (TileSlider is null) return;

        TileSlider.Value = SettingsService.StepIndex(SettingsService.TileScales, TileScale);
        TileSlider.ToolTip = $"Tile size: {FormatScale(TileScale)}×";
    }

    private void TileSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready) return;   // ignore the slider's own start-up values

        TileScale = SettingsService.StepAt(SettingsService.TileScales, e.NewValue);
    }

    private static string FormatScale(double scale) => scale.ToString("0.##", CultureInfo.InvariantCulture);

    private static MenuItem MenuEntry(string header, bool isChecked, Action onClick, bool enabled = true)
    {
        // a TextBlock header, so a "_" in a name (a category called "Co_op") isn't swallowed as a keyboard shortcut marker
        var item = new MenuItem { Header = new TextBlock { Text = header }, IsChecked = isChecked, IsEnabled = enabled };
        item.Click += (_, _) => onClick();
        return item;
    }

    private bool HasActiveFilters => _sourceFilters.Count > 0 || _categoryFilters.Count > 0 || _statusFilters.Count > 0 ||
                                     _smartFilters.Count > 0 || _genreFilters.Count > 0 || _showHidden || _showAddOns;

    /// <summary>The filter icon: opens the Library Filters panel. (While it's open the icon can't be clicked, so clicking it closes the panel.)</summary>
    private void FilterButton_Click(object sender, RoutedEventArgs e)
    {
        BuildFilterPanel();

        // the panel is wider than the icon: line up its right edge with the icon
        FilterPopup.HorizontalOffset = FilterButton.ActualWidth - (double)FindResource("FilterPanelWidth") - 14;
        FilterPopup.IsOpen = true;
    }

    // ---------- filter chips (in the search box) ----------

    /// <summary>Games added with "Add games" have the source "Manual"; the filters call them "Other".</summary>
    private const string ManualSource = "Manual";

    private static string LauncherName(string source) => Launchers.DisplayName(source);

    private void UpdateFilterChips()
    {
        FilterChips.Children.Clear();

        foreach (var source in _sourceFilters.OrderBy(s => s == ManualSource).ThenBy(s => s, StringComparer.CurrentCultureIgnoreCase).ToList())
            AddFilterChip(LauncherName(source), () => _sourceFilters.Remove(source));

        foreach (var category in _categoryFilters.OrderBy(c => c, StringComparer.CurrentCultureIgnoreCase).ToList())
            AddFilterChip(category, () => _categoryFilters.Remove(category));

        foreach (var status in _statusFilters.OrderBy(s => s).ToList())
            AddFilterChip(status.Label(), () => _statusFilters.Remove(status));

        foreach (var smart in _smartFilters.OrderBy(s => s).ToList())
            AddFilterChip(smart.Label(), () => _smartFilters.Remove(smart));

        foreach (var genre in _genreFilters.OrderBy(g => g, StringComparer.CurrentCultureIgnoreCase).ToList())
            AddFilterChip(genre, () => _genreFilters.Remove(genre));

        if (_showHidden)
            AddFilterChip("Hidden games", () => _showHidden = false);
        if (_showAddOns)
            AddFilterChip("DLC and soundtracks", () => _showAddOns = false);

        var any = FilterChips.Children.Count > 0;
        FilterChips.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        ClearAllFiltersButton.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AddFilterChip(string text, Action remove)
    {
        var close = new TextBlock
        {
            Text = "✕",
            Foreground = Brushes.White,
            FontSize = 11,
            Margin = new Thickness(7, 1, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand,
            ToolTip = "Remove this filter"
        };
        close.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            remove();
            FiltersChanged();
        };

        var chip = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 3, 7, 3),
            Margin = new Thickness(0, 0, 6, 6),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    new TextBlock { Text = text, Foreground = Brushes.White, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 200 },
                    close
                }
            }
        };
        chip.SetResourceReference(Border.BackgroundProperty, "Accent");   // (follows a change of the accent color)
        FilterChips.Children.Add(chip);
    }

    /// <summary>After a filter was changed from outside the panel (a chip's x): refresh the list, and the panel if it's open.</summary>
    private void FiltersChanged()
    {
        if (FilterPopup.IsOpen)
            BuildFilterPanel();

        Refresh();
    }

    /// <summary>The x next to the search box: every launcher, every category, hidden games not shown. The sort order stays.</summary>
    private void ClearAllFilters_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        ClearFilters();
    }

    /// <summary>"Clear all" in the filter panel: the same as the x next to the search box.</summary>
    private void FilterClearButton_Click(object sender, RoutedEventArgs e) => ClearFilters();

    private void ClearFilters()
    {
        _sourceFilters.Clear();
        _categoryFilters.Clear();
        _statusFilters.Clear();
        _smartFilters.Clear();
        _genreFilters.Clear();
        _showHidden = false;
        _showAddOns = false;
        FiltersChanged();
    }

    // ---------- the filter panel: its sections down the left, the chosen section's filters on the right ----------

    private enum FilterSection { Sort, Launcher, Category, Genre, Status, Smart, Show }

    /// <summary>The section shown when the panel opens: the one used last (while GameDeck runs).</summary>
    private FilterSection _filterSection = FilterSection.Launcher;

    private static readonly (string Text, SortMode Mode)[] SortChoices =
    [
        ("Name (A–Z)", SortMode.Name), ("Most played", SortMode.Playtime), ("Recently played", SortMode.LastPlayed),
        ("Launcher", SortMode.Source), ("Largest first", SortMode.Size), ("Highest rated", SortMode.Rating)
    ];

    /// <summary>Fills the panel with what exists right now (launchers, categories, genres...), ticked as currently chosen.</summary>
    private void BuildFilterPanel()
    {
        // (hidden, not collapsed: the title row keeps its height)
        FilterClearButton.Visibility = HasActiveFilters ? Visibility.Visible : Visibility.Hidden;

        FilterSections.Children.Clear();
        foreach (var (section, name, badge, isCount) in new[]
                 {
                     (FilterSection.Sort, "Sort by", SortChoices.First(s => s.Mode == _sort).Text, false),
                     (FilterSection.Launcher, "Launcher", Count(_sourceFilters.Count), true),
                     (FilterSection.Category, "Category", Count(_categoryFilters.Count), true),
                     (FilterSection.Genre, "Genre", Count(_genreFilters.Count), true),
                     (FilterSection.Status, "Status", Count(_statusFilters.Count), true),
                     (FilterSection.Smart, "Smart filters", Count(_smartFilters.Count), true),
                     (FilterSection.Show, "Show", Count((_showHidden ? 1 : 0) + (_showAddOns ? 1 : 0)), true)
                 })
        {
            var chosen = section;
            var nav = new RadioButton
            {
                Style = (Style)FindResource("FilterNavItem"),
                Content = SectionLabel(name, badge, isCount),
                IsChecked = section == _filterSection
            };
            System.Windows.Automation.AutomationProperties.SetName(nav, name);
            nav.Checked += (_, _) =>   // (attached after IsChecked was set: building the panel doesn't count)
            {
                _filterSection = chosen;
                BuildFilterOptions();
                FilterOptionsScroll.ScrollToTop();
            };
            FilterSections.Children.Add(nav);
        }

        BuildFilterOptions();

        static string Count(int n) => n > 0 ? n.ToString(CultureInfo.CurrentCulture) : "";
    }

    /// <summary>A section's name, and on the right how many of its filters are on (an accent dot with the number) or the sort order.</summary>
    private static UIElement SectionLabel(string name, string badge, bool isCount)
    {
        var row = new DockPanel { LastChildFill = true };

        if (badge.Length > 0)
        {
            FrameworkElement right;
            if (isCount)
            {
                var pill = new Border
                {
                    CornerRadius = new CornerRadius(9), MinWidth = 18, Height = 18, Padding = new Thickness(5, 0, 5, 0),
                    Child = new TextBlock
                    {
                        Text = badge, Foreground = Brushes.White, FontSize = 11, FontWeight = FontWeights.SemiBold,
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                    }
                };
                pill.SetResourceReference(Border.BackgroundProperty, "Accent");
                right = pill;
            }
            else
            {
                right = new TextBlock { Text = badge, FontSize = 12, FontWeight = FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 78 };
                right.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
            }

            right.VerticalAlignment = VerticalAlignment.Center;
            right.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(right, Dock.Right);
            row.Children.Add(right);
        }

        row.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        return row;
    }

    /// <summary>The chosen section's filters, two per row (a note instead when it has none yet).</summary>
    private void BuildFilterOptions()
    {
        FilterOptions.Children.Clear();
        FilterNote.Visibility = Visibility.Collapsed;

        switch (_filterSection)
        {
            case FilterSection.Sort:
                foreach (var (text, mode) in SortChoices)
                {
                    var chosen = mode;
                    AddFilterOption(text, _sort == mode, on =>
                    {
                        if (!on) return;
                        _sort = chosen;
                        SettingsService.SortMode = chosen;
                    }, radio: true);
                }
                break;

            case FilterSection.Launcher:
                // pick any number: games from any ticked launcher are shown ("Other", the games added by hand, is always offered, last)
                var offerOther = !SettingsService.HiddenLaunchers.Contains(ManualSource);   // (unless they're turned off in Settings)
                foreach (var source in _library.Games.Select(g => g.Source).Concat(offerOther ? [ManualSource] : []).Distinct()
                             .OrderBy(Launchers.Order).ThenBy(s => s, StringComparer.CurrentCultureIgnoreCase))
                {
                    var chosen = source;
                    var games = _library.Games.Count(g => g.Source == chosen && !g.IsAddOn && (_showHidden || !g.IsHidden));
                    AddFilterOption(LauncherName(chosen), _sourceFilters.Contains(chosen), on => SetIn(_sourceFilters, chosen, on),
                        icon: chosen == ManualSource ? null : LauncherRows.Icon(chosen, 16), count: games);
                }
                FilterNote.Text = "To leave a launcher out of GameDeck altogether, turn it off in Settings › Library › Launchers.";
                FilterNote.Visibility = Visibility.Visible;
                break;

            case FilterSection.Category:
                var categories = AllCategories();
                if (categories.Count == 0)
                    ShowFilterNote("None yet. Right-click a game, then Categories › New category…");
                foreach (var category in categories)
                {
                    var chosen = category;
                    AddFilterOption(chosen, _categoryFilters.Contains(chosen), on => SetIn(_categoryFilters, chosen, on));
                }
                break;

            case FilterSection.Genre:
                // (from the Steam store or GOG, see GameInfoService)
                var genres = _library.Games.SelectMany(g => g.Genres).Distinct(StringComparer.CurrentCultureIgnoreCase)
                    .OrderBy(g => g, StringComparer.CurrentCultureIgnoreCase).ToList();
                if (genres.Count == 0)
                    ShowFilterNote(SettingsService.OnlineCovers
                        ? "None yet. Games get their genres from the Steam store in the background (games that aren't on Steam get none)."
                        : "Games get their genres from the Steam store while \"Download cover art from the internet\" is on.");
                foreach (var genre in genres)
                {
                    var chosen = genre;
                    AddFilterOption(chosen, _genreFilters.Contains(chosen), on => SetIn(_genreFilters, chosen, on));
                }
                break;

            case FilterSection.Status:
                foreach (var status in Enum.GetValues<GameStatus>().Where(s => s != GameStatus.None))
                {
                    var chosen = status;
                    AddFilterOption(chosen.Label(), _statusFilters.Contains(chosen), on => SetIn(_statusFilters, chosen, on));
                }
                break;

            case FilterSection.Smart:
                // Never played, Played under 1 hour, Recently added
                foreach (var smart in Enum.GetValues<SmartFilter>())
                {
                    var chosen = smart;
                    AddFilterOption(chosen.Label(), _smartFilters.Contains(chosen), on => SetIn(_smartFilters, chosen, on));
                }
                break;

            case FilterSection.Show:
                AddFilterOption("Hidden games", _showHidden, on => _showHidden = on);
                // Steam DLC and soundtracks installed as apps of their own (only offered when there are some)
                if (_showAddOns || _library.Games.Any(g => g.IsAddOn))
                    AddFilterOption("DLC and soundtracks", _showAddOns, on => _showAddOns = on);
                break;
        }
    }

    private static void SetIn<T>(HashSet<T> set, T value, bool on)
    {
        if (on) set.Add(value); else set.Remove(value);
    }

    private void ShowFilterNote(string text)
    {
        FilterNote.Text = text;
        FilterNote.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// One filter: its name (after the launcher's icon, before how many games it has, when given) and a tick. A change applies at
    /// once: the list behind the panel and the counts in the panel follow.
    /// </summary>
    private void AddFilterOption(string text, bool isOn, Action<bool> changed, bool radio = false, UIElement? icon = null, int? count = null)
    {
        var content = new DockPanel();
        if (icon is not null)
        {
            ((FrameworkElement)icon).Margin = new Thickness(0, 0, 8, 0);
            content.Children.Add(icon);
        }
        if (count is { } n)
        {
            var number = new TextBlock { Text = n.ToString(CultureInfo.CurrentCulture), FontSize = 12, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            number.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
            DockPanel.SetDock(number, Dock.Right);
            content.Children.Add(number);
        }
        // a TextBlock, so a "_" in a name (a category called "Co_op") isn't swallowed as a shortcut marker
        content.Children.Add(new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, ToolTip = text });

        System.Windows.Controls.Primitives.ToggleButton option = radio
            ? new RadioButton { GroupName = "LibrarySort", Tag = "radio" }
            : new CheckBox();
        option.Style = (Style)FindResource("FilterOption");
        option.Content = content;
        option.IsChecked = isOn;
        System.Windows.Automation.AutomationProperties.SetName(option, text);

        // Checked / Unchecked (not Click) so the keyboard and screen readers work too; attached after IsChecked was set
        option.Checked += (_, _) => Apply(true);
        option.Unchecked += (_, _) => Apply(false);
        FilterOptions.Children.Add(option);

        void Apply(bool on)
        {
            changed(on);
            Refresh();
            // the counts in the section list and "Clear all" follow (after this click is over: the panel is rebuilt)
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (FilterPopup.IsOpen) BuildFilterPanel();
            }));
        }
    }
}
