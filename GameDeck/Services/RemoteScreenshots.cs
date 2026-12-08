using System.IO;
using System.Windows.Media.Imaging;
using GameDeck.Models;

namespace GameDeck.Services;

/// <summary>
/// The Media tab for the phone app: the same pictures, newest first, each known by an id (never by its path: a phone can only
/// ask for a picture that is in the list), and sent as a JPEG small enough for Wi-Fi.
/// </summary>
internal sealed class RemoteScreenshots
{
    private const int MaxListed = 1000;
    private const int ThumbnailWidth = 480;
    private const int FullWidth = 2560;   // (a 4K .png can be 15 MB; this is sharp on any phone)

    public sealed record Shot(string Id, string? Game, DateTime TakenUtc);

    private volatile IReadOnlyDictionary<string, string> _files = new Dictionary<string, string>();   // id → file, of the last list

    private readonly object _reading = new();

    /// <summary>Reads the folders (call off the UI thread).</summary>
    public List<Shot> List(IReadOnlyCollection<Game> games)
    {
        var files = new Dictionary<string, string>();
        var shots = new List<Shot>();

        foreach (var shot in ScreenshotService.FindAll(games, MaxListed))
        {
            var id = RemoteProtocol.GameId(shot.File);   // (the same short hash the games' ids are)
            files[id] = shot.File;
            shots.Add(new Shot(id, shot.Game?.DisplayName, shot.TakenUtc));
        }

        _files = files;
        return shots;
    }

    /// <summary>The file with that id, or null. Not listed since GameDeck started: the folders are read first.</summary>
    public string? FileOf(string id, IReadOnlyCollection<Game> games)
    {
        if (!_files.ContainsKey(id))
            lock (_reading)   // (a screenful of thumbnails asked for at once reads the folders once, not once each)
                if (!_files.ContainsKey(id)) List(games);
        return _files.GetValueOrDefault(id);
    }

    /// <summary>The picture as a JPEG, small (<paramref name="thumbnail"/>) or screen sized; null when it can't be read.</summary>
    public static byte[]? Jpeg(string file, bool thumbnail)
    {
        try
        {
            // (only the head of the file: a picture narrower than the limit is not blown up to it)
            int width;
            using (var stream = File.OpenRead(file))
                width = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0].PixelWidth;

            if (ScreenshotService.Thumbnail(file, Math.Min(width, thumbnail ? ThumbnailWidth : FullWidth)) is not { } picture)
                return null;

            var encoder = new JpegBitmapEncoder { QualityLevel = thumbnail ? 80 : 90 };
            encoder.Frames.Add(BitmapFrame.Create(picture));
            using var jpeg = new MemoryStream();
            encoder.Save(jpeg);
            return jpeg.ToArray();
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException or FileFormatException or
                                   ArgumentException)
        {
            return null;
        }
    }
}
