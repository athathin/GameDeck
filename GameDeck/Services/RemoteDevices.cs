using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GameDeck.Services;

/// <summary>
/// The devices allowed to use Remote (paired once, with the user's OK on this PC), saved in %AppData%\GameDeck\remote.json.
/// Only a hash of each device's secret is kept: the file alone isn't enough to pretend to be one of them.
/// Used from the server's threads and the settings window: every access is locked.
/// </summary>
public static class RemoteDevices
{
    public const int MaxDevices = 20;

    public sealed class Device
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string TokenHash { get; set; } = "";
        public DateTime PairedUtc { get; set; }
        public DateTime? LastSeenUtc { get; set; }

        /// <summary>Paired through the app (QR code, encrypted connection): never let in over plain HTTP. False for a browser.</summary>
        public bool Secure { get; set; }
    }

    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppInfo.DataFolderName, "remote.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly object Gate = new();
    private static List<Device>? _devices;

    /// <summary>A device was added, removed, or used (the settings list shows "last used"). Raised on any thread.</summary>
    public static event Action? Changed;

    /// <summary>A copy of the list, newest first.</summary>
    public static List<Device> All()
    {
        lock (Gate)
            return Devices().OrderByDescending(d => d.PairedUtc)
                            .Select(d => new Device { Id = d.Id, Name = d.Name, PairedUtc = d.PairedUtc, LastSeenUtc = d.LastSeenUtc,
                                                      Secure = d.Secure })
                            .ToList();
    }

    /// <summary>Adds a device and returns its secret (given to it once, never shown again). The oldest goes when the list is full.</summary>
    public static string Add(string name, bool secure)
    {
        var token = RemoteProtocol.NewToken();

        lock (Gate)
        {
            var devices = Devices();
            while (devices.Count >= MaxDevices)
                devices.Remove(devices.MinBy(d => d.LastSeenUtc ?? d.PairedUtc)!);

            devices.Add(new Device
            {
                Id = Guid.NewGuid().ToString("N")[..12],
                Name = name,
                TokenHash = RemoteProtocol.HashToken(token),
                PairedUtc = DateTime.UtcNow,
                Secure = secure
            });
            Save();
        }

        Changed?.Invoke();
        return token;
    }

    /// <summary>The device this secret belongs to (and notes it was used), or null when it is none of them.</summary>
    public static Device? Find(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        var hash = Encoding.ASCII.GetBytes(RemoteProtocol.HashToken(token));
        Device? found;
        var noteUse = false;

        lock (Gate)
        {
            // compared in constant time, so the answer's speed tells nothing about how close a guess was
            found = Devices().FirstOrDefault(d => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(d.TokenHash), hash));
            if (found is null) return null;

            // "last used" is saved at most once every few minutes (the app asks for something every few seconds)
            if (found.LastSeenUtc is not { } seen || DateTime.UtcNow - seen > TimeSpan.FromMinutes(5))
            {
                found.LastSeenUtc = DateTime.UtcNow;
                Save();
                noteUse = true;
            }
        }

        if (noteUse) Changed?.Invoke();
        return found;
    }

    public static void Remove(string id)
    {
        lock (Gate)
        {
            if (Devices().RemoveAll(d => d.Id == id) == 0) return;
            Save();
        }

        Changed?.Invoke();
    }

    private static List<Device> Devices() => _devices ??= AutoBackupService.LoadJson<List<Device>>(FilePath) ?? [];

    private static void Save()
    {
        try
        {
            AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(_devices, JsonOptions));
        }
        catch { }
    }
}
