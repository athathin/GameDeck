using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using GameDeck.Models;
using GameDeck.Services;

namespace GameDeck.Views;

/// <summary>
/// The page that opens when you click a game: cover, name, a Play button and the game's stats.
/// The main window starts the game (PlayRequested) and closes the page (BackRequested).
/// </summary>
public partial class GameDetailsView : UserControl
{
    public event EventHandler? BackRequested;
    public event EventHandler<Game>? PlayRequested;

    /// <summary>A screenshot was clicked: all of the game's screenshots, and the index of the one.</summary>
    public event EventHandler<(IReadOnlyList<string> Files, int Index)>? ScreenshotRequested;

    /// <summary>The screenshots shown now (the controller screen opens them full size).</summary>
    public IReadOnlyList<string> Shots { get; private set; } = [];

    /// <summary>The screenshots are found a moment after the page opens (the pictures are read in the background).</summary>
    public event EventHandler? ShotsChanged;

    public GameDetailsView()
    {
        InitializeComponent();

        // Until a game is opened, don't inherit the main window as DataContext: the bindings below
        // would look for Game properties on MainWindow and report "property not found".
        DataContext = null;

        // changed while the page is open (on the phone, in "Edit…", in Big Picture): the page follows
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is Game before) before.PropertyChanged -= Game_PropertyChanged;
            if (e.NewValue is Game now) now.PropertyChanged += Game_PropertyChanged;
        };

        // the shade over the background is in the page's color: made again when the theme changes (only while on screen)
        MakeBackdropShade();
        Loaded += (_, _) =>
        {
            MakeBackdropShade();
            ThemeService.Changed -= MakeBackdropShade;   // (Loaded can come twice in a row)
            ThemeService.Changed += MakeBackdropShade;
        };
        Unloaded += (_, _) => ThemeService.Changed -= MakeBackdropShade;
    }

    /// <summary>
    /// The room around the page itself (the text, buttons and scroll bar), inside this view. The game's picture fills the whole
    /// view, margin included: placed over a whole window (or screen) with the window's margin here, the picture reaches edge to
    /// edge, like GOG Galaxy.
    /// </summary>
    public Thickness PageMargin
    {
        get => PageScroll.Margin;
        set => PageScroll.Margin = value;
    }

    /// <summary>Shows one game. The playtime and last-played text keep updating by themselves (they bind to the game).</summary>
    public void Show(Game game, int rank, int playedCount, IReadOnlyList<SessionRow> sessions, GameHistory? history,
                     IReadOnlyList<Game> addOns)
    {
        AddOnsText.Text = addOns.Count == 0 ? ""
            : "DLC and soundtracks: " + string.Join(", ", addOns.Select(a => a.HasSize ? $"{a.DisplayName} ({a.SizeText})" : a.DisplayName));
        AddOnsText.Visibility = addOns.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        DataContext = game;

        SessionsList.ItemsSource = sessions;
        SessionsPanel.Visibility = sessions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        // the play history (twenty weeks of little squares, each with its own tooltip) is drawn just after the page shows, so
        // the page comes up first
        HistoryGrid.Children.Clear();
        HistoryPanel.Visibility = Visibility.Visible;   // (always: an empty history when GameDeck has no sessions of it)
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            if (ReferenceEquals(DataContext, game))
                ShowHistory(history);
        });

        RankText.Text = game.PlaytimeSeconds > 0 ? $"#{rank} of {playedCount}" : "-";
        ShowRating(game);
        ShowFavorite(game);

        ShowLeftOff(game);

        CloseNotesEditor();   // (and shows this game's note)

        Shots = [];   // (the last game's pictures must not stay while this game's are being found)
        ShotsWrap.Children.Clear();
        ShotsHint.Visibility = Visibility.Visible;
        LoadShots(game);

        CategoriesText.Text = game.Tags.Count > 0 ? "Categories: " + string.Join(", ", game.Tags) : "";
        CategoriesText.Visibility = game.Tags.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        GenresText.Text = game.Genres.Count > 0 ? "Genres: " + string.Join(", ", game.Genres) : "";
        GenresText.Visibility = game.Genres.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        ShowAbout(game);
        ShowBackdrop(game);

        UpdateLayoutMode();
        PageScroll.ScrollToTop();
    }

    // ---- the background art at the top ----

    /// <summary>
    /// The game's wide background art behind the page (see the XAML): the picture and its two blurred versions, made in the
    /// background, fading in once ready.
    /// </summary>
    private async void ShowBackdrop(Game game)
    {
        BackdropFrame.BeginAnimation(OpacityProperty, null);
        BackdropFrame.Opacity = 0;
        BackdropImage.Source = BackdropBlurred.Source = BackdropColors.Source = null;
        UpdateBackdropBlend(0);   // (the page opens at its top)

        var image = await BackgroundService.LoadAsync(game);
        if (image is not BitmapSource picture || !ReferenceEquals(DataContext, game)) return;   // (none, or another game's page meanwhile)

        BitmapSource? blurred, colors;
        try
        {
            (blurred, colors) = await Task.Run(() => (MakeBlurred(picture, 480, 10, 1.3), MakeBlurred(picture, 240, 22, 2.0)));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return;   // (an async void must not throw: the page simply has no background)
        }
        if (!ReferenceEquals(DataContext, game)) return;

        BackdropImage.Source = picture;
        BackdropBlurred.Source = blurred;
        BackdropColors.Source = colors;
        // (the fade redraws the whole page each step: 20 steps a second instead of 60 look the same here and cost a third)
        var fade = new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(300));
        System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(fade, 20);
        BackdropFrame.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>How far (pixels) the page scrolls before the sharp picture is all blurry, and before that is only colors.</summary>
    private const double BackdropBlurDistance = 400;
    private const double BackdropColorsDistance = 1000;

    /// <summary>
    /// The picture stays put while the page scrolls over it: sharp at the top, then blurry, then only its colors (and back
    /// again on the way up). A cross-fade of the three versions: cheap, nothing is redrawn but the fade.
    /// </summary>
    private void UpdateBackdropBlend(double offset)
    {
        // (by how far the page has scrolled, whatever its length: a page that scrolls only a little blurs only a little, it
        // doesn't rush through all of it in a few pixels)
        var toBlur = Math.Clamp(offset / BackdropBlurDistance, 0, 1);
        var toColors = Math.Clamp((offset - BackdropBlurDistance) / (BackdropColorsDistance - BackdropBlurDistance), 0, 1);

        BackdropImage.Opacity = 1 - toBlur;
        BackdropBlurred.Opacity = 1 - toColors;

        // only the versions that can be seen are drawn: one that is faded out, or fully covered by the one above it, is not
        // (at the top of the page that leaves just the sharp picture)
        BackdropImage.Visibility = toBlur < 1 ? Visibility.Visible : Visibility.Hidden;
        BackdropBlurred.Visibility = toBlur > 0 && toColors < 1 ? Visibility.Visible : Visibility.Hidden;
        BackdropColors.Visibility = toColors > 0 ? Visibility.Visible : Visibility.Hidden;
    }

    /// <summary>
    /// A smaller, blurred copy of the picture (<paramref name="width"/> pixels wide; shown stretched, it is a strong blur),
    /// its colors made <paramref name="saturation"/> times as strong (blurring mixes them towards gray): made once, by the
    /// processor, instead of a blur effect the graphics card would run on the whole page.
    /// </summary>
    internal static BitmapSource MakeBlurred(BitmapSource picture, int width, int radius, double saturation)
    {
        var height = Math.Max(1, (int)Math.Round(width * (double)picture.PixelHeight / picture.PixelWidth));
        var small = new FormatConvertedBitmap(
            new TransformedBitmap(picture, new ScaleTransform((double)width / picture.PixelWidth, (double)height / picture.PixelHeight)),
            PixelFormats.Bgr32, null, 0);

        width = small.PixelWidth;   // (the scaling may round)
        height = small.PixelHeight;
        var pixels = new int[width * height];
        small.CopyPixels(pixels, width * 4, 0);

        for (var pass = 0; pass < 3; pass++)   // (three box blurs in a row look like a soft, even blur)
        {
            BoxBlur(pixels, width, height, radius, horizontal: true);
            BoxBlur(pixels, width, height, radius, horizontal: false);
        }

        for (var i = 0; i < pixels.Length; i++)
        {
            var p = pixels[i];
            double b = p & 0xFF, g = (p >> 8) & 0xFF, r = (p >> 16) & 0xFF;
            var gray = 0.299 * r + 0.587 * g + 0.114 * b;
            int Push(double c) => (int)Math.Clamp(gray + (c - gray) * saturation, 0, 255);
            pixels[i] = unchecked((int)0xFF000000) | (Push(r) << 16) | (Push(g) << 8) | Push(b);
        }

        var result = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4);
        result.Freeze();
        return result;
    }

    /// <summary>
    /// One box blur along the rows or the columns (a running sum: as quick for a wide blur as a narrow one); the edge pixels
    /// repeat past the edge, so there is no dark rim.
    /// </summary>
    private static void BoxBlur(int[] pixels, int width, int height, int radius, bool horizontal)
    {
        var lines = horizontal ? height : width;
        var length = horizontal ? width : height;
        var line = new int[length];
        var size = 2 * radius + 1;

        var half = size / 2;   // (sums rounded, not cut off: cutting off darkens a little with every pass and leaves faint stripes)
        var step = horizontal ? 1 : width;   // from one pixel of a line to the next

        for (var l = 0; l < lines; l++)
        {
            var start = horizontal ? l * width : l;
            for (var i = 0; i < length; i++) line[i] = pixels[start + i * step];

            int b = 0, g = 0, r = 0;
            for (var k = -radius; k <= radius; k++)
            {
                var p = line[Math.Clamp(k, 0, length - 1)];
                b += p & 0xFF; g += (p >> 8) & 0xFF; r += (p >> 16) & 0xFF;
            }

            for (var i = 0; i < length; i++)
            {
                pixels[start + i * step] = unchecked((int)0xFF000000) | ((r + half) / size << 16) | ((g + half) / size << 8) | ((b + half) / size);

                // (the window moves one pixel on)
                int add = line[Math.Min(i + radius + 1, length - 1)], drop = line[Math.Max(i - radius, 0)];
                b += (add & 0xFF) - (drop & 0xFF);
                g += ((add >> 8) & 0xFF) - ((drop >> 8) & 0xFF);
                r += ((add >> 16) & 0xFF) - ((drop >> 16) & 0xFF);
            }
        }
    }

    /// <summary>
    /// The shade over the picture, in the page's own color: thin at the top (the picture shows), thicker further down and at
    /// the sides, so the text on it stays easy to read. Made again when the theme changes.
    /// </summary>
    private void MakeBackdropShade()
    {
        var page = ThemeService.AppBg.Color;
        Color With(double alpha) => Color.FromArgb((byte)(alpha * 255), page.R, page.G, page.B);

        var down = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        down.GradientStops.Add(new GradientStop(With(0.70), 0));
        down.GradientStops.Add(new GradientStop(With(0.76), 0.45));
        down.GradientStops.Add(new GradientStop(With(0.80), 1));
        down.Freeze();

        var sides = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        sides.GradientStops.Add(new GradientStop(With(0.6), 0));
        sides.GradientStops.Add(new GradientStop(With(0), 0.2));
        sides.GradientStops.Add(new GradientStop(With(0), 0.8));
        sides.GradientStops.Add(new GradientStop(With(0.6), 1));
        sides.Freeze();

        BackdropShadeDown.Fill = down;
        BackdropShadeSides.Fill = sides;
    }

    // ---- about the game: from the Steam store or GOG ----

    /// <summary>
    /// The store's description, then small cards with the developer, publisher, release date and Metacritic score. A game
    /// neither store has says so; nothing is shown while its details may still come.
    /// </summary>
    private void ShowAbout(Game game)
    {
        AboutFacts.Children.Clear();

        if (game.Info is not { } info)
        {
            AboutPanel.Visibility = game.NoStoreInfo ? Visibility.Visible : Visibility.Collapsed;
            AboutText.Text = IgdbService.Configured
                ? "No details for this game: none of the stores GameDeck asks (Steam, GOG, Epic, Microsoft) or IGDB has it."
                : "No store details for this game: none of the stores GameDeck asks (Steam, GOG, Epic, Microsoft) has it. " +
                  "IGDB knows more games: add your own keys in Settings › Library.";
            AboutSource.Visibility = Visibility.Collapsed;
            return;
        }

        AboutPanel.Visibility = Visibility.Visible;
        AboutText.Text = info.Description ?? "";
        AboutText.Visibility = info.Description is null ? Visibility.Collapsed : Visibility.Visible;

        void Fact(string value, string label)
        {
            var valueText = new TextBlock { Text = value, FontSize = 15, FontWeight = FontWeights.SemiBold, MaxWidth = 320, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = value };
            var labelText = new TextBlock { Text = label, FontSize = 12, Margin = new Thickness(0, 2, 0, 0) };
            valueText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
            labelText.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
            var card = new Border
            {
                CornerRadius = new CornerRadius(8), Padding = new Thickness(16, 10, 16, 10), Margin = new Thickness(0, 0, 10, 10),
                Child = new StackPanel { Children = { valueText, labelText } }
            };
            card.SetResourceReference(Border.BackgroundProperty, "PanelBg");
            AboutFacts.Children.Add(card);
        }

        if (info.Developers.Count > 0) Fact(string.Join(", ", info.Developers), info.Developers.Count == 1 ? "developer" : "developers");
        if (info.Publishers.Count > 0 && !info.Publishers.SequenceEqual(info.Developers, StringComparer.OrdinalIgnoreCase))
            Fact(string.Join(", ", info.Publishers), info.Publishers.Count == 1 ? "publisher" : "publishers");
        if (info.Released is { } released) Fact(released, "released");
        if (info.Metacritic is { } score) Fact(score.ToString(), "Metacritic");

        AboutFacts.Visibility = AboutFacts.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AboutSource.Text = info.Source switch
        {
            "GOG" => "From GOG",
            "Microsoft" => "From the Microsoft Store",
            "Epic" => "From the Epic Games Store",
            "EpicLauncher" => "From the Epic Games Launcher",
            "IGDB" => "From IGDB",
            _ => "From the Steam store"
        } + (info.FilledFromIgdb ? " and IGDB" : "");
        AboutSource.Visibility = Visibility.Visible;
    }

    private void Game_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender is not Game game) return;

        switch (e.PropertyName)
        {
            case nameof(Game.Notes): ShowNotes(game); break;
            case nameof(Game.Rating): ShowRating(game); break;
            case nameof(Game.IsFavorite): ShowFavorite(game); break;
            case nameof(Game.LeftOff) or nameof(Game.LeftOffUtc): ShowLeftOff(game); break;
        }
    }

    // ---- favorite: a heart next to Play ----

    /// <summary>The heart was clicked: the game becomes a favorite, or stops being one.</summary>
    public event EventHandler<Game>? FavoriteRequested;

    private void ShowFavorite(Game game)
    {
        if (!ReferenceEquals(DataContext, game)) return;

        FavoriteGlyph.Text = game.IsFavorite ? "\uEB52" : "\uEB51";
        FavoriteGlyph.SetResourceReference(TextBlock.ForegroundProperty, game.IsFavorite ? "Accent" : "TextMuted");
        FavoriteLabel.Text = game.IsFavorite ? "In favorites" : "Add to favorites";
        FavoriteButton.ToolTip = game.IsFavorite ? "Remove from favorites" : null;
    }

    private void Favorite_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is Game game)
            FavoriteRequested?.Invoke(this, game);
    }

    // ---- the notes: shown, and (desktop) written right on the page ----

    /// <summary>The note was saved on the page (empty: removed).</summary>
    public event EventHandler<(Game Game, string Notes)>? NotesRequested;

    /// <summary>The note can be added and edited here (the desktop window's page).</summary>
    public bool CanEditNotes { get; set; }

    public bool IsEditingNotes => NotesEditor.Visibility == Visibility.Visible;

    private void ShowNotes(Game game)
    {
        if (!ReferenceEquals(DataContext, game)) return;

        NotesText.Text = game.Notes ?? "";
        NotesText.Visibility = game.HasNotes && !IsEditingNotes ? Visibility.Visible : Visibility.Collapsed;
        EditNotesButton.Content = game.HasNotes ? "✎  Edit" : "＋  Add a note…";
        EditNotesButton.Visibility = CanEditNotes && !IsEditingNotes ? Visibility.Visible : Visibility.Collapsed;
        NotesPanel.Visibility = CanEditNotes || game.HasNotes ? Visibility.Visible : Visibility.Collapsed;
    }

    private void EditNotes_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not Game game) return;

        NotesBox.Text = game.Notes ?? "";
        NotesEditor.Visibility = Visibility.Visible;
        ShowNotes(game);
        NotesBox.CaretIndex = NotesBox.Text.Length;
        NotesBox.Focus();
    }

    private void SaveNotes_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not Game game) return;

        var notes = NotesBox.Text;
        CloseNotesEditor();
        NotesRequested?.Invoke(this, (game, notes));   // (the page follows the game's new note)
    }

    private void CancelNotes_Click(object sender, RoutedEventArgs e) => CloseNotesEditor();

    /// <summary>Stops writing without saving (Cancel, Esc, another game's page).</summary>
    public void CloseNotesEditor()
    {
        NotesEditor.Visibility = Visibility.Collapsed;
        if (DataContext is Game game) ShowNotes(game);
    }

    // ---- the rating: five stars to click ----

    /// <summary>A star was clicked: the game's new rating (0 = clicking the current rating again takes it away).</summary>
    public event EventHandler<(Game Game, int Rating)>? RatingRequested;

    /// <summary>The game's rating as five stars (gold up to the rating); clicking one rates the game, the same one again clears it.</summary>
    public void ShowRating(Game game)
    {
        if (!ReferenceEquals(DataContext, game)) return;

        RatingStars.Children.Clear();
        for (var i = 1; i <= 5; i++)
        {
            var star = i;
            var filled = star <= game.Rating;

            var text = new TextBlock
            {
                Text = filled ? "★" : "☆", FontSize = 22, Margin = new Thickness(2, 0, 2, 0), Cursor = System.Windows.Input.Cursors.Hand,
                Background = Brushes.Transparent,
                ToolTip = star == game.Rating ? "Click again to remove the rating" : $"Rate it {star} star{(star == 1 ? "" : "s")}"
            };
            if (filled) text.Foreground = GameSettingsDialog.StarBrush;
            else text.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
            text.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                RatingRequested?.Invoke(this, (game, game.Rating == star ? 0 : star));
                ShowRating(game);
            };

            RatingStars.Children.Add(text);
        }
    }

    // ---- layout: one column, or two on a wide screen ----

    /// <summary>From this width on, the play history and the sessions get a column of their own on the right.</summary>
    private const double WideWidth = 1240;
    private const double WideMaxWidth = 1640;

    /// <summary>The page in the middle of its space (Big Picture) instead of on the left (the desktop window).</summary>
    public bool Centered
    {
        get => PageRoot.HorizontalAlignment == HorizontalAlignment.Center;
        set => PageRoot.HorizontalAlignment = value ? HorizontalAlignment.Center : HorizontalAlignment.Left;
    }

    /// <summary>
    /// The visible width changed (window resized, scroll bar shown or hidden). Not SizeChanged: when that fires, ViewportWidth
    /// still holds the old width, so the page kept the layout of the window's previous size. (Only this scroller's own changes:
    /// the event also bubbles up from lists inside the page.)
    /// </summary>
    private void PageScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, PageScroll)) return;

        if (e.ViewportWidthChange != 0)
            UpdateLayoutMode();

        if (e.VerticalChange != 0 || e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0)   // (scrolled, or the page's length changed)
            UpdateBackdropBlend(e.VerticalOffset);
    }

    /// <summary>
    /// Wide: the cover, the name and Play, then two columns from the same row on: the game's info and screenshots, and the play
    /// history and sessions (always there: an empty history rather than an empty half of the screen). Otherwise everything in
    /// one column under the name.
    /// </summary>
    private void UpdateLayoutMode()
    {
        var space = PageScroll.ViewportWidth > 0 ? PageScroll.ViewportWidth : PageScroll.ActualWidth;
        var wide = space >= WideWidth;

        // (the page's width is set when wide: sized by its content, the two columns wouldn't share it evenly)
        var room = PageRoot.Margin.Left + PageRoot.Margin.Right;
        PageRoot.MaxWidth = wide ? WideMaxWidth : 900;
        PageRoot.Width = wide ? Math.Min(space - room, WideMaxWidth) : double.NaN;

        GapColumn.Width = new GridLength(wide ? 48 : 0);
        SideColumn.Width = wide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);

        Grid.SetColumn(SidePanel, wide ? 2 : 0);
        Grid.SetRow(SidePanel, wide ? 1 : 2);
        // (wide: "Play history" level with "Your stats", which has 30 above it; the history's own room above it is 22)
        SidePanel.Margin = new Thickness(0, wide ? 30 - 22 : 0, 0, 0);
    }

    // ---- scrolling with a controller (Big Picture) ----

    /// <summary>The page's scroller (Big Picture scrolls it with the controller).</summary>
    public ScrollViewer Scroller => PageScroll;

    /// <summary>True when "Add screenshots" is fully on screen (going up from it selects Play again only then).</summary>
    public bool AddShotsInView
    {
        get
        {
            if (!AddShotsButton.IsVisible) return false;

            var top = AddShotsButton.TransformToAncestor(PageScroll).Transform(new Point(0, 0)).Y;
            return top >= 0 && top + AddShotsButton.ActualHeight <= PageScroll.ViewportHeight;
        }
    }

    /// <summary>Back to the top of the page (Play selected again).</summary>
    public void ScrollToTop() => PageScroll.ScrollToTop();

    /// <summary>"Where you left off" (shown again after it was written in Big Picture while the page is open).</summary>
    public void ShowLeftOff(Game game)
    {
        if (!ReferenceEquals(DataContext, game)) return;

        LeftOffPanel.Visibility = game.HasLeftOff ? Visibility.Visible : Visibility.Collapsed;
        LeftOffText.Text = game.LeftOff ?? "";
        LeftOffHeader.Text = game.LeftOffUtc is { } when
            ? "WHERE YOU LEFT OFF  ·  " + when.ToLocalTime().ToString("d MMM yyyy").ToUpperInvariant()
            : "WHERE YOU LEFT OFF";
    }

    // ---- play history ----

    private const double DayCell = 14;
    private const double DayGap = 3;

    /// <summary>A line of numbers, then a square per day (a column per week, Monday at the top), darker the more was played.</summary>
    private void ShowHistory(GameHistory? history)
    {
        HistoryGrid.Children.Clear();
        HistoryGrid.ColumnDefinitions.Clear();
        HistoryGrid.RowDefinitions.Clear();

        // never played through GameDeck: the same twenty weeks, empty, with a word on why (rather than nothing at all)
        history ??= SessionLog.EmptyHistory();
        HistoryPanel.Visibility = Visibility.Visible;

        var sessions = history.Sessions == 1 ? "1 session" : $"{history.Sessions} sessions";
        var days = history.DaysPlayed == 1 ? "1 day" : $"{history.DaysPlayed} days";
        HistorySummary.Text = history.Sessions switch
        {
            0 => "No sessions recorded yet: GameDeck notes each one from the next time you play.",
            1 => $"{sessions}  ·  {Game.FormatPlaytime(history.LongestSeconds)}",
            _ => $"{sessions} on {days}  ·  average {Game.FormatPlaytime(history.AverageSeconds)}  ·  longest {Game.FormatPlaytime(history.LongestSeconds)}"
        };

        var weeks = history.Days.Count / 7;
        for (var w = 0; w < weeks; w++)
            HistoryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(DayCell + DayGap) });
        for (var d = 0; d < 7; d++)
            HistoryGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(DayCell + DayGap) });

        var today = DateOnly.FromDateTime(DateTime.Now);
        var most = Math.Max(1, history.Days.Max(d => d.Seconds));
        for (var i = 0; i < history.Days.Count; i++)
        {
            var (day, seconds) = history.Days[i];
            if (day > today) continue;   // (the rest of this week)

            var cell = new Border
            {
                Width = DayCell, Height = DayCell, CornerRadius = new CornerRadius(3),
                Opacity = seconds > 0 ? 0.35 + 0.65 * seconds / most : 1,
                ToolTip = $"{day:ddd d MMM yyyy}: {(seconds > 0 ? Game.FormatPlaytime(seconds) : "not played")}"
            };
            // (a reference, not the brush itself: a theme change puts new brushes under these names, and the squares follow)
            cell.SetResourceReference(Border.BackgroundProperty, seconds > 0 ? "Accent" : "RaisedBg");

            Grid.SetColumn(cell, i / 7);
            Grid.SetRow(cell, i % 7);
            HistoryGrid.Children.Add(cell);
        }

        HistoryRange.Text = $"The last {weeks} weeks, from {history.Days[0].Day:d MMM}. Each column is a week, Monday at the top.";
    }

    // ---- screenshots ----

    private async void LoadShots(Game game)
    {
        List<string> files;
        List<BitmapImage?> thumbnails;

        try
        {
            var library = ScreenshotService.Library?.Invoke().ToList();   // (a copy, taken here: the folders are read in the background)
            files = await Task.Run(() => ScreenshotService.Find(game, library));
            thumbnails = await Task.Run(() => files.Select(f => ScreenshotService.Thumbnail(f)).ToList());   // (frozen pictures can be made on another thread)
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return;   // (an async void must not throw: with no screenshots found the page simply shows none)
        }

        if (!ReferenceEquals(DataContext, game)) return;   // another game's page was opened meanwhile

        Shots = files;
        ShotsWrap.Children.Clear();

        for (var i = 0; i < Shots.Count; i++)
        {
            var thumbnail = thumbnails[i];
            if (thumbnail is null) continue;

            var index = i;
            var border = new RoundedClipBorder
            {
                Width = 176, Height = 99, CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 0, 10, 10),
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = Path.GetFileName(Shots[i]),
                Child = new Image { Source = thumbnail, Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };
            border.SetResourceReference(Border.BackgroundProperty, "PanelBg");
            border.MouseLeftButtonUp += (_, _) => ScreenshotRequested?.Invoke(this, (Shots, index));
            border.ContextMenu = ShotMenu(Shots, index);
            ShotsWrap.Children.Add(border);
        }

        ShotsHint.Visibility = ShotsWrap.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShotsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>A screenshot's right-click menu: open it, or show it in its folder.</summary>
    private ContextMenu ShotMenu(IReadOnlyList<string> files, int index)
    {
        var open = new MenuItem { Header = new TextBlock { Text = "Open" } };
        open.Click += (_, _) => ScreenshotRequested?.Invoke(this, (files, index));

        var folder = new MenuItem { Header = new TextBlock { Text = "Show in folder" } };
        folder.Click += (_, _) => ScreenshotService.ShowInFolder(files[index]);

        return new ContextMenu { Items = { open, folder } };
    }

    private void AddShots_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not Game game) return;

        var dialog = new OpenFileDialog
        {
            Title = "Select screenshots for " + game.DisplayName,
            Filter = "Pictures (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp",
            Multiselect = true
        };

        if (dialog.ShowDialog(Window.GetWindow(this)) == true && ScreenshotService.Add(game, dialog.FileNames) > 0)
            LoadShots(game);
    }

    // ---- controller look (Big Picture): nobody can hover or focus the button, so it shows it is selected / pressed itself ----

    // the selected and the pressed button: the accent color the user chose (Settings › Appearance), a little lighter / darker
    // (the selected one is the Play button's hover color, "AccentHover")
    private static Brush PlaySelected => FrozenBrush(ThemeService.AccentShade(0.18));
    private static Brush PlayPressed => FrozenBrush(ThemeService.AccentShade(-0.25));

    private static Brush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>Draws the Play button as the selected one: a white glow and a slightly bigger, brighter button.</summary>
    public void SelectPlay()
    {
        Unselect(AddShotsButton);
        Unselect(BackButton);
        Select(PlayButton);
        PlayButton.Background = PlaySelected;
    }

    /// <summary>Draws "← Library" as the selected button (the controller moved up from Play to it).</summary>
    public void SelectBack()
    {
        Unselect(PlayButton);
        Unselect(AddShotsButton);
        Select(BackButton);
        BackButton.Background = PlaySelected;
        BackButton.Foreground = Brushes.White;
        PageScroll.ScrollToTop();
    }

    /// <summary>"Resume" on the button while this game is running (Big Picture), otherwise "Play".</summary>
    public void SetPlayLabel(bool resume) => PlayButton.Content = resume ? "▶  Resume" : "▶  Play";

    /// <summary>Draws "Add screenshots" as the selected button (the controller moved down to it) and scrolls it into sight.</summary>
    public void SelectAddShots()
    {
        Unselect(PlayButton);
        Unselect(BackButton);
        Select(AddShotsButton);
        AddShotsButton.Background = PlaySelected;
        AddShotsButton.Foreground = Brushes.White;
        AddShotsButton.BringIntoView();
    }

    /// <summary>Reloads the game's screenshots (after some were added from Big Picture).</summary>
    public void ReloadShots()
    {
        if (DataContext is Game game)
            LoadShots(game);
    }

    private static void Select(Button button)
    {
        button.RenderTransformOrigin = new Point(0.5, 0.5);
        button.RenderTransform = new ScaleTransform(1.06, 1.06);
        button.Effect = new DropShadowEffect { Color = ThemeService.Current == AppTheme.Dark ? Colors.White : ThemeService.AccentColor, BlurRadius = 22, ShadowDepth = 0, Opacity = 0.9 };
    }

    private static void Unselect(Button button)
    {
        button.ClearValue(RenderTransformProperty);
        button.ClearValue(BackgroundProperty);
        button.ClearValue(ForegroundProperty);
        button.ClearValue(EffectProperty);
    }

    /// <summary>Draws the Play button as pressed: darker and pushed in.</summary>
    public void PressPlay()
    {
        PlayButton.RenderTransform = new ScaleTransform(0.95, 0.95);
        PlayButton.Background = PlayPressed;
    }

    private void BackButton_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke(this, EventArgs.Empty);

    private void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is Game game)
            PlayRequested?.Invoke(this, game);
    }
}
