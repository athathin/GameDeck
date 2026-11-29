using System.IO;
using System.Text.Json;
using GameDeck.Models;

namespace GameDeck.Services;

/// <summary>One line of the "recent sessions" lists.</summary>
public record SessionRow(string Game, string When, string Duration);

/// <summary>The "this week" card of the Stats tab: a headline, how it compares with last week, and a few facts.</summary>
public record WeekSummary(string Headline, string Compare, IReadOnlyList<string> Lines);

/// <summary>
/// A game's play history (its page): how many sessions, their average and longest length, and the seconds played on each day
/// of the last weeks, Monday first, oldest week first (<see cref="Days"/> ends with this week's Sunday, which may be ahead).
/// </summary>
public record GameHistory(int Sessions, long AverageSeconds, long LongestSeconds, int DaysPlayed, IReadOnlyList<(DateOnly Day, long Seconds)> Days);

/// <summary>The weekly recap notice: a headline, the week's playtime and days, and a line about the most played game.</summary>
public record WeekRecap(string Headline, string Text, string Detail);

/// <summary>One bar of a stats chart.</summary>
public record ChartBar(string Label, string Value, double Height, double Opacity, string ToolTip);

/// <summary>
/// Remembers every play session (which game, when it started, how long it lasted) in %AppData%\GameDeck\sessions.json,
/// so the Stats tab can show hours per day / week, streaks and a history. Only sessions from now on are known:
/// earlier playtime was saved as a running total without dates. Nothing here goes online.
/// </summary>
public class SessionLog
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppInfo.DataFolderName, "sessions.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public class Session
    {
        public string Key { get; set; } = "";        // the game's LaunchTarget, like in userdata.json ("device:<app>" for a phone's)
        public string Name { get; set; } = "";       // the name at the time, so a removed game still reads well
        public DateTime StartUtc { get; set; }
        public long Seconds { get; set; }

        /// <summary>
        /// Null for a session played on this PC; otherwise the install it was played on (another PC's or a phone's own id, see
        /// SettingsService.InstallId), whichever way it came here.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? Device { get; set; }

        /// <summary>The name of the device it was played on ("Pixel 8 Pro", "LIVING-ROOM-PC") when it wasn't this PC.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? DeviceName { get; set; }

        /// <summary>When the session got into this log (played here, or arrived from another device): what is new for a sync.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public DateTime? AddedUtc { get; set; }
    }

    private List<Session> _sessions = [];

    /// <summary>False for a view made by <see cref="Without"/>: it never saves.</summary>
    private bool _saves = true;

    /// <summary>Total seconds played on this PC that are recorded here (compared with the library's totals to tell old, undated playtime apart).</summary>
    public long LoggedSeconds => _sessions.Where(s => s.Device is null).Sum(s => s.Seconds);

    // ---------- the sessions of the other devices: paired phones and linked PCs (synced through Remote) ----------

    /// <summary>The key another device's game gets here: never the same as one of this PC's own launch links.</summary>
    internal static string DeviceKey(string game) => "device:" + game;

    /// <summary>The game as another device names it: the key without "device:" (one of this PC's own: its launch link).</summary>
    internal static string GameOf(Session s) => s.Key.StartsWith("device:", StringComparison.Ordinal) ? s.Key["device:".Length..] : s.Key;

    /// <summary>
    /// Adds sessions played on other devices (each with its <see cref="Session.Device"/> and name set), skipping those already
    /// here: the same game starting at the same second is the same session, whichever way it came (straight from a phone, or
    /// through a linked PC). Sessions of <paramref name="selfId"/> (this PC's own, come back) are never added. Returns how many were new.
    /// </summary>
    public int MergeFrom(IEnumerable<Session> incoming, string selfId)
    {
        var known = _sessions.Where(s => s.Device is not null).ToDictionary(Identity);
        var added = 0;
        var now = DateTime.UtcNow;

        foreach (var session in incoming)
        {
            if (session.Device is null || session.Device == selfId) continue;

            session.StartUtc = DateTime.SpecifyKind(session.StartUtc, DateTimeKind.Utc);
            if (known.TryGetValue(Identity(session), out var same))
            {
                // (the same session again: it keeps its place in the sync order, the device's newest name and id win)
                same.Device = session.Device;
                same.DeviceName = session.DeviceName ?? same.DeviceName;
                continue;
            }

            session.AddedUtc = now.AddTicks(added);   // (each its own moment: a sync cut short goes on from the right one)
            _sessions.Add(session);
            known[Identity(session)] = session;
            added++;
        }

        if (added > 0)
        {
            _perDay = null;
            Save();
        }
        return added;
    }

    private static (string, long) Identity(Session s) => (s.Key.ToUpperInvariant(), s.StartUtc.Ticks / TimeSpan.TicksPerSecond);

    /// <summary>
    /// A phone that synced before devices had their own id: its sessions, saved under its pairing's id, now carry its own id
    /// (so they're left out of what it is told, like the ones it sends from now on).
    /// </summary>
    public void Retag(string oldDevice, string newDevice)
    {
        var changed = false;
        foreach (var session in _sessions.Where(s => s.Device == oldDevice))
        {
            session.Device = newDevice;
            changed = true;
        }

        if (changed) Save();
    }

    /// <summary>
    /// The sessions that got into this log after <paramref name="afterUtc"/> (played here or arrived from another device), oldest
    /// first, leaving out those of <paramref name="exceptDevice"/>: what a linked PC hasn't got yet. Sessions from before this
    /// was recorded count as the oldest.
    /// </summary>
    public List<Session> AddedAfter(DateTime? afterUtc, string? exceptDevice = null) =>
        _sessions.Where(s => (afterUtc is null || (s.AddedUtc ?? DateTime.MinValue) > afterUtc) && (exceptDevice is null || s.Device != exceptDevice))
            .OrderBy(s => s.AddedUtc ?? DateTime.MinValue).ThenBy(s => s.StartUtc)
            .ToList();

    /// <summary>
    /// The same log without one device's sessions: what that device is told, as it adds its own sessions itself (nothing counted
    /// twice). It is only for reading: it never saves.
    /// </summary>
    public SessionLog Without(string deviceId) => new()
    {
        _sessions = _sessions.Where(s => s.Device != deviceId).ToList(),
        _saves = false
    };

    /// <summary>
    /// The games played on the paired devices, with their time (from their sessions), most played first. The devices in
    /// <paramref name="except"/> are left out: the linked PCs whose whole game list (with their playtime) is here.
    /// </summary>
    public List<(string Name, string Device, long Seconds)> DeviceGames(IReadOnlyCollection<string>? except = null) =>
        _sessions.Where(s => s.Device is not null && (except is null || !except.Contains(s.Device)))
            .GroupBy(s => (Key: s.Key.ToUpperInvariant(), s.Device))
            .Select(g => (Name: g.OrderByDescending(s => s.StartUtc).First().Name,
                          Device: g.OrderByDescending(s => s.StartUtc).First().DeviceName ?? "another device",
                          Seconds: g.Sum(s => s.Seconds)))
            .OrderByDescending(g => g.Seconds)
            .ToList();

    public void Load()
    {
        // (a damaged file is set aside and the newest daily backup is used instead of starting empty)
        _sessions = AutoBackupService.LoadJson<List<Session>>(FilePath) ?? [];

        // sessions from before syncing existed: they got into the log when they ended
        foreach (var session in _sessions.Where(s => s.AddedUtc is null))
            session.AddedUtc = DateTime.SpecifyKind(session.StartUtc, DateTimeKind.Utc).AddSeconds(session.Seconds);

        _perDay = null;
    }

    public void Add(Game game, DateTime startUtc, TimeSpan length)
    {
        var seconds = (long)length.TotalSeconds;
        if (seconds <= 0) return;

        _sessions.Add(new Session { Key = game.LaunchTarget, Name = game.Name, StartUtc = startUtc, Seconds = seconds, AddedUtc = DateTime.UtcNow });
        _perDay = null;
        Save();
    }

    /// <summary>After duplicates were merged: the hidden entries' sessions now belong to the kept game.</summary>
    public void Reassign(IEnumerable<Game> from, Game to)
    {
        var keys = from.Select(g => g.LaunchTarget).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var changed = false;
        foreach (var session in _sessions.Where(s => keys.Contains(s.Key)))
        {
            session.Key = to.LaunchTarget;
            session.Name = to.Name;
            changed = true;
        }

        if (changed)
            Save();
    }

    /// <summary>A game's launch link changed (see LibraryService.RepairXboxLinks): its sessions follow.</summary>
    public void RenameKey(string oldKey, string newKey)
    {
        var changed = false;
        foreach (var session in _sessions.Where(s => s.Key.Equals(oldKey, StringComparison.OrdinalIgnoreCase)))
        {
            session.Key = newKey;
            changed = true;
        }

        if (changed)
            Save();
    }

    // ---------- questions the Stats tab asks ----------

    /// <summary>Seconds played per local calendar day. A session that runs past midnight is split between the days.</summary>
    public Dictionary<DateOnly, long> SecondsPerDay()
    {
        // The Stats screens ask for this several times in a row (charts, streaks, this week): work it out once per change
        // in the sessions. Callers only read the result.
        return _perDay ??= ComputeSecondsPerDay();
    }

    private Dictionary<DateOnly, long>? _perDay;

    private Dictionary<DateOnly, long> ComputeSecondsPerDay() => PerDay(_sessions);

    /// <summary>Seconds per local calendar day of these sessions (one that runs past midnight is split between the days).</summary>
    private static Dictionary<DateOnly, long> PerDay(IEnumerable<Session> sessions)
    {
        var days = new Dictionary<DateOnly, long>();

        foreach (var session in sessions)
        {
            var start = session.StartUtc.ToLocalTime();
            var end = start.AddSeconds(session.Seconds);

            while (start < end)
            {
                var nextMidnight = start.Date.AddDays(1);
                var sliceEnd = end < nextMidnight ? end : nextMidnight;

                var day = DateOnly.FromDateTime(start);
                days[day] = days.GetValueOrDefault(day) + (long)(sliceEnd - start).TotalSeconds;

                start = sliceEnd;
            }
        }

        return days;
    }

    /// <summary>The last <paramref name="count"/> days, oldest first, today last.</summary>
    public List<ChartBar> LastDays(int count)
    {
        var perDay = SecondsPerDay();
        var today = DateOnly.FromDateTime(DateTime.Now);

        var values = Enumerable.Range(0, count)
            .Select(i => today.AddDays(i - (count - 1)))
            .Select(day => (Day: day, Seconds: perDay.GetValueOrDefault(day)))
            .ToList();

        return ToBars(values, v => v.Day == today ? "Today" : v.Day.ToString("ddd"),
                      v => v.Day.ToString("dddd d MMM"), v => v.Seconds);
    }

    /// <summary>The last <paramref name="count"/> weeks (Monday to Sunday), oldest first, this week last.</summary>
    public List<ChartBar> LastWeeks(int count)
    {
        var perDay = SecondsPerDay();
        var thisMonday = MondayOf(DateOnly.FromDateTime(DateTime.Now));

        var values = Enumerable.Range(0, count)
            .Select(i => thisMonday.AddDays(7 * (i - (count - 1))))
            .Select(monday => (Monday: monday,
                               Seconds: Enumerable.Range(0, 7).Sum(d => perDay.GetValueOrDefault(monday.AddDays(d)))))
            .ToList();

        return ToBars(values, v => v.Monday == thisMonday ? "This wk" : v.Monday.ToString("d MMM"),
                      v => $"Week of {v.Monday:d MMM}", v => v.Seconds);
    }

    public long SecondsThisWeek()
    {
        var perDay = SecondsPerDay();
        var monday = MondayOf(DateOnly.FromDateTime(DateTime.Now));
        return Enumerable.Range(0, 7).Sum(d => perDay.GetValueOrDefault(monday.AddDays(d)));
    }

    /// <summary>
    /// This week (Monday to now) against last week, plus a few facts: days played, most played game, longest session, busiest day.
    /// Sessions of the games in <paramref name="excludeKeys"/> (hidden ones) are left out of the facts.
    /// </summary>
    public WeekSummary ThisWeek(IReadOnlySet<string>? excludeKeys = null)
    {
        var perDay = SecondsPerDay();
        var monday = MondayOf(DateOnly.FromDateTime(DateTime.Now));

        long WeekSeconds(DateOnly start) => Enumerable.Range(0, 7).Sum(d => perDay.GetValueOrDefault(start.AddDays(d)));

        var thisWeek = WeekSeconds(monday);
        var lastWeek = WeekSeconds(monday.AddDays(-7));

        var headline = thisWeek <= 0 ? "Nothing played yet this week" : Game.FormatPlaytime(thisWeek) + " this week";

        string compare;
        if (lastWeek <= 0)
            compare = thisWeek <= 0 ? "No play last week either" : "No play last week";
        else if (Math.Abs(thisWeek - lastWeek) < 60)
            compare = "About the same as last week";
        else
            compare = thisWeek > lastWeek
                ? $"▲ {Game.FormatPlaytime(thisWeek - lastWeek)} more than last week"
                : $"▼ {Game.FormatPlaytime(lastWeek - thisWeek)} less than last week";

        var lines = new List<string>();

        var daysPlayed = Enumerable.Range(0, 7).Count(d => perDay.GetValueOrDefault(monday.AddDays(d)) > 0);
        if (daysPlayed > 0)
            lines.Add(daysPlayed == 1 ? "Played on 1 day" : $"Played on {daysPlayed} days");

        var week = _sessions
            .Where(s => DateOnly.FromDateTime(s.StartUtc.ToLocalTime()) >= monday)
            .Where(s => !Excluded(s, excludeKeys))
            .ToList();

        if (week.Count > 0)
        {
            var top = week.GroupBy(GameKey, StringComparer.OrdinalIgnoreCase).Select(g => (Name: Label(g.First()), Seconds: g.Sum(s => s.Seconds)))
                .OrderByDescending(g => g.Seconds).First();
            lines.Add($"Most played: {top.Name} ({Game.FormatPlaytime(top.Seconds)})");

            var longest = week.OrderByDescending(s => s.Seconds).First();
            lines.Add($"Longest session: {Game.FormatPlaytime(longest.Seconds)} ({Label(longest)})");
        }

        var busiest = Enumerable.Range(0, 7).Select(d => (Day: monday.AddDays(d), Seconds: perDay.GetValueOrDefault(monday.AddDays(d))))
            .OrderByDescending(d => d.Seconds).First();
        if (busiest.Seconds > 0)
            lines.Add($"Busiest day: {busiest.Day:dddd} ({Game.FormatPlaytime(busiest.Seconds)})");

        return new WeekSummary(headline, compare, lines);
    }

    /// <summary>
    /// The recap of the week starting <paramref name="monday"/> (Monday to Sunday): its playtime, on how many days, the most
    /// played game and how it compares with the week before. Null when less than a minute was played that week. The games in
    /// <paramref name="excludeKeys"/> (hidden ones) are left out entirely.
    /// </summary>
    public WeekRecap? RecapOf(DateOnly monday, IReadOnlySet<string>? excludeKeys = null)
    {
        var mine = _sessions.Where(s => !Excluded(s, excludeKeys)).ToList();
        var perDay = PerDay(mine);

        long WeekSeconds(DateOnly start) => Enumerable.Range(0, 7).Sum(d => perDay.GetValueOrDefault(start.AddDays(d)));

        var seconds = WeekSeconds(monday);
        if (seconds < 60) return null;

        var days = Enumerable.Range(0, 7).Count(d => perDay.GetValueOrDefault(monday.AddDays(d)) > 0);
        var text = $"{Game.FormatPlaytime(seconds)} on {(days == 1 ? "1 day" : $"{days} days")}";

        var details = new List<string>();

        var week = mine.Where(s => DateOnly.FromDateTime(s.StartUtc.ToLocalTime()) is var day && day >= monday && day < monday.AddDays(7))
            .ToList();
        if (week.Count > 0)
        {
            var top = week.GroupBy(GameKey, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Name: g.OrderByDescending(s => s.StartUtc).First().Name, Seconds: g.Sum(s => s.Seconds)))
                .MaxBy(g => g.Seconds);
            details.Add($"Most played: {top.Name} ({Game.FormatPlaytime(top.Seconds)}).");
        }

        var before = WeekSeconds(monday.AddDays(-7));
        if (before > 0 && Math.Abs(seconds - before) >= 60)
            details.Add(seconds > before
                ? $"{Game.FormatPlaytime(seconds - before)} more than the week before."
                : $"{Game.FormatPlaytime(before - seconds)} less than the week before.");

        return new WeekRecap($"Your week in games ({monday:d MMM} – {monday.AddDays(6):d MMM})", text, string.Join(" ", details));
    }

    /// <summary>
    /// The raw facts of the week starting <paramref name="monday"/> and the week before (for the phone app's weekly recap, which
    /// adds the phone's own play): seconds per day over those 14 days, and the week's most played games. Hidden games left out.
    /// </summary>
    public (Dictionary<DateOnly, long> Days, List<(string Name, long Seconds)> Top) WeekFacts(DateOnly monday,
        IReadOnlySet<string>? excludeKeys = null, int top = 3)
    {
        var mine = _sessions.Where(s => !Excluded(s, excludeKeys)).ToList();
        var perDay = PerDay(mine);
        var days = Enumerable.Range(-7, 14).Select(monday.AddDays).ToDictionary(d => d, d => perDay.GetValueOrDefault(d));

        var games = mine.Where(s => DateOnly.FromDateTime(s.StartUtc.ToLocalTime()) is var day && day >= monday && day < monday.AddDays(7))
            .GroupBy(GameKey, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Name: g.OrderByDescending(s => s.StartUtc).First().Name, Seconds: g.Sum(s => s.Seconds)))
            .OrderByDescending(g => g.Seconds)
            .Take(top)
            .ToList();

        return (days, games);
    }

    /// <summary>
    /// "Your year in games": the hours this calendar year, the days played, the most played games, the longest session, the
    /// busiest month, the favorite day of the week and the games played for the first time. Hidden games are left out of the facts.
    /// </summary>
    public WeekSummary ThisYear(IReadOnlySet<string>? excludeKeys = null, DateTime? now = null)
    {
        var today = DateOnly.FromDateTime(now ?? DateTime.Now);
        var year = today.Year;

        var perDay = SecondsPerDay().Where(p => p.Key.Year == year && p.Value > 0).ToList();
        var seconds = perDay.Sum(p => p.Value);

        var headline = seconds <= 0 ? $"Nothing played yet in {year}" : $"{Game.FormatPlaytime(seconds)} in {year}";
        var compare = perDay.Count switch
        {
            0 => "Games you play from GameDeck are counted here",
            1 => "Played on 1 day",
            var n => $"Played on {n} of {today.DayOfYear} days"
        };

        var lines = new List<string>();
        var sessions = _sessions
            .Where(s => s.StartUtc.ToLocalTime().Year == year)
            .Where(s => !Excluded(s, excludeKeys))
            .ToList();

        if (sessions.Count > 0)
        {
            var top = sessions.GroupBy(GameKey, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Name: g.OrderByDescending(s => s.StartUtc).First().Name, Seconds: g.Sum(s => s.Seconds)))
                .OrderByDescending(g => g.Seconds).Take(3).ToList();
            lines.Add("Most played: " + string.Join(",  ", top.Select((g, i) => $"{i + 1}. {g.Name} ({Game.FormatPlaytime(g.Seconds)})")));

            var longest = sessions.MaxBy(s => s.Seconds)!;
            lines.Add($"Longest session: {Game.FormatPlaytime(longest.Seconds)} ({longest.Name}, {longest.StartUtc.ToLocalTime():d MMMM})");

            // games whose first session ever is from this year
            var firsts = _sessions.Where(s => !Excluded(s, excludeKeys))
                .GroupBy(GameKey, StringComparer.OrdinalIgnoreCase)
                .Count(g => g.Min(s => s.StartUtc).ToLocalTime().Year == year);
            if (firsts > 0)
                lines.Add(firsts == 1 ? "1 game played for the first time" : $"{firsts} games played for the first time");

            // (by the day each session started, so the hidden games stay out here too)
            var month = sessions.GroupBy(s => s.StartUtc.ToLocalTime().Month).Select(g => (Month: g.Key, Seconds: g.Sum(s => s.Seconds)))
                .MaxBy(m => m.Seconds);
            lines.Add($"Busiest month: {new DateTime(year, month.Month, 1):MMMM} ({Game.FormatPlaytime(month.Seconds)})");

            var weekday = sessions.GroupBy(s => s.StartUtc.ToLocalTime().DayOfWeek).Select(g => (Day: g.Key, Seconds: g.Sum(s => s.Seconds)))
                .MaxBy(d => d.Seconds);
            lines.Add($"You play most on {weekday.Day}s");
        }

        return new WeekSummary(headline, compare, lines);
    }

    /// <summary>
    /// One game's history for its page: its sessions recorded by GameDeck and the time played per day over the last
    /// <paramref name="weeks"/> weeks (Monday to Sunday). Null when it has no sessions.
    /// </summary>
    public GameHistory? History(Game game, int weeks = 20, DateTime? now = null)
    {
        // (with the play on the linked PCs: the same game there)
        var mine = _sessions.Where(s => GameKey(s).Equals(game.LaunchTarget, StringComparison.OrdinalIgnoreCase)).ToList();
        if (mine.Count == 0) return null;

        var perDay = PerDay(mine);
        var firstMonday = MondayOf(DateOnly.FromDateTime(now ?? DateTime.Now)).AddDays(-7 * (weeks - 1));

        var days = Enumerable.Range(0, weeks * 7)
            .Select(i => firstMonday.AddDays(i))
            .Select(day => (day, perDay.GetValueOrDefault(day)))
            .ToList();

        var total = mine.Sum(s => s.Seconds);
        return new GameHistory(mine.Count, total / mine.Count, mine.Max(s => s.Seconds), perDay.Count(p => p.Value > 0), days);
    }

    /// <summary>The same weeks as <see cref="History"/>, without a single session (a game GameDeck hasn't seen played yet).</summary>
    public static GameHistory EmptyHistory(int weeks = 20, DateTime? now = null)
    {
        var firstMonday = MondayOf(DateOnly.FromDateTime(now ?? DateTime.Now)).AddDays(-7 * (weeks - 1));
        return new GameHistory(0, 0, 0, 0, Enumerable.Range(0, weeks * 7).Select(i => (firstMonday.AddDays(i), 0L)).ToList());
    }

    /// <summary>For tests: the sessions to work with, instead of the saved file.</summary>
    internal void UseSessions(List<Session> sessions)
    {
        _sessions = sessions;
        _perDay = null;
    }

    /// <summary>Days in a row with some play. The streak is still alive if you played yesterday but not yet today.</summary>
    public (int Current, int Longest) Streaks()
    {
        var days = SecondsPerDay().Where(p => p.Value > 0).Select(p => p.Key).ToHashSet();
        if (days.Count == 0) return (0, 0);

        var today = DateOnly.FromDateTime(DateTime.Now);

        var current = 0;
        var cursor = days.Contains(today) ? today : today.AddDays(-1);
        while (days.Contains(cursor))
        {
            current++;
            cursor = cursor.AddDays(-1);
        }

        var longest = 0;
        foreach (var day in days.Where(d => !days.Contains(d.AddDays(-1))))   // the first day of each run
        {
            var length = 0;
            while (days.Contains(day.AddDays(length)))
                length++;

            longest = Math.Max(longest, length);
        }

        return (current, longest);
    }

    /// <summary>The newest sessions first, optionally only one game's, optionally leaving out some games (hidden ones).</summary>
    public List<SessionRow> Recent(int count, Game? game = null, IReadOnlySet<string>? excludeKeys = null)
    {
        var query = _sessions.AsEnumerable();
        if (game is not null)
            query = query.Where(s => GameKey(s).Equals(game.LaunchTarget, StringComparison.OrdinalIgnoreCase));
        if (excludeKeys is { Count: > 0 })
            query = query.Where(s => !Excluded(s, excludeKeys));

        return query
            .OrderByDescending(s => s.StartUtc)
            .Take(count)
            .Select(s => new SessionRow(s.DeviceName is null ? s.Name : $"{s.Name} ({s.DeviceName})",   // a phone's session says so
                                        FormatWhen(s.StartUtc.ToLocalTime()), Game.FormatPlaytime(s.Seconds)))
            .ToList();
    }

    // ---------- helpers ----------

    /// <summary>
    /// The game's name, with the phone it was played on when it wasn't this PC ("Balatro (Pixel 8 Pro)"). Another PC's
    /// session is the same game as this PC's (the same launch link), so it has no device in its name.
    /// </summary>
    private static string Label(Session s) => s.DeviceName is null || IsOtherPc(s) ? s.Name : $"{s.Name} ({s.DeviceName})";

    /// <summary>A session played on a linked PC (its install id starts with "pc-"; a phone's doesn't).</summary>
    private static bool IsOtherPc(Session s) => s.Device?.StartsWith("pc-", StringComparison.Ordinal) == true;

    /// <summary>
    /// The game a session counts for: a linked PC's session counts for the same game here (its launch link, without "device:"),
    /// so the game played on both PCs is one game in the facts; a phone's game stays its own.
    /// </summary>
    internal static string GameKey(Session s) => IsOtherPc(s) ? GameOf(s) : s.Key;

    private static bool Excluded(Session s, IReadOnlySet<string>? excludeKeys) =>
        excludeKeys is { Count: > 0 } && (excludeKeys.Contains(s.Key) || excludeKeys.Contains(GameKey(s)));

    internal static DateOnly MondayOf(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));

    private static string FormatWhen(DateTime local)
    {
        var day = DateOnly.FromDateTime(local);
        var today = DateOnly.FromDateTime(DateTime.Now);

        var date = day == today ? "Today" : day == today.AddDays(-1) ? "Yesterday" : local.ToString("d MMM yyyy");
        return $"{date}, {local:HH:mm}";
    }

    private const double ChartHeight = 100;

    private static List<ChartBar> ToBars<T>(List<T> values, Func<T, string> label, Func<T, string> when, Func<T, long> seconds)
    {
        var most = Math.Max(1, values.Max(seconds));

        return values.Select(v =>
        {
            var secs = seconds(v);
            var hours = secs / 3600.0;

            return new ChartBar(
                Label: label(v),
                Value: secs <= 0 ? "" : hours >= 1 ? $"{hours:0.#} h" : $"{secs / 60} m",
                Height: secs <= 0 ? 3 : Math.Max(4, ChartHeight * secs / most),
                Opacity: secs <= 0 ? 0.25 : 1,
                ToolTip: $"{when(v)}: {(secs <= 0 ? "no playtime" : Game.FormatPlaytime(secs))}");
        }).ToList();
    }

    private void Save()
    {
        if (!_saves) return;   // (a read-only view, see Without)

        try
        {
            AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(_sessions, JsonOptions));
        }
        catch { }
    }
}
