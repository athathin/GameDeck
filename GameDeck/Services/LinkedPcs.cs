using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GameDeck.Services;

/// <summary>
/// The other PCs this one is linked to (Settings › Remote › Your other PCs): play sessions sync with them over the home network,
/// so each PC's Stats show the play on all of them (and on the phones paired with any of them).
///
/// Linking uses the other PC's pairing link (its Settings › Remote › Pair the app › Copy the pairing link), like a phone: an
/// encrypted connection pinned to that PC's certificate, and a key of its own. This PC then does the syncing: it sends the
/// sessions the other PC hasn't had yet and fetches the ones it hasn't. The other PC only needs Remote turned on.
/// </summary>
public static class LinkedPcs
{
    public sealed class LinkedPc
    {
        public string Name { get; set; } = "";
        public List<string> Hosts { get; set; } = [];
        public int Port { get; set; }
        public string Fingerprint { get; set; } = "";

        /// <summary>The key it gave this PC, encrypted for this Windows user (DPAPI): the file alone doesn't let anyone in.</summary>
        public string ProtectedToken { get; set; } = "";

        public DateTime LinkedUtc { get; set; }

        /// <summary>The other PC's own install id (learned at the first fetch): its sessions are never sent back to it.</summary>
        public string? Id { get; set; }

        /// <summary>Up to when (this PC's log) the sessions were sent to it; null = none yet.</summary>
        public DateTime? SentUpToUtc { get; set; }

        /// <summary>Up to when (its log, as ticks it gave) its sessions were fetched; 0 = none yet.</summary>
        public long FetchedUpTo { get; set; }

        public DateTime? LastSyncUtc { get; set; }

        /// <summary>Why the last sync didn't work (null: it did).</summary>
        public string? Problem { get; set; }
    }

    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppInfo.DataFolderName, "linked-pcs.json");

    private static readonly JsonSerializerOptions FileJson = new() { WriteIndented = true };

    private static readonly JsonSerializerOptions WireJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static List<LinkedPc>? _pcs;

    /// <summary>A PC was linked or removed, or a sync finished (the settings list shows it). Raised on the UI thread.</summary>
    public static event Action? Changed;

    public static IReadOnlyList<LinkedPc> All => Pcs();

    private static List<LinkedPc> Pcs() => _pcs ??= AutoBackupService.LoadJson<List<LinkedPc>>(FilePath) ?? [];

    private static void Save()
    {
        try { AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(Pcs(), FileJson)); }
        catch { }
    }

    // ---------- linking ----------

    /// <summary>
    /// Links this PC to the one whose pairing link this is. Returns null when it worked, otherwise what went wrong (to show).
    /// Call on the UI thread.
    /// </summary>
    public static async Task<string?> LinkAsync(string? text)
    {
        if (RemoteProtocol.ParsePairingLink(text) is not { } link)
            return "That isn't a GameDeck pairing link. On the other PC open Settings › Remote › Pair the app, click \"Copy the pairing link\" and paste it here.";

        if (link.Fingerprint == SafeOwnFingerprint())
            return "That's this PC's own pairing link: copy the one shown on the other PC.";

        string? problem = null;
        foreach (var host in link.Hosts)
        {
            try
            {
                using var http = Client(link.Fingerprint, token: null);
                using var response = await http.PostAsync($"https://{Host(host)}:{link.Port}/api/pair-qr",
                    Json(new { device = Environment.MachineName, secret = link.Secret }));
                var answer = await response.Content.ReadFromJsonAsync<PairAnswer>(WireJson);

                if (!response.IsSuccessStatusCode || answer?.Token is not { Length: > 0 } token)
                    return answer?.Error ?? $"The other PC said no ({(int)response.StatusCode}).";

                var pcs = Pcs();
                pcs.RemoveAll(p => p.Fingerprint == link.Fingerprint);   // (linked again: the new key replaces the old one)
                pcs.Add(new LinkedPc
                {
                    Name = string.IsNullOrWhiteSpace(answer.Pc) ? link.Pc : answer.Pc,
                    Hosts = [host, .. link.Hosts.Where(h => h != host)],
                    Port = link.Port,
                    Fingerprint = link.Fingerprint,
                    ProtectedToken = Protect(token),
                    LinkedUtc = DateTime.UtcNow
                });
                Save();
                Changed?.Invoke();
                return null;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JsonException)
            {
                problem = $"{link.Pc} couldn't be reached. Is it on, with GameDeck running and Remote turned on, on the same network? ({Reason(ex)})";
            }
        }

        return problem;
    }

    /// <summary>Forgets the PC here (and tells it to forget this one, when it can be reached). The sessions already synced stay.</summary>
    public static async Task RemoveAsync(LinkedPc pc)
    {
        Pcs().Remove(pc);
        Save();
        PcGames.Forget(pc.Id);   // (its games leave the Stats; its sessions stay)
        Changed?.Invoke();

        try
        {
            using var http = Client(pc.Fingerprint, Unprotect(pc.ProtectedToken));
            http.Timeout = TimeSpan.FromSeconds(4);
            using var _ = await http.PostAsync($"https://{Host(pc.Hosts.FirstOrDefault() ?? "")}:{pc.Port}/api/unpair", Json(new { }));
        }
        catch { /* away: it keeps listing this PC until it is removed there */ }
    }

    // ---------- syncing ----------

    private static bool _syncing;

    /// <summary>
    /// Syncs with every linked PC: sends what it hasn't had, fetches what this PC hasn't. Returns how many sessions arrived here.
    /// Call on the UI thread (the session log is only touched there); the network waits happen in between.
    /// </summary>
    public static async Task<int> SyncAsync(SessionLog log)
    {
        if (_syncing || Pcs().Count == 0) return 0;
        _syncing = true;
        var arrived = 0;

        try
        {
            foreach (var pc in Pcs().ToList())
            {
                try
                {
                    arrived += await SyncOneAsync(pc, log);
                    pc.Problem = null;
                    pc.LastSyncUtc = DateTime.UtcNow;
                }
                catch (UnauthorizedAccessException)
                {
                    pc.Problem = $"{pc.Name} doesn't know this PC any more (it was removed there). Remove it here and link it again.";
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JsonException)
                {
                    pc.Problem = $"{pc.Name} couldn't be reached (it's off, GameDeck isn't running there, or Remote is turned off). ({Reason(ex)})";
                }
                Save();
            }
        }
        finally
        {
            _syncing = false;
            Changed?.Invoke();
        }

        return arrived;
    }

    private static async Task<int> SyncOneAsync(LinkedPc pc, SessionLog log)
    {
        var self = SettingsService.InstallId;
        using var http = Client(pc.Fingerprint, Unprotect(pc.ProtectedToken));

        // 1. fetch what it has that this PC hasn't (its own play, and its phones' and other PCs')
        var answer = await CallAsync<FetchAnswer>(pc, h => http.GetAsync($"https://{h}:{pc.Port}/api/sessions?after={pc.FetchedUpTo}"));
        pc.Id ??= answer.Pc;

        var arrived = log.MergeFrom(answer.Sessions.Select(s => new SessionLog.Session
        {
            Key = SessionLog.DeviceKey(s.Game ?? ""),
            Name = s.Name ?? s.Game ?? "",
            StartUtc = s.StartUtc,
            Seconds = s.Seconds,
            Device = s.Origin,
            DeviceName = s.Device
        }).Where(s => s.Seconds > 0 && s.Key.Length > "device:".Length), self);
        pc.FetchedUpTo = answer.Next;
        Save();

        // 2. send what it hasn't had: this PC's play and its phones' (not its own sessions, it has them), in parts under 16 KB
        var toSend = log.AddedAfter(pc.SentUpToUtc, exceptDevice: pc.Id);
        foreach (var batch in Batches(toSend, self))
        {
            await CallAsync<SendAnswer>(pc, h => http.PostAsync($"https://{h}:{pc.Port}/api/sessions",
                Json(new { sessions = batch.Select(b => b.Wire) })));
            pc.SentUpToUtc = batch[^1].Session.AddedUtc;
            Save();
        }

        // 3. the game lists with their playtime (also what the launchers counted, which no session holds), both ways; a PC
        // with an older GameDeck doesn't know them yet: the sessions still synced
        try
        {
            var theirs = await CallAsync<PcGamesAnswer>(pc, h => http.GetAsync($"https://{h}:{pc.Port}/api/pc-games"));
            if (theirs.Pc is { Length: > 0 } theirId && theirId != self)
                PcGames.Store(theirId, pc.Name, theirs.Games ?? []);

            var parts = PcGames.Parts(PcGames.Own(OwnGames(), OwnPlaytime));
            for (var i = 0; i < parts.Count; i++)
            {
                var body = JsonSerializer.Serialize(new { part = i, parts = parts.Count, name = Environment.MachineName, games = parts[i] }, PcGames.Wire);
                await CallAsync<SendAnswer>(pc, h => http.PostAsync($"https://{h}:{pc.Port}/api/pc-games",
                    new StringContent(body, Encoding.UTF8, "application/json")));
            }
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
        }

        return arrived;
    }

    /// <summary>This PC's games and their playtime parts, for the game list a linked PC gets (set by the main window).</summary>
    public static Func<IReadOnlyList<Models.Game>> OwnGames { get; set; } = () => [];

    public static Func<string, (long Own, long Launcher)> OwnPlaytime { get; set; } = _ => (0, 0);

    /// <summary>The sessions as they travel, in batches that stay well under the other PC's 16 KB per request.</summary>
    private static IEnumerable<List<(SessionLog.Session Session, object Wire)>> Batches(List<SessionLog.Session> sessions, string self)
    {
        var batch = new List<(SessionLog.Session, object)>();
        var size = 0;

        foreach (var s in sessions)
        {
            var wire = new
            {
                game = SessionLog.GameOf(s),
                name = s.Name,
                startUtc = DateTime.SpecifyKind(s.StartUtc, DateTimeKind.Utc),
                seconds = s.Seconds,
                origin = s.Device ?? self,
                device = s.DeviceName ?? Environment.MachineName
            };
            var length = JsonSerializer.SerializeToUtf8Bytes(wire, WireJson).Length + 1;

            if (batch.Count > 0 && (size + length > 12_000 || batch.Count >= 150))
            {
                yield return batch;
                batch = [];
                size = 0;
            }

            batch.Add((s, wire));
            size += length;
        }

        if (batch.Count > 0) yield return batch;
    }

    /// <summary>
    /// One request, to the address that worked last, then its other addresses, then wherever "where is GameDeck?" finds it
    /// (a PC's address can change). The address that answered is tried first next time.
    /// </summary>
    private static async Task<T> CallAsync<T>(LinkedPc pc, Func<string, Task<HttpResponseMessage>> send)
    {
        var hosts = pc.Hosts.ToList();
        Exception? last = null;

        for (var attempt = 0; attempt <= hosts.Count; attempt++)
        {
            string? host;
            if (attempt < hosts.Count)
                host = hosts[attempt];
            else if ((host = await DiscoverAsync(pc)) is null)
                break;

            HttpResponseMessage response;
            try
            {
                response = await send(Host(host));
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                last = ex;   // not there: the next address
                continue;
            }

            using (response)
            {
                // (it answered: an error is its answer, not a reason to look for it elsewhere)
                if (response.StatusCode == HttpStatusCode.Unauthorized) throw new UnauthorizedAccessException();
                response.EnsureSuccessStatusCode();
                var result = await response.Content.ReadFromJsonAsync<T>(WireJson) ?? throw new JsonException("empty answer");

                if (pc.Hosts.FirstOrDefault() != host)
                {
                    pc.Hosts = [host, .. pc.Hosts.Where(h => h != host)];
                    Save();
                }
                return result;
            }
        }

        throw last as HttpRequestException ?? new HttpRequestException("unreachable", last);
    }

    /// <summary>
    /// "Where is GameDeck?" on the home network: the address of the linked PC, or null. It is known by its certificate's
    /// fingerprint (two PCs can have the same name); a GameDeck too old to say it is known by its name, never this PC itself.
    /// </summary>
    private static async Task<string?> DiscoverAsync(LinkedPc pc)
    {
        try
        {
            using var udp = new UdpClient { EnableBroadcast = true };
            var message = Encoding.ASCII.GetBytes(RemoteProtocol.DiscoverMessage);
            await udp.SendAsync(message, message.Length, new IPEndPoint(IPAddress.Broadcast, pc.Port));

            var own = RemoteServer.HomeAddresses().ToHashSet();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
            while (true)
            {
                var received = await udp.ReceiveAsync(timeout.Token);
                var address = received.RemoteEndPoint.Address.ToString();
                using var info = JsonDocument.Parse(received.Buffer);
                var root = info.RootElement;

                var found = root.TryGetProperty("fingerprint", out var fingerprint) && fingerprint.ValueKind == JsonValueKind.String
                    ? fingerprint.GetString() == pc.Fingerprint
                    : !own.Contains(address) && root.TryGetProperty("pc", out var name) &&
                      string.Equals(name.GetString(), pc.Name, StringComparison.OrdinalIgnoreCase);
                if (found) return address;
            }
        }
        catch
        {
            return null;
        }
    }

    // ---------- the connection ----------

    /// <summary>An HTTPS client that only accepts the certificate with this fingerprint (the one from the pairing link).</summary>
    private static HttpClient Client(string fingerprint, string? token)
    {
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
                certificate is not null && RemoteCertificate.Fingerprint(certificate.RawData) == fingerprint
        };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.Add(RemoteProtocol.OriginHeader, SettingsService.InstallId);
        if (token is not null)
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    /// <summary>
    /// A JSON body with its length given up front: GameDeck's own small server reads a body by its Content-Length (JsonContent
    /// would send it in chunks, which it doesn't take).
    /// </summary>
    private static StringContent Json(object value) =>
        new(JsonSerializer.Serialize(value, WireJson), Encoding.UTF8, "application/json");

    /// <summary>The innermost reason, short (for the line in Settings).</summary>
    private static string Reason(Exception ex)
    {
        while (ex.InnerException is not null) ex = ex.InnerException;
        return ex.Message.Length > 120 ? ex.Message[..120] + "…" : ex.Message;
    }

    private static string Host(string host) => host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;   // (IPv6 in brackets)

    private static string? SafeOwnFingerprint()
    {
        try { return RemoteCertificate.Fingerprint(); }
        catch { return null; }
    }

    private static string Protect(string token) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(token), null, DataProtectionScope.CurrentUser));

    private static string? Unprotect(string value)
    {
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value), null, DataProtectionScope.CurrentUser)); }
        catch { return null; }
    }

    // ---------- what the other PC answers ----------

    private sealed record PairAnswer(string? Token, string? Pc, string? Error);

    private sealed record WireSession(string? Game, string? Name, DateTime StartUtc, long Seconds, string? Origin, string? Device);

    private sealed record FetchAnswer(List<WireSession> Sessions, long Next, string? Pc);

    private sealed record PcGamesAnswer(string? Pc, string? Name, List<PcGames.PcGame>? Games);

    private sealed record SendAnswer(int Received, int Added);
}
