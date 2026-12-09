using System.IO;

namespace GameDeck.Services;

/// <summary>
/// Tells a game that is installed from what an uninstall left behind. Launchers keep their records (a registry entry, a
/// manifest) after a game was removed or its folder deleted, and the folder itself often stays with saves, settings and a
/// small launcher stub: such a "game" is listed, but pressing Play starts nothing.
/// </summary>
internal static class InstallCheck
{
    /// <summary>
    /// A game's own files are far bigger than a folder of leftovers (logs, settings, a launcher stub): the folder counts as
    /// installed from this much on. (Counting stops there, so a real game's folder is judged after its first big file.)
    /// </summary>
    public const long MinGameBytes = 20L * 1024 * 1024;

    public static bool HasGameFiles([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? directory, long minBytes = MinGameBytes)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return false;

        try
        {
            long total = 0;
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*", options))
            {
                total += file.Length;
                if (total >= minBytes) return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;   // (can't tell: better a game that is listed than one that is hidden)
        }
    }
}
