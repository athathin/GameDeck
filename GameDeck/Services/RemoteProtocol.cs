using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GameDeck.Models;

namespace GameDeck.Services;

/// <summary>
/// One HTTP request read by <see cref="RemoteServer"/>: what was asked for, its headers and its body, and whether it came over
/// the encrypted connection (the app) or plain HTTP (a browser).
/// </summary>
internal sealed record RemoteRequest(string Method, string Path, IReadOnlyDictionary<string, string> Query,
                                     IReadOnlyDictionary<string, string> Headers, byte[] Body, bool Secure = false);

/// <summary>What the app changes on a game: only what it sends; the rest (null) stays as it is.</summary>
public sealed record GameEdit(bool? Favorite, int? Rating, GameStatus? Status, string? Notes);

/// <summary>
/// The pure parts of Remote (the GameDeck app on a phone talking to this PC): which addresses count as the home network, the
/// ids games have there, the pairing tokens, and reading a request. No sockets, no windows: so they can be tested.
/// </summary>
internal static class RemoteProtocol
{
    /// <summary>The port GameDeck answers on (TCP for the app, UDP for "where is GameDeck?"). The Beta has its own, so both can run.</summary>
#if TWIN
    public const int Port = 47822;   // (the test twin, next to the Beta)
#else
    public const int Port = AppInfo.IsBeta ? 47821 : 47820;
#endif

    /// <summary>What the app sends (by UDP broadcast) to find GameDeck on the network; GameDeck answers with its info.</summary>
    public const string DiscoverMessage = "GameDeck-Discover-1";

    public const int MaxHeaderBytes = 16 * 1024;
    public const int MaxBodyBytes = 16 * 1024;

    /// <summary>
    /// The broadcast address of an IPv4 network ("192.168.1.255" for 192.168.1.20 / 255.255.255.0): where a Wake-on-LAN packet
    /// reaches every PC of that network. Null without a usable mask.
    /// </summary>
    public static IPAddress? Broadcast(IPAddress address, IPAddress? mask)
    {
        if (mask is null || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return null;
        var a = address.GetAddressBytes();
        var m = mask.GetAddressBytes();
        if (m.Length != 4 || m.All(b => b == 0)) return null;
        return new IPAddress([.. a.Select((b, i) => (byte)(b | ~m[i]))]);
    }

    /// <summary>
    /// True for addresses of the home network: this PC (loopback), the private ranges routers hand out (10.x, 172.16–31.x,
    /// 192.168.x), link-local, the 100.64/10 range of carrier and VPN networks like Tailscale, and IPv6's local ranges. Anything from
    /// the internet is refused before a single byte is read.
    /// </summary>
    public static bool IsHomeNetwork(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 10
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 100 && b[1] is >= 64 and <= 127);
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = address.GetAddressBytes();
            return address.IsIPv6LinkLocal || (b[0] & 0xFE) == 0xFC;   // fe80::/10, and fc00::/7 (unique local)
        }

        return false;
    }

    /// <summary>
    /// The Host header names this PC by an address or a plain name (192.168.1.20:47820, localhost, MY-PC), never by a web domain.
    /// That stops "DNS rebinding": a web page that renames its own domain to this PC's address to talk to GameDeck from a browser.
    /// </summary>
    public static bool IsAcceptableHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        host = host.Trim();

        // IPv6 literal: [fe80::1]:47820
        if (host.StartsWith('['))
        {
            var end = host.IndexOf(']');
            return end > 1 && IPAddress.TryParse(host[1..end], out _);
        }

        var colon = host.LastIndexOf(':');
        if (colon >= 0) host = host[..colon];

        if (IPAddress.TryParse(host, out _)) return true;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;

        // a computer's name on the network (no dots), or its mDNS name (MY-PC.local)
        if (host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) host = host[..^".local".Length];
        return host.Length is > 0 and <= 63 && host.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
    }

    /// <summary>A game's id in Remote: short, the same every time, and it doesn't show the game's path.</summary>
    public static string GameId(string launchTarget) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(launchTarget.ToLowerInvariant())))[..16].ToLowerInvariant();

    /// <summary>A new device's secret (given to it once when pairing; only its hash is saved here).</summary>
    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    public static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>
    /// What the pairing QR code holds: gamedeck://pair?v=1&amp;pc=…&amp;hosts=192.168.1.20,10.0.0.5&amp;port=47820&amp;fp=…&amp;s=…
    /// (the app opens it; a phone's camera app can too). fp = the certificate's SHA-256 fingerprint, s = the one-time secret.
    /// </summary>
    public static string PairingLink(string pc, IEnumerable<string> hosts, int port, string fingerprint, string secret) =>
        "gamedeck://pair?v=1" +
        "&pc=" + Uri.EscapeDataString(pc) +
        "&hosts=" + Uri.EscapeDataString(string.Join(",", hosts)) +
        "&port=" + port +
        "&fp=" + fingerprint +
        "&s=" + secret;

    /// <summary>The header a phone or a linked PC names its own install with (see SettingsService.InstallId).</summary>
    public const string OriginHeader = "X-GameDeck-Origin";

    /// <summary>
    /// The install a request comes from (the <see cref="OriginHeader"/>), or <paramref name="fallback"/> (the pairing's id) when
    /// it sends none or one that isn't an id: 4 to 64 letters, digits and dashes.
    /// </summary>
    public static string Origin(IReadOnlyDictionary<string, string> headers, string fallback) =>
        headers.GetValueOrDefault(OriginHeader.ToLowerInvariant()) is { Length: >= 4 and <= 64 } id && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            ? id
            : fallback;

    /// <summary>A pairing link read back (by a PC linking to another one): null when it isn't one.</summary>
    public sealed record Link(string Pc, IReadOnlyList<string> Hosts, int Port, string Fingerprint, string Secret);

    public static Link? ParsePairingLink(string? text)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text) || !text.StartsWith("gamedeck://pair?", StringComparison.OrdinalIgnoreCase)) return null;

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in text["gamedeck://pair?".Length..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq > 0) values[part[..eq]] = Uri.UnescapeDataString(part[(eq + 1)..]);
        }

        var hosts = values.GetValueOrDefault("hosts", "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (values.GetValueOrDefault("v") != "1" || hosts.Length == 0 || !int.TryParse(values.GetValueOrDefault("port"), out var port) ||
            port is < 1 or > 65535 || FromBase64Url(values.GetValueOrDefault("fp")) is not { Length: 32 } ||
            FromBase64Url(values.GetValueOrDefault("s")) is null)
            return null;

        return new Link(values.GetValueOrDefault("pc", "PC"), hosts, port, values["fp"], values["s"]);
    }

    public static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>The bytes of a base64url text, or null when it isn't one.</summary>
    public static byte[]? FromBase64Url(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 200) return null;

        var padded = text.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - padded.Length % 4) % 4);

        try
        {
            return Convert.FromBase64String(padded);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>The code the device shows while pairing: exactly six digits.</summary>
    public static bool IsPairCode(string? code) => code is { Length: 6 } && code.All(char.IsAsciiDigit);

    /// <summary>The longest note a phone can save.</summary>
    public const int MaxNotesLength = 2000;

    private sealed record GameEditBody(bool? Favorite, int? Rating, string? Status, string? Notes);

    private static readonly JsonSerializerOptions EditJson = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// {"favorite": true, "rating": 0 to 5, "status": "Up next", "notes": "…"}, each optional (empty notes remove them). Null
    /// when it isn't that, a value is out of range, or there is nothing in it.
    /// </summary>
    public static GameEdit? ParseEdit(byte[] json)
    {
        GameEditBody? body;
        try
        {
            body = JsonSerializer.Deserialize<GameEditBody>(json, EditJson);
        }
        catch (JsonException)
        {
            return null;
        }

        if (body is null || body is { Favorite: null, Rating: null, Status: null, Notes: null }) return null;
        if (body.Rating is < 0 or > 5 || body.Notes?.Length > MaxNotesLength) return null;

        GameStatus? status = null;
        if (body.Status is { } label)
        {
            status = Enum.GetValues<GameStatus>().Cast<GameStatus?>().FirstOrDefault(s => s!.Value.Label() == label);
            if (status is null) return null;
        }

        return new GameEdit(body.Favorite, body.Rating, status, body.Notes);
    }

    /// <summary>A device's name as it will be shown here: trimmed, at most 40 characters, no control characters.</summary>
    public static string CleanDeviceName(string? name)
    {
        var clean = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (clean.Length > 40) clean = clean[..40].TrimEnd();
        return clean.Length == 0 ? "Unknown device" : clean;
    }

    /// <summary>The token sent as "Authorization: Bearer …", or null.</summary>
    public static string? BearerToken(IReadOnlyDictionary<string, string> headers)
    {
        if (!headers.TryGetValue("authorization", out var value)) return null;

        const string prefix = "Bearer ";
        return value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && value.Length > prefix.Length
            ? value[prefix.Length..].Trim()
            : null;
    }

    /// <summary>
    /// Reads one request from the connection. Null when it isn't a valid one or is bigger than allowed (the connection is then
    /// closed without an answer). The caller limits how long this may take.
    /// </summary>
    public static async Task<RemoteRequest?> ReadRequestAsync(Stream stream, CancellationToken cancel)
    {
        // the head: everything up to the empty line
        var head = new MemoryStream();
        var buffer = new byte[4096];
        int headEnd;
        byte[] leftover;

        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancel);
            if (read == 0) return null;

            head.Write(buffer, 0, read);
            var data = head.GetBuffer().AsSpan(0, (int)head.Length);
            headEnd = data.IndexOf("\r\n\r\n"u8);

            if (headEnd >= 0)
            {
                leftover = data[(headEnd + 4)..].ToArray();
                break;
            }

            if (head.Length > MaxHeaderBytes) return null;
        }

        if (headEnd > MaxHeaderBytes) return null;

        var request = ParseHead(Encoding.ASCII.GetString(head.GetBuffer(), 0, headEnd));
        if (request is null) return null;

        // the body, if it says it has one
        var length = 0;
        if (request.Headers.TryGetValue("content-length", out var lengthText) &&
            (!int.TryParse(lengthText, out length) || length < 0 || length > MaxBodyBytes))
            return null;
        if (request.Headers.ContainsKey("transfer-encoding")) return null;   // (chunked bodies aren't needed)

        var body = new byte[length];
        var have = Math.Min(leftover.Length, length);
        Array.Copy(leftover, body, have);

        while (have < length)
        {
            var read = await stream.ReadAsync(body.AsMemory(have, length - have), cancel);
            if (read == 0) return null;
            have += read;
        }

        return request with { Body = body };
    }

    /// <summary>"GET /api/library?x=1 HTTP/1.1" and the header lines; null when they aren't valid.</summary>
    public static RemoteRequest? ParseHead(string head)
    {
        var lines = head.Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length != 3 || !first[2].StartsWith("HTTP/1.", StringComparison.Ordinal)) return null;

        var method = first[0].ToUpperInvariant();
        var target = first[1];
        if (!target.StartsWith('/')) return null;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) return null;
            headers[line[..colon].Trim().ToLowerInvariant()] = line[(colon + 1)..].Trim();
        }

        var question = target.IndexOf('?');
        var path = Uri.UnescapeDataString(question >= 0 ? target[..question] : target);
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (question >= 0)
        {
            foreach (var pair in target[(question + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                var key = Uri.UnescapeDataString((eq >= 0 ? pair[..eq] : pair).Replace('+', ' '));
                query[key] = eq >= 0 ? Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' ')) : "";
            }
        }

        return new RemoteRequest(method, path, query, headers, []);
    }
}
