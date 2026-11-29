using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GameDeck.Scanners;
using GameDeck.Views;
using Microsoft.Win32;

namespace GameDeck.Services;

/// <summary>
/// The game launchers themselves (Steam, Epic Games, GOG Galaxy...): their names, where their program is on this PC, their
/// icon (taken from that program, so nothing of theirs ships with GameDeck) and opening them. A "source" is the name the
/// scanners give their games ("Steam", "Epic", "Manual"...).
/// </summary>
public static class Launchers
{
    public const string ManualSource = "Manual";

    /// <summary>Every source the scanners give, in the order the launchers are shown.</summary>
    public static readonly string[] Sources =
        ["Steam", "Epic", "GOG", "Xbox", "EA", "Ubisoft", "Battle.net", "Riot", "Rockstar", "itch.io", "Amazon Games"];

    /// <summary>The launcher's own name ("Epic Games", "GOG Galaxy"...); "Other" for games added by hand.</summary>
    public static string DisplayName(string source) => source switch
    {
        "Epic" => "Epic Games",
        "GOG" => "GOG Galaxy",
        "Ubisoft" => "Ubisoft Connect",
        "EA" => "EA app",
        "Riot" => "Riot Client",
        "Rockstar" => "Rockstar Games",
        ManualSource => "Other",
        _ => source
    };

    /// <summary>The name in Settings › Library › Launchers: the launcher's, or "Games you added" for the games added by hand.</summary>
    public static string SettingName(string source) => source == ManualSource ? "Games you added" : DisplayName(source);

    /// <summary>A short tag for a game's badge when the launcher's icon isn't available ("Steam", "EA", "B.net"...).</summary>
    public static string ShortName(string source) => source switch
    {
        "Battle.net" => "B.net",
        "Amazon Games" => "Amazon",
        "Rockstar" => "R★",
        ManualSource => "",
        _ => source
    };

    /// <summary>The order sources are listed in: the known launchers first (in <see cref="Sources"/>' order), "Other" last.</summary>
    public static int Order(string source) => source == ManualSource ? int.MaxValue : Array.IndexOf(Sources, source) is >= 0 and var i ? i : Sources.Length;

    // ---------- where the launchers are ----------

    private static readonly Dictionary<string, string?> Targets = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// What opens the launcher: its .exe, or for the Xbox app its shell:AppsFolder link. Null when it isn't installed.
    /// Looked up once per run (<see cref="Forget"/> after a scan, a launcher may have been installed or removed).
    /// </summary>
    public static string? Target(string source)
    {
        lock (Targets)
        {
            if (Targets.TryGetValue(source, out var known)) return known;
        }

        string? found = null;
        try { found = Find(source); }
        catch { /* registry or disk not readable: as if not installed */ }

        lock (Targets) Targets[source] = found;
        return found;
    }

    /// <summary>The launchers installed on this PC, in display order.</summary>
    public static List<string> Installed() => Sources.Where(s => Target(s) is not null).ToList();

    /// <summary>
    /// Looks again for the launchers' programs (after a scan: one may have been installed or removed since). Call on the UI
    /// thread; the icons already read stay (a launcher found only now gets its icon then).
    /// </summary>
    public static void Forget()
    {
        lock (Targets) Targets.Clear();
        foreach (var missing in Icons.Where(i => i.Value is null).Select(i => i.Key).ToList())
            Icons.Remove(missing);
    }

    private static string? Find(string source) => source switch
    {
        "Steam" => LaunchService.FindSteamExe(),
        "Epic" => FirstFile(
            InFolder(UninstallLocation("Epic Games Launcher"), @"Launcher\Portal\Binaries\Win64\EpicGamesLauncher.exe"),
            InFolder(UninstallLocation("Epic Games Launcher"), @"Launcher\Portal\Binaries\Win32\EpicGamesLauncher.exe"),
            InFolder(ProgramFilesX86, @"Epic Games\Launcher\Portal\Binaries\Win64\EpicGamesLauncher.exe"),
            InFolder(ProgramFilesX86, @"Epic Games\Launcher\Portal\Binaries\Win32\EpicGamesLauncher.exe")),
        "GOG" => FirstFile(
            InFolder(LocalMachine32(@"SOFTWARE\GOG.com\GalaxyClient\paths", "client"), "GalaxyClient.exe"),
            InFolder(ProgramFilesX86, @"GOG Galaxy\GalaxyClient.exe")),
        "Ubisoft" => FirstFile(
            InFolder(LocalMachine32(@"SOFTWARE\Ubisoft\Launcher", "InstallDir"), "UbisoftConnect.exe"),
            InFolder(LocalMachine32(@"SOFTWARE\Ubisoft\Launcher", "InstallDir"), "upc.exe"),
            InFolder(ProgramFilesX86, @"Ubisoft\Ubisoft Game Launcher\UbisoftConnect.exe")),
        "EA" => FirstFile(
            LocalMachine64(@"SOFTWARE\Electronic Arts\EA Desktop", "DesktopAppPath"),
            InFolder(LocalMachine64(@"SOFTWARE\Electronic Arts\EA Desktop", "InstallLocation"), "EADesktop.exe"),
            InFolder(ProgramFiles, @"Electronic Arts\EA Desktop\EA Desktop\EADesktop.exe")),
        "Battle.net" => FirstFile(
            InFolder(UninstallLocation("Battle.net"), "Battle.net Launcher.exe"),
            InFolder(UninstallLocation("Battle.net"), "Battle.net.exe"),
            InFolder(ProgramFilesX86, @"Battle.net\Battle.net Launcher.exe")),
        "Riot" => RiotScanner.FindClientExe(),
        "Rockstar" => FirstFile(
            InFolder(LocalMachine32(@"SOFTWARE\Rockstar Games\Launcher", "InstallFolder"), "Launcher.exe"),
            InFolder(ProgramFiles, @"Rockstar Games\Launcher\Launcher.exe")),
        "itch.io" => FirstFile(Path.Combine(LocalAppData, "itch", "itch.exe")),
        "Amazon Games" => FirstFile(Path.Combine(LocalAppData, "Amazon Games", "App", "Amazon Games.exe")),
        "Xbox" => XboxAppInstalled() ? @"shell:AppsFolder\Microsoft.GamingApp_8wekyb3d8bbwe!Microsoft.Xbox.App" : null,
        _ => null
    };

    private static string ProgramFiles => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    private static string ProgramFilesX86 => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
    private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    private static string? FirstFile(params string?[] paths) =>
        paths.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p));

    private static string? InFolder(string? folder, string file) =>
        string.IsNullOrWhiteSpace(folder) ? null : Path.Combine(folder.Trim('"'), file);

    private static string? LocalMachine32(string key, string value) => ReadValue(RegistryView.Registry32, key, value);
    private static string? LocalMachine64(string key, string value) => ReadValue(RegistryView.Registry64, key, value);

    private static string? ReadValue(RegistryView view, string key, string value)
    {
        using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
        using var sub = root.OpenSubKey(key);
        return (sub?.GetValue(value) as string)?.Replace('/', '\\');
    }

    /// <summary>The install folder Windows' "installed programs" list gives for the program with this exact name.</summary>
    private static string? UninstallLocation(string displayName)
    {
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var list = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (list is null) continue;

                foreach (var name in list.GetSubKeyNames())
                {
                    using var app = list.OpenSubKey(name);
                    if (app?.GetValue("DisplayName") as string == displayName && app.GetValue("InstallLocation") is string dir &&
                        !string.IsNullOrWhiteSpace(dir))
                        return dir.Trim('"');
                }
            }
        }

        return null;
    }

    /// <summary>The Xbox app is a Windows app: installed when its package is registered for this user.</summary>
    private static bool XboxAppInstalled()
    {
        using var packages = Registry.CurrentUser.OpenSubKey(
            @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
        return packages?.GetSubKeyNames().Any(n => n.StartsWith("Microsoft.GamingApp_", StringComparison.OrdinalIgnoreCase)) == true;
    }

    // ---------- opening one ----------

    /// <summary>Opens the launcher (brings it to the front when it already runs). False when it couldn't be started.</summary>
    public static bool Open(string source, Window? owner)
    {
        if (Target(source) is not { } target)
        {
            MessageDialog.Show(owner, $"{DisplayName(source)} isn't installed on this PC any more.", "Couldn't open it");
            Forget();
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true, WorkingDirectory = File.Exists(target) ? Path.GetDirectoryName(target)! : "" });
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return false;   // the administrator prompt was cancelled
        }
        catch (Exception ex)
        {
            MessageDialog.Show(owner, ex.Message, $"Couldn't open {DisplayName(source)}");
            return false;
        }
    }

    // ---------- icons ----------

    private static readonly Dictionary<string, ImageSource?> Icons = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The launcher's icon as Windows shows it for its program (null when the launcher isn't installed). Read once, then kept.
    /// Call on the UI thread.
    /// </summary>
    public static ImageSource? Icon(string source)
    {
        if (Icons.TryGetValue(source, out var known)) return known;

        ImageSource? icon = null;
        if (Target(source) is { } target)
        {
            try { icon = ShellIcon(target, 64); }
            catch { /* no icon: the badge shows the launcher's name instead */ }
        }

        return Icons[source] = icon;
    }

    /// <summary>Windows' own picture for a file or a shell:AppsFolder app (the same one Explorer and Start show).</summary>
    private static BitmapSource? ShellIcon(string path, int size)
    {
        // (a "shell:AppsFolder\..." link is understood as it is)
        var factoryId = typeof(IShellItemImageFactory).GUID;
        SHCreateItemFromParsingName(path, IntPtr.Zero, ref factoryId, out var factory);
        try
        {
            if (factory.GetImage(new NativeSize { Width = size, Height = size }, IconOnly | BiggerSizeOk, out var bitmap) != 0 || bitmap == IntPtr.Zero)
                return null;

            try { return ToBitmapSource(bitmap); }
            finally { DeleteObject(bitmap); }
        }
        finally
        {
            Marshal.ReleaseComObject(factory);
        }
    }

    /// <summary>
    /// The shell's bitmap with its see-through parts kept (Imaging.CreateBitmapSourceFromHBitmap drops them and draws black).
    /// </summary>
    private static BitmapSource? ToBitmapSource(IntPtr bitmap)
    {
        var section = new DibSection();
        if (GetObject(bitmap, Marshal.SizeOf<DibSection>(), ref section) == 0 || section.Bits == IntPtr.Zero || section.BitsPixel != 32)
        {
            var plain = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            plain.Freeze();
            return plain;
        }

        var width = section.Width;
        var height = Math.Abs(section.Height);
        var stride = section.WidthBytes;
        var pixels = new byte[stride * height];
        Marshal.Copy(section.Bits, pixels, 0, pixels.Length);

        // a bottom-up bitmap (positive height in its header) is stored last row first
        if (section.HeaderHeight > 0)
        {
            var flipped = new byte[pixels.Length];
            for (var row = 0; row < height; row++)
                Buffer.BlockCopy(pixels, row * stride, flipped, (height - 1 - row) * stride, stride);
            pixels = flipped;
        }

        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, pixels, stride);
        image.Freeze();
        return image;
    }

    private const int BiggerSizeOk = 0x1;
    private const int IconOnly = 0x4;

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(NativeSize size, int flags, out IntPtr bitmap);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize
    {
        public int Width;
        public int Height;
    }

    /// <summary>DIBSECTION: a BITMAP followed by the BITMAPINFOHEADER (only the parts read here are named).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct DibSection
    {
        public int Type;
        public int Width;
        public int Height;
        public int WidthBytes;
        public ushort Planes;
        public ushort BitsPixel;
        public IntPtr Bits;
        public int HeaderSize;
        public int HeaderWidth;
        public int HeaderHeight;
        public ushort HeaderPlanes;
        public ushort HeaderBitCount;
        public int Compression;
        public int SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public int ClrUsed;
        public int ClrImportant;
        public int Mask0;
        public int Mask1;
        public int Mask2;
        public IntPtr Section;
        public int Offset;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid id,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory item);

    [DllImport("gdi32.dll")]
    private static extern int GetObject(IntPtr handle, int size, ref DibSection section);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);
}
