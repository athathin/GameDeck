using System.IO;
using System.Text.Json;
using GameDeck.Models;

namespace GameDeck.Services;

/// <summary>
/// The games of the user's other PCs, with each one's total playtime (what its launcher says, or GameDeck counted there): the
/// linked PCs swap these lists when they sync, so the Stats on every PC add up the play on all of them, not only the sessions.
/// Kept in pc-games.json (one list per PC, by its install id); a PC's list goes when it is unlinked.
/// </summary>
public static class PcGames
{
    /// <summary>
    /// One game of a PC as it travels and is kept: its launch link, its name, the time GameDeck counted on that PC
    /// (<paramref name="Own"/>), the time its launcher counted for the whole account (<paramref name="Launcher"/>: Steam, GOG,
    /// itch), and whether it is DLC or hidden there.
    /// </summary>
    public sealed record PcGame(string Game, string Name, long Own, long Launcher = 0, bool AddOn = false, bool Hidden = false);

    public sealed class PcList
    {
        public string Name { get; set; } = "";
        public DateTime UpdatedUtc { get; set; }
        public List<PcGame> Games { get; set; } = [];

        /// <summary>The pairing it came through, when that PC linked to this one (removing the pairing forgets the list).</summary>
        public string? Device { get; set; }
    }

    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppInfo.DataFolderName, "pc-games.json");

    /// <summary>How a list travels: short (no zeros, no "false"), as the other PC's server takes at most 16 KB per request.</summary>
    public static readonly JsonSerializerOptions Wire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault
    };

    /// <summary>The parts of a list being sent, per PC, until its last part arrives.</summary>
    private static readonly Dictionary<string, List<PcGame>> Arriving = [];

    /// <summary>
    /// One part of a linked PC's list (POST /api/pc-games): kept once its last part is here. Returns false when the parts
    /// don't fit together or the list is too big. Call on the UI thread.
    /// </summary>
    public static bool Receive(string pcId, string deviceId, string name, int part, int parts, List<PcGame> games)
    {
        if (part == 0) Arriving[pcId] = [];
        if (!Arriving.TryGetValue(pcId, out var list) || part < 0 || part >= parts) return false;

        list.AddRange(games.Where(g => !string.IsNullOrWhiteSpace(g.Game) && g.Game.Length <= 500 && g.Own >= 0 && g.Launcher >= 0)
            .Select(g => g with { Name = string.IsNullOrWhiteSpace(g.Name) ? g.Game : g.Name.Length > 200 ? g.Name[..200] : g.Name }));
        if (list.Count > 50_000)
        {
            Arriving.Remove(pcId);
            return false;
        }

        if (part == parts - 1)
        {
            Arriving.Remove(pcId);
            Store(pcId, name, list, deviceId);
        }
        return true;
    }

    /// <summary>A list cut into parts that each stay well under 16 KB as JSON.</summary>
    public static List<List<PcGame>> Parts(List<PcGame> games)
    {
        var result = new List<List<PcGame>>();
        var part = new List<PcGame>();
        var size = 0;

        foreach (var game in games)
        {
            var length = JsonSerializer.SerializeToUtf8Bytes(game, Wire).Length + 1;
            if (part.Count > 0 && size + length > 12_000)
            {
                result.Add(part);
                part = [];
                size = 0;
            }
            part.Add(game);
            size += length;
        }

        result.Add(part);   // (an empty library is one empty part: the other PC still learns it)
        return result;
    }

    private static Dictionary<string, PcList>? _lists;

    /// <summary>A PC's list arrived or went (the Stats tab shows it). Raised on the UI thread.</summary>
    public static event Action? Changed;

    private static Dictionary<string, PcList> Lists() =>
        _lists ??= AutoBackupService.LoadJson<Dictionary<string, PcList>>(FilePath) ?? [];

    private static void Save()
    {
        try { AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(Lists(), new JsonSerializerOptions { WriteIndented = true })); }
        catch { }
    }

    /// <summary>The other PCs' lists, by install id. Call on the UI thread.</summary>
    public static IReadOnlyDictionary<string, PcList> Others => Lists();

    /// <summary>This PC's games as they travel to the other PCs.</summary>
    /// <param name="parts">A game's playtime parts on this PC (UserDataService.PlaytimeParts).</param>
    public static List<PcGame> Own(IEnumerable<Game> games, Func<string, (long Own, long Launcher)> parts) =>
        games.Where(g => !g.IsRandomTile && !string.IsNullOrEmpty(g.LaunchTarget))
            .Select(g =>
            {
                var (own, launcher) = parts(g.LaunchTarget);
                return new PcGame(g.LaunchTarget, g.DisplayName, own, launcher, g.IsAddOn, g.IsHidden);
            })
            .ToList();

    /// <summary>Keeps (replaces) the list of the PC <paramref name="pcId"/>. Call on the UI thread.</summary>
    public static void Store(string pcId, string name, List<PcGame> games, string? deviceId = null)
    {
        var same = Lists().TryGetValue(pcId, out var known) && known.Name == name && known.Device == (deviceId ?? known.Device) &&
                   known.Games.SequenceEqual(games);

        Lists()[pcId] = new PcList { Name = name, UpdatedUtc = DateTime.UtcNow, Games = games, Device = deviceId ?? known?.Device };
        Save();
        if (!same) Changed?.Invoke();   // (the Stats are only drawn again when something changed)
    }

    /// <summary>Forgets the list that came through the pairing <paramref name="deviceId"/> (removed). Call on the UI thread.</summary>
    public static void ForgetDevice(string deviceId)
    {
        foreach (var pc in Lists().Where(l => l.Value.Device == deviceId).Select(l => l.Key).ToList())
            Forget(pc);
    }

    /// <summary>Forgets the list of the PC <paramref name="pcId"/> (it was unlinked). Call on the UI thread.</summary>
    public static void Forget(string? pcId)
    {
        if (pcId is null || !Lists().Remove(pcId)) return;
        Save();
        Changed?.Invoke();
    }

    /// <summary>
    /// The Stats' totals: this PC's games, the other PCs' (their lists) and the phones' (their sessions in <paramref name="log"/>).
    /// Call on the UI thread.
    /// </summary>
    public static (List<Played> Played, int Library) Everywhere(
        IEnumerable<Game> games, Func<string, (long Own, long Launcher)> parts, SessionLog log, bool skipHidden) =>
        Combine(Own(games, parts), Lists().Values.Select(l => l.Games), log.DeviceGames(Lists().Keys.ToHashSet()), skipHidden);

    // ---------- the totals of all the PCs together (pure) ----------

    /// <summary>A game in the combined stats: the name to show, its time, and its launch link (empty for a phone's game).</summary>
    public sealed record Played(string Key, string Name, long Seconds);

    /// <summary>
    /// The play on all the PCs and devices together. A game on several PCs counts once: what GameDeck counted on each PC adds
    /// up, while a launcher's time (Steam...) is the account's, the same on every PC (and it already holds the play started from
    /// GameDeck), so its highest is taken; the game's time is the larger of the two, like on one PC.
    /// <paramref name="devices"/> are the games of the devices without a list here (phones), from their sessions, named with
    /// the device. Hidden games stay out when <paramref name="skipHidden"/>.
    /// Returns the played games (most played first) and how many games the PCs have (without DLC).
    /// </summary>
    public static (List<Played> Played, int Library) Combine(
        IEnumerable<PcGame> own, IEnumerable<IEnumerable<PcGame>> otherPcs,
        IEnumerable<(string Name, string Device, long Seconds)> devices, bool skipHidden)
    {
        var merged = new Dictionary<string, (string Name, long Own, long Launcher, bool AddOn)>(StringComparer.OrdinalIgnoreCase);

        foreach (var pc in otherPcs.Prepend(own))
        {
            // (one PC's list never holds a game twice, but be safe)
            foreach (var game in pc.Where(g => !(skipHidden && g.Hidden)).DistinctBy(g => g.Game, StringComparer.OrdinalIgnoreCase))
            {
                merged[game.Game] = merged.TryGetValue(game.Game, out var known)
                    ? (known.Name, known.Own + game.Own, Math.Max(known.Launcher, game.Launcher), known.AddOn && game.AddOn)
                    : (game.Name, game.Own, game.Launcher, game.AddOn);
            }
        }

        var played = merged.Select(m => new Played(m.Key, m.Value.Name, Math.Max(m.Value.Own, m.Value.Launcher)))
            .Where(p => p.Seconds > 0)
            .Concat(devices.Where(d => d.Seconds > 0).Select(d => new Played("", $"{d.Name} ({d.Device})", d.Seconds)))
            .OrderByDescending(p => p.Seconds)
            .ToList();

        return (played, merged.Count(m => !m.Value.AddOn));
    }
}
