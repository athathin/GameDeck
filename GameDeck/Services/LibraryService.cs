using System.IO;
using System.Text.Json;
using GameDeck.Models;
using GameDeck.Scanners;

namespace GameDeck.Services;

public class LibraryService
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppInfo.DataFolderName, "library.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly List<IGameScanner> _scanners =
    [
        new SteamScanner(),
        new EpicScanner(),
        new GogScanner(),
        new UbisoftScanner(),
        new RiotScanner(),
        new XboxScanner(),
        new RockstarScanner(),
        new ItchScanner(),
        new AmazonScanner(),
        new UninstallRegistryScanner("Battle.net", (name, publisher) =>
            (publisher.Contains("Blizzard", StringComparison.OrdinalIgnoreCase) ||
             publisher.Contains("Activision", StringComparison.OrdinalIgnoreCase)) &&
            !name.Contains("Battle.net", StringComparison.OrdinalIgnoreCase)),
        new UninstallRegistryScanner("EA", (name, publisher) =>
            publisher.Contains("Electronic Arts", StringComparison.OrdinalIgnoreCase) &&
            !name.Equals("Origin", StringComparison.OrdinalIgnoreCase) &&
            !name.Equals("EA app", StringComparison.OrdinalIgnoreCase) &&
            !name.Equals("EA Desktop", StringComparison.OrdinalIgnoreCase))
    ];

    /// <summary>The games shown: those of the launchers that are turned on (Settings › Library › Launchers).</summary>
    public List<Game> Games { get; private set; } = [];

    /// <summary>
    /// Every game GameDeck knows, also those of the launchers that are turned off (and the games added by hand while they're
    /// turned off): this is what library.json keeps, so turning a launcher back on shows its games at once, and a game added
    /// by hand is never lost. <see cref="Games"/> is the part of it that is shown.
    /// </summary>
    private List<Game> _all = [];

    /// <summary>True once a scan ran in this run (a library from before the launcher choice may not know every launcher yet).</summary>
    public bool HasScanned { get; private set; }

    /// <summary>Nothing known at all (the first run): the window scans by itself.</summary>
    public bool IsEmpty => _all.Count == 0;

    /// <summary>Every game added by hand, shown or not (for a backup).</summary>
    public List<Game> ManualGames => _all.Where(g => g.Source == Launchers.ManualSource).ToList();

    /// <summary>Loads the saved library (instant, no scanning).</summary>
    public void Load()
    {
        // (a damaged file is set aside and the newest daily backup is used instead of starting empty)
        _all = AutoBackupService.LoadJson<List<Game>>(FilePath) ?? [];
        Games = Shown(_all, SettingsService.HiddenLaunchers);

        // the launchers a library from before the launcher choice already shows don't need asking about
        if (SettingsService.AskedLaunchers is null)
            SettingsService.AddAskedLaunchers(_all.Select(g => g.Source).Where(s => s != Launchers.ManualSource).Distinct());
    }

    // ---------- the launchers: which ones there are, which ones are shown ----------

    /// <summary>The games of the launchers that are turned off stay out (the games added by hand count as one, "Manual").</summary>
    internal static List<Game> Shown(IEnumerable<Game> all, IReadOnlySet<string> hiddenLaunchers) =>
        all.Where(g => !hiddenLaunchers.Contains(g.Source)).ToList();

    /// <summary>
    /// The launchers GameDeck has games of, with how many each has (DLC and soundtracks not counted), in display order; the
    /// games added by hand last, as "Manual", when there are some.
    /// </summary>
    public List<(string Source, int Games)> FoundLaunchers() =>
        _all.GroupBy(g => g.Source, StringComparer.OrdinalIgnoreCase)
            .Select(group => (group.Key, group.Count(g => !g.IsAddOn)))
            .OrderBy(l => Launchers.Order(l.Key)).ThenBy(l => l.Key, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    /// <summary>The launchers with games that the user wasn't asked about yet (see SettingsService.AskedLaunchers).</summary>
    public List<string> NewLaunchers()
    {
        var asked = (SettingsService.AskedLaunchers ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return FoundLaunchers().Select(l => l.Source)
            .Where(s => s != Launchers.ManualSource && !asked.Contains(s)).ToList();   // (games added by hand need no asking)
    }

    /// <summary>
    /// After a launcher was turned on or off: the library shows the games of the launchers that are on (the games already
    /// shown stay the same objects, with their covers). Nothing to scan: every game is still known.
    /// </summary>
    public void ApplyHiddenLaunchers() => Games = Shown(_all, SettingsService.HiddenLaunchers);

    /// <summary>
    /// Puts right the launch links of Xbox games saved with the wrong app id (the Minecraft Launcher's "!Game" is "!Minecraft"),
    /// without a scan. Returns the links changed (old, new), so what is saved under the old one can follow.
    /// </summary>
    public List<(string Old, string New)> RepairXboxLinks()
    {
        var changed = new List<(string Old, string New)>();

        foreach (var game in _all)
        {
            if (XboxScanner.CorrectedLaunchTarget(game) is not { } target) continue;

            changed.Add((game.LaunchTarget, target));
            game.LaunchTarget = target;
        }

        if (changed.Count > 0)
        {
            try { Save(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   // (put right again at the next start)
        }

        return changed;
    }

    /// <summary>
    /// Runs every scanner (also those of launchers that are turned off, so Settings can say how many games they have).
    /// Manually added games are always kept. Call from a background thread.
    /// </summary>
    public void Scan()
    {
        var found = ScanAll();
        _all = found;
        Games = Shown(found, SettingsService.HiddenLaunchers);
        HasScanned = true;
        Save();
    }

    /// <summary>
    /// Like <see cref="Scan"/>, but the library is only replaced (and saved) when the scan found a game that is new or gone,
    /// or one whose name or folder changed: otherwise the games already shown stay as they are. True when it changed.
    /// Call from a background thread.
    /// </summary>
    public bool ScanForChanges()
    {
        var found = ScanAll();
        HasScanned = true;
        if (SameGames(_all, found)) return false;

        _all = found;
        Games = Shown(found, SettingsService.HiddenLaunchers);
        Save();
        return true;
    }

    /// <summary>True when both lists hold the same games (launch link, name, source, folder, uninstaller), in any order.</summary>
    internal static bool SameGames(IReadOnlyList<Game> a, IReadOnlyList<Game> b)
    {
        static string Key(Game g) => string.Join("\u001F", g.LaunchTarget.ToUpperInvariant(), g.Name, g.Source,
            g.InstallDir?.ToUpperInvariant() ?? "", g.UninstallCommand ?? "");

        return a.Count == b.Count && a.Select(Key).Order(StringComparer.Ordinal).SequenceEqual(b.Select(Key).Order(StringComparer.Ordinal));
    }

    private List<Game> ScanAll()
    {
        var manual = _all.Where(g => g.Source == Launchers.ManualSource).ToList();   // (also those not shown now)
        var scanned = new List<Game>();

        foreach (var scanner in _scanners)
        {
            try { scanned.AddRange(scanner.Scan()); }
            catch { /* one broken scanner shouldn't stop the others */ }
        }

        return manual
            .Concat(scanned)
            .GroupBy(g => g.LaunchTarget, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// A game the user picked by its .exe. Adding one shows the games added by hand again when they were turned off
    /// (otherwise the new game would seem to vanish).
    /// </summary>
    public void AddManual(Game game)
    {
        if (_all.Any(g => g.LaunchTarget.Equals(game.LaunchTarget, StringComparison.OrdinalIgnoreCase)))
            return;

        if (SettingsService.HiddenLaunchers.Contains(Launchers.ManualSource))
            SettingsService.SetLauncherShown(Launchers.ManualSource, true);

        _all = _all.Append(game).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        Games = Shown(_all, SettingsService.HiddenLaunchers);
        Save();
    }

    public void Remove(Game game)
    {
        _all.Remove(game);
        Games.Remove(game);
        Save();
    }

    private void Save()
    {
        AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(_all, JsonOptions));
    }
}