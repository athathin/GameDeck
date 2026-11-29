using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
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

    public required SessionLog Sessions { get; init; }
}

/// <summary>
/// Remote: lets the GameDeck app on a phone (or the small page at http://this-pc:47820 in a browser) see the library and start
/// games on this PC. Off unless the user turns it on (Settings › Remote). Only answers the home network, only lets in devices
/// the user allowed on this PC (pairing), and only reads: the one thing a device can do is press Play.
/// A tiny HTTP server of its own (TcpListener): Windows' HttpListener would need administrator rights to listen on the network.
/// Also answers "where is GameDeck?" broadcasts (UDP, same port) so the app finds the PC without anyone typing an address.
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

    private int _pairing;              // 1 while a pairing question is on screen (only one at a time)
    private long _pairingBlockedUntil; // after a refusal, new requests wait a little (Environment.TickCount64)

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
    public static List<string> Addresses()
    {
        var found = new List<(string Url, bool HasGateway)>();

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

                    found.Add(($"http://{address}:{RemoteProtocol.Port}", hasGateway));
                }
            }
        }
        catch (NetworkInformationException) { }

        return found.OrderByDescending(f => f.HasGateway).Select(f => f.Url).Distinct().ToList();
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

            try
            {
                client.NoDelay = true;
                var stream = client.GetStream();

                RemoteRequest? request;
                using (var reading = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
                {
                    reading.CancelAfter(TimeSpan.FromSeconds(10));
                    request = await RemoteProtocol.ReadRequestAsync(stream, reading.Token);
                }
                if (request is null) return;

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
                client.Client.Shutdown(SocketShutdown.Send);
                using var closing = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                closing.CancelAfter(TimeSpan.FromSeconds(3));
                var drain = new byte[512];
                while (await stream.ReadAsync(drain, closing.Token) > 0) { }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // the device went away mid-way: nothing to do
            }
            finally
            {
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

        switch (method, path)
        {
            case ("GET", "" or "/index.html"):
                return new Response(200, "text/html; charset=utf-8", Page.Value);
            case ("GET", "/api/info"):
                return Ok(Info());
            case ("POST", "/api/pair"):
                return await PairAsync(request);
        }

        // everything else is only for the devices the user allowed
        var device = RemoteDevices.Find(RemoteProtocol.BearerToken(request.Headers));
        if (device is null)
            return Error(401, "This device isn't paired with GameDeck on this PC.");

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
                _ => Error(405, "Not allowed.")
            };
        }

        return (method, path) switch
        {
            ("GET", "/api/library") => await OnUi(() => Ok(new { games = _host.Games().Select(Summary).ToList() })),
            ("GET", "/api/now-playing") => await OnUi(() => Ok(NowPlaying())),
            ("GET", "/api/stats") => await OnUi(() => Ok(Stats())),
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
        port = RemoteProtocol.Port
    };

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

    private object Stats()
    {
        var games = _host.Games();
        var perDay = _host.Sessions.SecondsPerDay();
        var today = DateOnly.FromDateTime(DateTime.Now);
        var (current, longest) = _host.Sessions.Streaks();

        return new
        {
            games = games.Count,
            gamesPlayed = games.Count(g => g.PlaytimeSeconds > 0),
            totalSeconds = games.Sum(g => g.PlaytimeSeconds),
            thisWeekSeconds = _host.Sessions.SecondsThisWeek(),
            streakDays = current,
            longestStreakDays = longest,
            lastDays = Enumerable.Range(0, 14)
                .Select(i => today.AddDays(i - 13))
                .Select(day => new { date = day.ToString("yyyy-MM-dd"), seconds = perDay.GetValueOrDefault(day) }),
            mostPlayed = games.Where(g => g.PlaytimeSeconds > 0)
                .OrderByDescending(g => g.PlaytimeSeconds)
                .Take(5)
                .Select(g => new { id = RemoteProtocol.GameId(g.LaunchTarget), name = g.DisplayName, seconds = g.PlaytimeSeconds })
        };
    }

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

        if (file is null) return Error(404, "No cover.");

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
            return new Response(200, type, await File.ReadAllBytesAsync(file), "private, max-age=3600");
        }
        catch (IOException)
        {
            return Error(404, "No cover.");
        }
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

    private static Response Unpair(RemoteDevices.Device device)
    {
        RemoteDevices.Remove(device.Id);
        return Ok(new { removed = true });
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

            var token = RemoteDevices.Add(name);
            return Ok(new { token, pc = Environment.MachineName });
        }
        finally
        {
            Interlocked.Exchange(ref _pairing, 0);
        }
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
