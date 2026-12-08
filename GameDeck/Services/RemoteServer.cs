using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using GameDeck.Models;

namespace GameDeck.Services;

/// <summary>What Remote needs from the main window. Every member is called on the UI thread.</summary>
public sealed class RemoteHost
{
    /// <summary>The games a phone may see: no hidden games, no DLC.</summary>
    public required Func<IReadOnlyList<Game>> Games { get; init; }

    public required Func<(Game Game, DateTime SinceUtc)?> NowPlaying { get; init; }

    /// <summary>Starts a game the way Play does: "started", "running" (it is already), "busy" (another game is) or "cancelled".</summary>
    public required Func<Game, Task<string>> Launch { get; init; }

    /// <summary>Asks the user on this PC whether a device may pair (name, code); false when refused or not answered in time.</summary>
    public required Func<string, string, Task<bool>> AskToPair { get; init; }

    /// <summary>Saves what the app changed on a game (favorite, rating, status, notes).</summary>
    public required Action<Game, GameEdit> Edit { get; init; }

    public required SessionLog Sessions { get; init; }

    /// <summary>The launch targets of the hidden games (their sessions stay out of what a phone sees).</summary>
    public required Func<IReadOnlySet<string>> HiddenKeys { get; init; }

    /// <summary>Every game of the library (hidden ones and DLC too): the list the linked PCs get, and the stats' totals.</summary>
    public required Func<IReadOnlyList<Game>> AllGames { get; init; }

    /// <summary>A game's playtime parts on this PC: GameDeck's own count and the launcher's (UserDataService.PlaytimeParts).</summary>
    public required Func<string, (long Own, long Launcher)> PlaytimeParts { get; init; }

    /// <summary>
    /// Asks the running game to close (<c>force</c>: ends its programs, after the user chose "Close anyway" on the phone). False
    /// when no game runs that GameDeck can close.
    /// </summary>
    public required Func<bool, bool> CloseGame { get; init; }

    /// <summary>Sleep or shutdown asked for by a device (its name): the PC's cancellable countdown.</summary>
    public required Action<AfterGame, string> Power { get; init; }

    /// <summary>A phone sent sessions that weren't here yet (the Stats tab, when open, shows them).</summary>
    public Action? SessionsChanged { get; init; }
}

/// <summary>
/// Remote: lets the GameDeck app on a phone (or the small page at http://this-pc:47820 in a browser) see the library and start
/// games on this PC. Off unless the user turns it on (Settings › Remote). Only answers the home network, only lets in devices
/// the user allowed on this PC (pairing). A device reads and presses Play; the app (encrypted) can also change a game's
/// favorite, rating, status and notes, close the running game, and put the PC to sleep or turn it off.
/// A tiny HTTP server of its own (TcpListener): Windows' HttpListener would need administrator rights to listen on the network.
/// Also answers "where is GameDeck?" broadcasts (UDP, same port) so the app finds the PC without anyone typing an address.
/// <para>
/// One port, two kinds of connection: the app's are encrypted (TLS with <see cref="RemoteCertificate"/>, which the app pins
/// after scanning the pairing QR code); a browser's are plain HTTP, only while "the browser page" is allowed in Settings.
/// A device paired through the app is never let in over plain HTTP, so its key never crosses the network unencrypted.
/// </para>
/// </summary>
public sealed class RemoteServer : IDisposable
{
    /// <summary>The server while Remote is on and listening (null otherwise).</summary>
    public static RemoteServer? Running { get; private set; }

    /// <summary>Why Remote is on but couldn't start (the port is taken...), or null.</summary>
    public static string? Problem { get; private set; }

    /// <summary>Remote started or stopped (the settings window shows it). Raised on the UI thread.</summary>
    public static event Action? StateChanged;

    private const int MaxConnections = 16;

    /// <summary>How long the pairing question waits on the PC before it counts as "no".</summary>
    public static readonly TimeSpan PairingTimeout = TimeSpan.FromSeconds(60);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly Dispatcher _dispatcher;
    private readonly RemoteHost _host;
    private readonly TcpListener _listener;
    private readonly UdpClient? _discovery;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _slots = new(MaxConnections);
    private readonly RemoteScreenshots _screenshots = new();

    private int _pairing;              // 1 while a pairing question is on screen (only one at a time)
    private long _pairingBlockedUntil; // after a refusal, new requests wait a little (Environment.TickCount64)

    // the QR code on screen (Settings › Remote › Pair the app): its one-time secret, until when it works, and wrong tries
    private readonly object _qrGate = new();
    private byte[]? _qrSecret;
    private DateTime _qrUntilUtc;
    private int _qrFailures;

    /// <summary>How long a pairing QR code works.</summary>
    public static readonly TimeSpan QrLifetime = TimeSpan.FromMinutes(5);

    /// <summary>The app paired through the QR code on screen (the device's name). Raised on the UI thread.</summary>
    public event Action<string>? QrPaired;

    private RemoteServer(Dispatcher dispatcher, RemoteHost host)
    {
        _dispatcher = dispatcher;
        _host = host;

        _listener = new TcpListener(IPAddress.Any, RemoteProtocol.Port);
        _listener.Start();   // (throws when the port is taken: Apply reports it)

        try
        {
            _discovery = new UdpClient(new IPEndPoint(IPAddress.Any, RemoteProtocol.Port));
        }
        catch (SocketException)
        {
            _discovery = null;   // the app can still be given the address by hand
        }

        _ = AcceptLoopAsync();
        if (_discovery is not null)
            _ = DiscoveryLoopAsync(_discovery);
    }

    /// <summary>Starts or stops Remote to match the setting. Call on the UI thread (at start-up and when the setting changes).</summary>
    public static void Apply(Dispatcher dispatcher, RemoteHost host)
    {
        if (SettingsService.RemoteEnabled && Running is null)
        {
            try
            {
                Running = new RemoteServer(dispatcher, host);
                Problem = null;
            }
            catch (SocketException)
            {
                Problem = $"Port {RemoteProtocol.Port} is used by another program, so Remote couldn't start.";
            }
        }
        else if (!SettingsService.RemoteEnabled)
        {
            Running?.Dispose();
            Running = null;
            Problem = null;
        }

        StateChanged?.Invoke();
    }

    /// <summary>Stops Remote when GameDeck closes.</summary>
    public static void Shutdown()
    {
        Running?.Dispose();
        Running = null;
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _listener.Stop(); } catch { }
        _discovery?.Dispose();
    }

    /// <summary>This PC's addresses on the home network ("http://192.168.1.20:47820"), the network with a router first.</summary>
    public static List<string> Addresses() => HomeAddresses().Select(a => $"http://{a}:{RemoteProtocol.Port}").ToList();

    /// <summary>This PC's IPv4 addresses on the home network ("192.168.1.20"), the network with a router first.</summary>
    public static List<string> HomeAddresses()
    {
        var found = new List<(string Address, bool HasGateway)>();

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                var props = nic.GetIPProperties();
                var hasGateway = props.GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any) &&
                                                                 g.Address.AddressFamily == AddressFamily.InterNetwork);

                foreach (var address in props.UnicastAddresses.Select(u => u.Address))
                {
                    if (address.AddressFamily != AddressFamily.InterNetwork || !RemoteProtocol.IsHomeNetwork(address)) continue;
                    if (address.GetAddressBytes() is [169, 254, ..]) continue;   // (no network yet: Windows' stand-in address)

                    found.Add((address.ToString(), hasGateway));
                }
            }
        }
        catch (NetworkInformationException) { }

        return found.OrderByDescending(f => f.HasGateway).Select(f => f.Address).Distinct().ToList();
    }

    // ---------- connections ----------

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }

            _ = ServeAsync(client);
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            // from outside the home network, or too many at once: closed without a word
            if (client.Client.RemoteEndPoint is not IPEndPoint remote || !RemoteProtocol.IsHomeNetwork(remote.Address)) return;
            if (!await _slots.WaitAsync(0)) return;

            SslStream? tls = null;
            try
            {
                client.NoDelay = true;
                Stream stream = client.GetStream();

                RemoteRequest? request;
                using (var reading = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
                {
                    reading.CancelAfter(TimeSpan.FromSeconds(10));

                    // the app starts with a TLS handshake (first byte 0x16); a browser's plain request starts with a letter
                    var first = new byte[1];
                    if (await client.Client.ReceiveAsync(first, SocketFlags.Peek, reading.Token) == 0) return;

                    if (first[0] == 0x16)
                    {
                        tls = new SslStream(stream, leaveInnerStreamOpen: true);
                        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                        {
                            ServerCertificate = RemoteCertificate.Get(),
                            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                            ClientCertificateRequired = false
                        }, reading.Token);
                        stream = tls;
                    }

                    request = await RemoteProtocol.ReadRequestAsync(stream, reading.Token);
                }
                if (request is null) return;
                request = request with { Secure = tls is not null };

                Response response;
                try
                {
                    response = await HandleAsync(request);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    CrashLog.Write(ex, $"Remote: {request.Method} {request.Path}");
                    response = Error(500, "Something went wrong on the PC.");
                }

                using var writing = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                writing.CancelAfter(TimeSpan.FromSeconds(30));
                await WriteAsync(stream, response, request.Method == "HEAD", writing.Token);

                // say "that's all" and wait for the device to hang up: closing at once, with anything of its own still unread,
                // resets the connection, and a phone can lose the answer it was reading
                if (tls is not null)
                    await tls.ShutdownAsync();   // (TLS's own "that's all", before the connection's)
                client.Client.Shutdown(SocketShutdown.Send);
                using var closing = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                closing.CancelAfter(TimeSpan.FromSeconds(3));
                var drain = new byte[512];
                while (await stream.ReadAsync(drain, closing.Token) > 0) { }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException
                                           or AuthenticationException)
            {
                // the device went away mid-way, or its TLS handshake failed: nothing to do
            }
            finally
            {
                tls?.Dispose();
                _slots.Release();
            }
        }
    }

    private sealed record Response(int Status, string ContentType, byte[] Body, string? CacheControl = null);

    private static async Task WriteAsync(Stream stream, Response response, bool headOnly, CancellationToken cancel)
    {
        var head = new StringBuilder()
            .Append($"HTTP/1.1 {response.Status} {Reason(response.Status)}\r\n")
            .Append($"Content-Type: {response.ContentType}\r\n")
            .Append($"Content-Length: {response.Body.Length}\r\n")
            .Append($"Cache-Control: {response.CacheControl ?? "no-store"}\r\n")
            .Append("X-Content-Type-Options: nosniff\r\n")
            .Append("Referrer-Policy: no-referrer\r\n")
            .Append("Connection: close\r\n\r\n");

        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), cancel);
        if (!headOnly)
            await stream.WriteAsync(response.Body, cancel);
        await stream.FlushAsync(cancel);
    }

    private static string Reason(int status) => status switch
    {
        200 => "OK",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        409 => "Conflict",
        429 => "Too Many Requests",
        _ => "Internal Server Error"
    };

    private static Response Ok(object value) =>
        new(200, "application/json; charset=utf-8", JsonSerializer.SerializeToUtf8Bytes(value, Json));

    private static Response Error(int status, string message) =>
        new(status, "application/json; charset=utf-8", JsonSerializer.SerializeToUtf8Bytes(new { error = message }, Json));

    // ---------- what each address does ----------

    private async Task<Response> HandleAsync(RemoteRequest request)
    {
        // a web page that renamed its own domain to this PC's address can't talk to GameDeck (see IsAcceptableHost)
        if (!RemoteProtocol.IsAcceptableHost(request.Headers.GetValueOrDefault("host")))
            return Error(400, "Use this PC's address.");

        var path = request.Path.TrimEnd('/');
        var method = request.Method == "HEAD" ? "GET" : request.Method;

        // plain HTTP (a browser) only while the browser page is allowed in Settings
        var browserAllowed = request.Secure || SettingsService.RemoteBrowserPage;

        switch (method, path)
        {
            case ("GET", "" or "/index.html"):
                return browserAllowed ? new Response(200, "text/html; charset=utf-8", Page.Value) : BrowserPageOff;
            case ("GET", "/api/info"):
                return Ok(Info());
            case ("POST", "/api/pair"):
                return browserAllowed ? await PairAsync(request) : Error(403, "The browser page is turned off in GameDeck on the PC.");
            case ("POST", "/api/pair-qr"):
                return request.Secure ? PairWithQr(request) : Error(403, "Pairing with the QR code needs the encrypted connection.");
        }

        // everything else is only for the devices the user allowed; one paired through the app only over the encrypted
        // connection (its key must never cross the network in the clear), a browser only while the browser page is allowed
        var device = RemoteDevices.Find(RemoteProtocol.BearerToken(request.Headers));
        if (device is null || (device.Secure && !request.Secure) || !browserAllowed)
            return Error(401, "This device isn't paired with GameDeck on this PC.");

        // the install asking (a phone's or a linked PC's own id): its own play sessions are never told back to it
        var origin = RemoteProtocol.Origin(request.Headers, device.Id);

        if (path.StartsWith("/api/games/", StringComparison.Ordinal))
        {
            var parts = path["/api/games/".Length..].Split('/');
            if (parts.Length > 2) return Error(404, "Not found.");

            var id = parts[0];
            var action = parts.Length == 2 ? parts[1] : "";

            return (method, action) switch
            {
                ("GET", "") => await OnUi(() => FindGame(id) is { } game ? Ok(Details(game)) : Error(404, "No such game.")),
                ("GET", "cover") => await CoverAsync(id),
                ("POST", "launch") => await LaunchAsync(id),
                ("POST", "edit") => await EditAsync(device, id, request),
                _ => Error(405, "Not allowed.")
            };
        }

        if (path == "/api/screenshots" || path.StartsWith("/api/screenshots/", StringComparison.Ordinal))
            return method == "GET" ? await ScreenshotsAsync(device, path["/api/screenshots".Length..]) : Error(405, "Not allowed.");

        return (method, path) switch
        {
            ("GET", "/api/library") => await OnUi(() => Ok(new { games = _host.Games().Select(Summary).ToList() })),
            ("GET", "/api/now-playing") => await OnUi(() => Ok(NowPlaying())),
            ("GET", "/api/stats") => await OnUi(() => Ok(Stats(origin,
                int.TryParse(request.Query.GetValueOrDefault("days"), out var days) ? Math.Clamp(days, 1, 400) : 14))),
            ("GET", "/api/cover-lookup") => await CoverLookupAsync(request),
            ("GET", "/api/week") => DateOnly.TryParseExact(request.Query.GetValueOrDefault("monday"), "yyyy-MM-dd", out var monday)
                ? await OnUi(() => Ok(Week(origin, monday)))
                : Error(400, "Send the week's Monday (yyyy-MM-dd)."),
            ("POST", "/api/sessions") => await ReceiveSessionsAsync(device, origin, request),
            ("GET", "/api/sessions") => await OnUi(() => Ok(SessionsAfter(origin, request.Query.GetValueOrDefault("after")))),
            ("GET", "/api/wake") => Ok(new { targets = WakeTargets() }),
            ("POST", "/api/now-playing/close") => await CloseGameAsync(device, request),
            ("POST", "/api/power") => await PowerAsync(device, request),
            ("GET", "/api/pc-games") => await OnUi(() => Ok(OwnPcGames())),
            ("POST", "/api/pc-games") => await ReceivePcGamesAsync(device, origin, request),
            ("POST", "/api/unpair") => Unpair(device),
            _ => Error(404, "Not found.")
        };
    }

    private Task<T> OnUi<T>(Func<T> work) => _dispatcher.InvokeAsync(work).Task;

    private static object Info() => new
    {
        app = "GameDeck",
        api = 1,
        beta = AppInfo.IsBeta,
        version = UpdateService.CurrentVersionText,
        pc = Environment.MachineName,
        port = RemoteProtocol.Port,
        tls = true,
        // (public, as in the pairing link: a linked PC finds this one by it, even when two PCs have the same name)
        fingerprint = OwnFingerprint()
    };

    private static string? OwnFingerprint()
    {
        try { return RemoteCertificate.Fingerprint(); }
        catch { return null; }
    }

    private static readonly Response BrowserPageOff = new(200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(
        "<!doctype html><meta charset=utf-8><meta name=viewport content=\"width=device-width\"><title>GameDeck</title>" +
        "<body style=\"background:#121218;color:#f2f2f7;font:16px system-ui;padding:24px\"><h2>GameDeck Remote</h2>" +
        "<p>The browser page is turned off. Use the GameDeck app, or allow the browser page in GameDeck on the PC (Settings › Remote).</p>"));

    private Game? FindGame(string id) =>
        _host.Games().FirstOrDefault(g => RemoteProtocol.GameId(g.LaunchTarget) == id);

    private static object Summary(Game g) => new
    {
        id = RemoteProtocol.GameId(g.LaunchTarget),
        name = g.DisplayName,
        source = g.SourceText,
        playtimeSeconds = g.PlaytimeSeconds,
        lastPlayedUtc = g.LastPlayed?.ToUniversalTime(),
        addedUtc = g.AddedUtc is { } added && added > DateTime.MinValue ? added : (DateTime?)null,
        favorite = g.IsFavorite,
        rating = g.Rating,
        status = g.Status == GameStatus.None ? null : g.Status.Label(),
        genres = g.Genres,
        sizeBytes = g.SizeBytes,
        achievements = g.AchievementsText,
        leftOff = g.LeftOff
    };

    private object Details(Game g)
    {
        var history = _host.Sessions.History(g);
        var info = g.Info;

        return new
        {
            game = Summary(g),
            description = info?.Description,
            developers = info?.Developers,
            publishers = info?.Publishers,
            released = info?.Released,
            metacritic = info?.Metacritic,
            notes = g.Notes,
            history = history is null ? null : new
            {
                sessions = history.Sessions,
                averageSeconds = history.AverageSeconds,
                longestSeconds = history.LongestSeconds,
                daysPlayed = history.DaysPlayed
            },
            recentSessions = _host.Sessions.Recent(5, g).Select(s => new { when = s.When, duration = s.Duration })
        };
    }

    private object NowPlaying() => _host.NowPlaying() is var (game, since)
        ? new { playing = true, id = RemoteProtocol.GameId(game.LaunchTarget), name = game.DisplayName, sinceUtc = since }
        : new { playing = false, id = (string?)null, name = (string?)null, sinceUtc = (DateTime?)null };

    /// <summary>The week starting <paramref name="monday"/> on this PC, for the phone app's weekly recap: days (that week and the one before) and top games.</summary>
    private object Week(string deviceId, DateOnly monday)
    {
        // (the asking phone's own sessions left out: it adds them itself)
        var (days, top) = _host.Sessions.Without(deviceId).WeekFacts(monday, _host.HiddenKeys());
        return new
        {
            days = days.OrderBy(d => d.Key).Select(d => new { date = d.Key.ToString("yyyy-MM-dd"), seconds = d.Value }),
            top = top.Select(t => new { name = t.Name, seconds = t.Seconds })
        };
    }

    /// <param name="days">How many days <c>lastDays</c> holds (today last): 14 for the chart, more for the phone's combined streak.</param>
    /// <summary>
    /// The stats for the phone asking (<paramref name="deviceId"/>): this PC's, and those of the other paired phones, but not its
    /// own sessions, which it adds itself.
    /// </summary>
    private object Stats(string deviceId, int days)
    {
        var log = _host.Sessions.Without(deviceId);
        var perDay = log.SecondsPerDay();
        var today = DateOnly.FromDateTime(DateTime.Now);
        var (current, longest) = log.Streaks();

        // this PC's games, the linked PCs' and the other phones' (not the asking one's: it adds its own); only this PC's
        // games carry an id (the phone can open those)
        var (everything, library) = PcGames.Everywhere(_host.AllGames(), _host.PlaytimeParts, log, skipHidden: true);
        var here = _host.Games().Select(g => g.LaunchTarget).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return new
        {
            games = library + everything.Count(p => p.Key.Length == 0),
            gamesPlayed = everything.Count,
            totalSeconds = everything.Sum(p => p.Seconds),
            thisWeekSeconds = log.SecondsThisWeek(),
            streakDays = current,
            longestStreakDays = longest,
            lastDays = Enumerable.Range(0, days)
                .Select(i => today.AddDays(i - (days - 1)))
                .Select(day => new { date = day.ToString("yyyy-MM-dd"), seconds = perDay.GetValueOrDefault(day) }),
            mostPlayed = everything.Take(5)
                .Select(p => new { id = here.Contains(p.Key) ? RemoteProtocol.GameId(p.Key) : "", name = p.Name, seconds = p.Seconds })
        };
    }

    /// <summary>
    /// One session as it travels: its game (a phone's app package, or a PC's launch link), the game's name, when it started and
    /// how long; and the install it was played on and that device's name. A phone leaves those two out (it sends only its own).
    /// </summary>
    internal sealed record SyncedSession(string? Game, string? Name, DateTime StartUtc, long Seconds, string? Origin = null, string? Device = null);

    private sealed record SessionsBody(List<SyncedSession>? Sessions);

    /// <summary>
    /// GET /api/sessions?after=…: for a linked PC, every session that got into this log after its last fetch (this PC's own and
    /// the other devices'), leaving out its own. <c>next</c> is what to ask with next time.
    /// </summary>
    private object SessionsAfter(string origin, string? after)
    {
        DateTime? since = long.TryParse(after, out var ticks) && ticks > 0 && ticks <= DateTime.MaxValue.Ticks
            ? new DateTime(ticks, DateTimeKind.Utc)
            : null;   // (the first fetch: everything)

        var list = _host.Sessions.AddedAfter(since, exceptDevice: origin);
        var self = SettingsService.InstallId;
        return new
        {
            sessions = list.Select(s => new SyncedSession(SessionLog.GameOf(s), s.Name, s.StartUtc, s.Seconds,
                s.Device ?? self, s.DeviceName ?? Environment.MachineName)),
            next = list.Count == 0 ? since?.Ticks ?? 0 : list.Max(s => s.AddedUtc ?? DateTime.MinValue).Ticks,
            pc = self   // (this PC's own install: the linked PC doesn't send its sessions back)
        };
    }

    /// <summary>
    /// A paired phone or a linked PC sending sessions (POST /api/sessions, a few dozen at a time): kept with this PC's, so the
    /// Stats tab and the weekly recap count them too. A phone sends the ones it played; a linked PC also those it got from its
    /// own phones (each with the install it was played on). Sessions already here, and this PC's own coming back, are skipped.
    /// </summary>
    private async Task<Response> ReceiveSessionsAsync(RemoteDevices.Device device, string origin, RemoteRequest request)
    {
        SessionsBody? body;
        try
        {
            body = JsonSerializer.Deserialize<SessionsBody>(request.Body, Json);
        }
        catch (JsonException)
        {
            return Error(400, "That isn't a list of sessions.");
        }

        if ((body?.Sessions?.Count ?? 0) > 200) return Error(400, "Send at most 200 sessions at a time.");

        var now = DateTime.UtcNow;
        var valid = (body?.Sessions ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s.Game) && s.Game.Length <= 200 && s.Seconds is > 0 and <= 24 * 3600 &&
                        s.StartUtc > new DateTime(2020, 1, 1) && s.StartUtc < now.AddDays(1))
            .Select(s => new SessionLog.Session
            {
                Key = SessionLog.DeviceKey(s.Game!),
                Name = string.IsNullOrWhiteSpace(s.Name) ? s.Game! : s.Name.Trim()[..Math.Min(s.Name.Trim().Length, 120)],
                StartUtc = s.StartUtc.ToUniversalTime(),
                Seconds = s.Seconds,
                // played where it says (a linked PC passing on its phones' play), otherwise on the device sending it
                Device = ValidOrigin(s.Origin) ?? origin,
                DeviceName = ValidOrigin(s.Origin) is null || string.IsNullOrWhiteSpace(s.Device)
                    ? device.Name
                    : RemoteProtocol.CleanDeviceName(s.Device)
            })
            .ToList();

        var added = await OnUi(() =>
        {
            if (origin != device.Id)
                _host.Sessions.Retag(device.Id, origin);   // (sessions it sent before it named its install)

            var count = _host.Sessions.MergeFrom(valid, SettingsService.InstallId);
            if (count > 0)
                _host.SessionsChanged?.Invoke();
            return count;
        });
        return Ok(new { received = valid.Count, added });
    }

    private static string? ValidOrigin(string? id) =>
        RemoteProtocol.Origin(new Dictionary<string, string> { [RemoteProtocol.OriginHeader.ToLowerInvariant()] = id ?? "" }, "") is { Length: > 0 } valid
            ? valid
            : null;

    private async Task<Response> CoverAsync(string id)
    {
        var game = await OnUi(() => FindGame(id));
        if (game is null) return Error(404, "No such game.");

        var file = await Task.Run(() => CoverService.FindCachedCover(game));

        // not on this PC yet (its tile was never on screen): fetched the way a tile would fetch it
        if (file is null && SettingsService.OnlineCovers)
        {
            await _dispatcher.InvokeAsync(() => CoverService.LoadCoverAsync(game)).Task.Unwrap();
            file = await Task.Run(() => CoverService.FindCachedCover(game));
        }

        return file is null ? Error(404, "No cover.") : await ImageAsync(file);
    }

    /// <summary>
    /// A cover for one of the phone's own games (?name=…&amp;package=…): looked for with this PC's sources and keys (Steam,
    /// SteamGridDB, IGDB), so the phone needs no keys of its own. Cached on this PC like the PC games' covers.
    /// </summary>
    private static async Task<Response> CoverLookupAsync(RemoteRequest request)
    {
        var name = request.Query.GetValueOrDefault("name")?.Trim() ?? "";
        var package = request.Query.GetValueOrDefault("package")?.Trim() ?? "";

        if (name.Length is 0 or > 100 || package.Length is 0 or > 150 || !package.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_'))
            return Error(400, "Send the game's name and its package.");

        if (!SettingsService.OnlineCovers) return Error(404, "No cover.");

        var file = await CoverService.FindCoverByNameAsync(name, "android:" + package);
        return file is null ? Error(404, "No cover.") : await ImageAsync(file);
    }

    private static async Task<Response> ImageAsync(string file)
    {
        var type = Path.GetExtension(file).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            _ => "image/jpeg"
        };

        try
        {
            return new Response(200, type, await File.ReadAllBytesAsync(file), "private, max-age=86400");
        }
        catch (IOException)
        {
            return Error(404, "No cover.");
        }
    }

    /// <summary>
    /// GET /api/screenshots: the Media tab's pictures. …/{id}/thumb and …/{id}: one of them. Only for the app: pictures of the
    /// screen are private, so they only ever travel encrypted.
    /// </summary>
    private async Task<Response> ScreenshotsAsync(RemoteDevices.Device device, string rest)
    {
        if (!device.Secure) return Error(403, "Only the GameDeck app can see the screenshots.");

        var games = await OnUi(() => _host.AllGames());
        var parts = rest.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length == 0)
            return Ok(new { shots = await Task.Run(() => _screenshots.List(games)) });

        var thumbnail = parts is [_, "thumb"];
        if (parts.Length > 1 && !thumbnail) return Error(404, "Not found.");

        var jpeg = await Task.Run(() => _screenshots.FileOf(parts[0], games) is { } file
            ? RemoteScreenshots.Jpeg(file, thumbnail)
            : null);
        return jpeg is null ? Error(404, "No such picture.") : new Response(200, "image/jpeg", jpeg, "private, max-age=86400");
    }

    /// <summary>POST /api/games/{id}/edit (see RemoteProtocol.ParseEdit): answers with the game's page as it is now.</summary>
    private async Task<Response> EditAsync(RemoteDevices.Device device, string id, RemoteRequest request)
    {
        if (!device.Secure) return Error(403, "Only the GameDeck app can change games.");
        if (RemoteProtocol.ParseEdit(request.Body) is not { } edit) return Error(400, "That isn't a change to a game.");

        return await OnUi(() =>
        {
            if (FindGame(id) is not { } game) return Error(404, "No such game.");
            _host.Edit(game, edit);
            return Ok(Details(game));
        });
    }

    private async Task<Response> LaunchAsync(string id)
    {
        var result = await _dispatcher.InvokeAsync(async () =>
        {
            if (FindGame(id) is not { } game) return (string?)null;
            return await _host.Launch(game);
        }).Task.Unwrap();

        return result is null ? Error(404, "No such game.") : Ok(new { result });
    }

    private Response Unpair(RemoteDevices.Device device)
    {
        RemoteDevices.Remove(device.Id);
        _dispatcher.InvokeAsync(() => PcGames.ForgetDevice(device.Id));   // (a linked PC's game list goes with it)
        return Ok(new { removed = true });
    }

    // ---------- waking the PC, closing the game, sleep and shutdown (the app only) ----------

    /// <summary>
    /// What the app needs to wake this PC (Wake-on-LAN): the network cards on the home network, each with its hardware address
    /// and its network's broadcast address. The app keeps them, and sends the "wake up" packet there while the PC is off.
    /// </summary>
    private static List<object> WakeTargets()
    {
        var targets = new List<object>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                var mac = nic.GetPhysicalAddress().GetAddressBytes();
                if (mac.Length != 6) continue;

                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || !RemoteProtocol.IsHomeNetwork(unicast.Address)) continue;
                    targets.Add(new
                    {
                        mac = Convert.ToHexString(mac),
                        broadcast = RemoteProtocol.Broadcast(unicast.Address, unicast.IPv4Mask)?.ToString(),
                        wired = nic.NetworkInterfaceType != NetworkInterfaceType.Wireless80211   // (Wi-Fi rarely wakes a PC)
                    });
                }
            }
        }
        catch (NetworkInformationException) { }

        return targets;
    }

    private sealed record CloseBody(bool Force);

    /// <summary>POST /api/now-playing/close: the running game is asked to close ("force": ended). Answers "closing" or "none".</summary>
    private async Task<Response> CloseGameAsync(RemoteDevices.Device device, RemoteRequest request)
    {
        if (!device.Secure) return Error(403, "Only the GameDeck app can close games.");

        var force = TryRead<CloseBody>(request)?.Force ?? false;
        var started = await OnUi(() => _host.CloseGame(force));
        return Ok(new { result = started ? "closing" : "none" });
    }

    private sealed record PowerBody(string? Action);

    /// <summary>POST /api/power {"action": "sleep" | "shutdown"}: the PC counts down first, so someone at it can cancel.</summary>
    private async Task<Response> PowerAsync(RemoteDevices.Device device, RemoteRequest request)
    {
        if (!device.Secure) return Error(403, "Only the GameDeck app can put the PC to sleep or turn it off.");

        var choice = TryRead<PowerBody>(request)?.Action switch
        {
            "sleep" => AfterGame.Sleep,
            "shutdown" => AfterGame.ShutDown,
            _ => (AfterGame?)null
        };
        if (choice is not { } chosen) return Error(400, "Send \"sleep\" or \"shutdown\".");

        await _dispatcher.InvokeAsync(() => _host.Power(chosen, device.Name));
        return Ok(new { result = "counting-down", seconds = Views.PowerCountdownWindow.Seconds });
    }

    private static T? TryRead<T>(RemoteRequest request) where T : class
    {
        try { return request.Body.Length == 0 ? null : JsonSerializer.Deserialize<T>(request.Body, Json); }
        catch (JsonException) { return null; }
    }

    // ---------- the game lists of linked PCs (PcGames) ----------

    /// <summary>GET /api/pc-games: this PC's games with their playtime parts, for a linked PC's Stats.</summary>
    private object OwnPcGames() => new
    {
        pc = SettingsService.InstallId,
        name = Environment.MachineName,
        games = PcGames.Own(_host.AllGames(), _host.PlaytimeParts)
    };

    private sealed record PcGamesBody(int Part, int Parts, string? Name, List<PcGames.PcGame>? Games);

    /// <summary>POST /api/pc-games: one part of a linked PC's game list (only a PC sends one, never this PC's own).</summary>
    private async Task<Response> ReceivePcGamesAsync(RemoteDevices.Device device, string origin, RemoteRequest request)
    {
        if (!origin.StartsWith("pc-", StringComparison.Ordinal) || origin == SettingsService.InstallId)
            return Error(403, "Only a linked PC sends its games.");

        PcGamesBody? body;
        try
        {
            body = JsonSerializer.Deserialize<PcGamesBody>(request.Body, PcGames.Wire);
        }
        catch (JsonException)
        {
            return Error(400, "That isn't a list of games.");
        }

        if (body?.Games is not { } games || body.Parts is < 1 or > 1000 || games.Count > 500)
            return Error(400, "That isn't a list of games.");

        var name = RemoteProtocol.CleanDeviceName(body.Name) is { Length: > 0 } clean ? clean : device.Name;
        // (PcGames.Changed redraws the Stats tab when the list is new)
        var ok = await OnUi(() => PcGames.Receive(origin, device.Id, name, body.Part, body.Parts, games));
        return ok ? Ok(new { received = games.Count }) : Error(400, "Send the parts in order, from the first.");
    }

    // ---------- pairing ----------

    private sealed record PairBody(string? Device, string? Code);

    private async Task<Response> PairAsync(RemoteRequest request)
    {
        PairBody? body;
        try
        {
            body = JsonSerializer.Deserialize<PairBody>(request.Body, Json);
        }
        catch (JsonException)
        {
            body = null;
        }

        if (body is null || !RemoteProtocol.IsPairCode(body.Code))
            return Error(400, "Send a device name and a six-digit code.");

        if (Environment.TickCount64 < Interlocked.Read(ref _pairingBlockedUntil))
            return Error(429, "Wait a few seconds before asking again.");

        // one question on the PC's screen at a time
        if (Interlocked.CompareExchange(ref _pairing, 1, 0) != 0)
            return Error(409, "Another device is asking to pair right now.");

        try
        {
            var name = RemoteProtocol.CleanDeviceName(body.Device);
            var allowed = await _dispatcher.InvokeAsync(() => _host.AskToPair(name, body.Code!)).Task.Unwrap();

            if (!allowed)
            {
                Interlocked.Exchange(ref _pairingBlockedUntil, Environment.TickCount64 + 10_000);
                return Error(403, "Not allowed on the PC.");
            }

            var token = RemoteDevices.Add(name, secure: false);
            return Ok(new { token, pc = Environment.MachineName });
        }
        finally
        {
            Interlocked.Exchange(ref _pairing, 0);
        }
    }

    // ---------- pairing with the QR code (the app) ----------

    /// <summary>
    /// A new QR code for the app (Settings › Remote › Pair the app): the link it holds, with this PC's addresses, the port, the
    /// certificate's fingerprint (the app pins it) and a one-time secret. Works once, for <see cref="QrLifetime"/>; a new code
    /// replaces the old one.
    /// </summary>
    public string StartQrPairing()
    {
        var secret = RandomNumberGenerator.GetBytes(16);
        lock (_qrGate)
        {
            _qrSecret = secret;
            _qrUntilUtc = DateTime.UtcNow + QrLifetime;
            _qrFailures = 0;
        }

        return RemoteProtocol.PairingLink(Environment.MachineName, HomeAddresses(), RemoteProtocol.Port,
                                          RemoteCertificate.Fingerprint(), RemoteProtocol.Base64Url(secret));
    }

    /// <summary>The QR code was closed: its secret stops working.</summary>
    public void StopQrPairing()
    {
        lock (_qrGate)
            _qrSecret = null;
    }

    private sealed record QrBody(string? Device, string? Secret);

    private Response PairWithQr(RemoteRequest request)
    {
        QrBody? body;
        try
        {
            body = JsonSerializer.Deserialize<QrBody>(request.Body, Json);
        }
        catch (JsonException)
        {
            body = null;
        }

        var given = RemoteProtocol.FromBase64Url(body?.Secret);
        if (given is null) return Error(400, "Scan the QR code shown on the PC.");

        lock (_qrGate)
        {
            if (_qrSecret is null || DateTime.UtcNow > _qrUntilUtc)
                return Error(403, "That QR code has expired. Show a new one on the PC (Settings › Remote).");

            if (!CryptographicOperations.FixedTimeEquals(_qrSecret, given))
            {
                if (++_qrFailures >= 5) _qrSecret = null;   // somebody is guessing: the code stops working
                return Error(403, "That isn't the QR code shown on the PC.");
            }

            _qrSecret = null;   // used: it works once
        }

        var name = RemoteProtocol.CleanDeviceName(body!.Device);
        var token = RemoteDevices.Add(name, secure: true);
        _dispatcher.BeginInvoke(() => QrPaired?.Invoke(name));
        return Ok(new { token, pc = Environment.MachineName });
    }

    // ---------- "where is GameDeck?" ----------

    private async Task DiscoveryLoopAsync(UdpClient udp)
    {
        var answer = JsonSerializer.SerializeToUtf8Bytes(Info(), Json);

        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var received = await udp.ReceiveAsync(_stop.Token);
                if (!RemoteProtocol.IsHomeNetwork(received.RemoteEndPoint.Address)) continue;
                if (Encoding.ASCII.GetString(received.Buffer) != RemoteProtocol.DiscoverMessage) continue;

                await udp.SendAsync(answer, received.RemoteEndPoint, _stop.Token);
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                return;
            }
            catch (SocketException)
            {
                // (Windows reports an earlier answer that couldn't be delivered here: keep listening)
            }
        }
    }

    // ---------- the page for a browser ----------

    private static readonly Lazy<byte[]> Page = new(() =>
    {
        using var stream = typeof(RemoteServer).Assembly.GetManifestResourceStream("GameDeck.Remote.html");
        if (stream is null) return Encoding.UTF8.GetBytes("<!doctype html><title>GameDeck</title><p>GameDeck Remote is on.");

        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    });
}
