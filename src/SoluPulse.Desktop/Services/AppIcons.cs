using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace SoluPulse.Desktop.Services;

/// <summary>Image carrée d'une icône, quatre octets par pixel (bleu, vert, rouge, opacité non prémultipliée).</summary>
public sealed class IconPixels(int size, byte[] pixels)
{
    private IImage? _image;

    public int Size { get; } = size;

    public byte[] Pixels { get; } = pixels;

    /// <summary>Créée au premier affichage, puis gardée : la liste réutilise ses lignes en défilant.</summary>
    public IImage Image
    {
        get
        {
            if (_image is null)
            {
                var pin = GCHandle.Alloc(Pixels, GCHandleType.Pinned);
                try
                {
                    _image = new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Unpremul, pin.AddrOfPinnedObject(), new PixelSize(Size, Size), new Vector(96, 96), Size * 4);
                }
                finally
                {
                    pin.Free();
                }
            }

            return _image;
        }
    }
}

/// <summary>
/// La vraie icône d'un programme installé, lue avec les droits de l'utilisateur : celle qu'il déclare à Windows, sinon
/// celle de son exécutable principal, sinon celle gardée par Windows Installer. Les chemins viennent du registre, que
/// n'importe quel logiciel peut écrire : seuls les fichiers des disques de ce PC sont ouverts.
/// </summary>
public static partial class AppIcons
{
    private const int MaxFiles = 400;

    /// <summary>Fichier gardé dans le cloud (OneDrive) : l'ouvrir le téléchargerait.</summary>
    private const FileAttributes OnlyInTheCloud = (FileAttributes)0x400000 | FileAttributes.Offline;

    private static readonly string[] NotTheApp = ["unins", "setup", "install", "update", "crash", "helper", "elevate", "report", "squirrel", "service"];

    /// <param name="size">Côté voulu, en pixels de l'écran.</param>
    /// <returns><c>null</c> si aucune icône n'est lisible. Ne lève pas d'exception : une icône ne bloque jamais la page.</returns>
    public static IconPixels? Load(ProgramEntry entry, string key, int size)
    {
        try
        {
            foreach (var (path, index) in Sources(entry, key))
            {
                if (Extract(path, index, size) is { } icon)
                {
                    return icon;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            return null; // Dossier disparu ou illisible pendant la lecture.
        }

        return null;
    }

    /// <summary>Où chercher, dans l'ordre. L'icône d'un désinstalleur est souvent quelconque : elle passe en dernier.</summary>
    internal static IEnumerable<(string Path, int Index)> Sources(ProgramEntry entry, string key)
    {
        var declared = Parse(entry.Icon);
        var generic = declared is { } icon && Path.GetFileName(icon.Path).Contains("unins", StringComparison.OrdinalIgnoreCase);
        if (declared is { } own && !generic)
        {
            yield return own;
        }

        foreach (var program in MainPrograms(entry))
        {
            yield return (program, 0);
        }

        if (Guid.TryParseExact(key, "B", out _) && InstallerIcon(key) is { Length: > 0 } installer)
        {
            yield return (installer, 0);
        }

        if (declared is { } last && generic)
        {
            yield return last;
        }
    }

    /// <summary>« C:\App\app.exe,0 », « "C:\App\app.exe",-101 » ou « C:\App\app.ico ».</summary>
    internal static (string Path, int Index)? Parse(string? icon)
    {
        var text = Environment.ExpandEnvironmentVariables(icon?.Trim() ?? "");
        var index = 0;
        if (IconIndex().Match(text) is { Success: true } suffix)
        {
            _ = int.TryParse(suffix.Groups[1].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out index);
            text = text[..suffix.Index];
        }

        text = text.Trim().Trim('"');
        return text.Length == 0 ? null : (text, index);
    }

    /// <summary>
    /// Les exécutables les plus probables du dossier d'installation : ceux dont le nom ressemble à celui du programme,
    /// puis, à la racine seulement, le plus gros.
    /// </summary>
    internal static IReadOnlyList<string> MainPrograms(ProgramEntry entry)
    {
        var folder = entry.Location?.Trim().Trim('"').TrimEnd('\\', '/') ?? "";
        if (!LocalFile.IsOnThisPc(folder) || !Directory.Exists(folder))
        {
            return [];
        }

        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 1, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | OnlyInTheCloud };
        var programs = new DirectoryInfo(folder).EnumerateFiles("*.exe", options)
            .Take(MaxFiles)
            .Where(f => !NotTheApp.Any(n => f.Name.Contains(n, StringComparison.OrdinalIgnoreCase)))
            .Select(f => (f.FullName, f.Length, Root: string.Equals(f.DirectoryName, folder, StringComparison.OrdinalIgnoreCase), Likely: Resembles(Path.GetFileNameWithoutExtension(f.Name), entry.Name)))
            .ToList();
        return [.. programs
            .Where(p => p.Likely || p.Root)
            .OrderByDescending(p => p.Likely)
            .ThenByDescending(p => p.Root)
            .ThenByDescending(p => p.Length)
            .Take(3)
            .Select(p => p.FullName)];
    }

    internal static bool Resembles(string file, string name)
    {
        static string Letters(string text) => string.Concat(text.Where(char.IsLetterOrDigit)).ToUpperInvariant();
        var (stem, title) = (Letters(file), Letters(name));
        return stem.Length >= 3 && title.Length >= 3 && (title.Contains(stem, StringComparison.Ordinal) || stem.Contains(title, StringComparison.Ordinal));
    }

    /// <summary>Lit une icône dans un .exe, un .dll ou un .ico de ce PC, à la taille demandée.</summary>
    internal static IconPixels? Extract(string path, int index, int size)
    {
        if (!LocalFile.IsOnThisPc(path) || !File.Exists(path) || (File.GetAttributes(path) & OnlyInTheCloud) != 0)
        {
            return null;
        }

        nint icon = 0;
        try
        {
            size = Math.Clamp(size, 16, 256);
            return SHDefExtractIcon(path, index, 0, out icon, 0, (uint)size) == 0 && icon != 0 ? Read(icon) : null;
        }
        finally
        {
            if (icon != 0)
            {
                DestroyIcon(icon);
            }
        }
    }

    private static unsafe IconPixels? Read(nint icon)
    {
        if (!GetIconInfo(icon, out var info))
        {
            return null;
        }

        var screen = GetDC(0);
        try
        {
            if (info.Color == 0 || screen == 0 || GetObject(info.Color, sizeof(BitmapObject), out var bitmap) == 0
                || bitmap.Width is <= 0 or > 256 || bitmap.Height != bitmap.Width)
            {
                return null;
            }

            var size = bitmap.Width;
            if (Bits(screen, info.Color, size) is not { } pixels)
            {
                return null;
            }

            // Une icône ancienne n'a pas d'opacité : c'est son masque qui dit où elle est transparente.
            if (!HasOpacity(pixels))
            {
                var mask = Bits(screen, info.Mask, size);
                for (var i = 0; i < pixels.Length; i += 4)
                {
                    pixels[i + 3] = mask is not null && mask[i] != 0 ? (byte)0 : (byte)255;
                }
            }

            return new IconPixels(size, pixels);
        }
        finally
        {
            if (screen != 0)
            {
                _ = ReleaseDC(0, screen);
            }

            if (info.Color != 0)
            {
                DeleteObject(info.Color);
            }

            if (info.Mask != 0)
            {
                DeleteObject(info.Mask);
            }
        }
    }

    private static bool HasOpacity(byte[] pixels)
    {
        for (var i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] != 0)
            {
                return true;
            }
        }

        return false;
    }

    private static unsafe byte[]? Bits(nint screen, nint bitmap, int size)
    {
        // Hauteur négative : la première ligne du tableau est celle du haut. La place après l'en-tête sert aux masques.
        var header = stackalloc int[10 + 256];
        new Span<int>(header, 10 + 256).Clear();
        header[0] = 40;
        header[1] = size;
        header[2] = -size;
        header[3] = 1 | (32 << 16);
        var pixels = new byte[size * size * 4];
        fixed (byte* start = pixels)
        {
            return GetDIBits(screen, bitmap, 0, (uint)size, start, header, 0) == size ? pixels : null;
        }
    }

    private static unsafe string? InstallerIcon(string product)
    {
        var length = 1024u;
        var buffer = stackalloc char[(int)length];
        return MsiGetProductInfo(product, "ProductIcon", buffer, ref length) == 0 ? new string(buffer, 0, (int)length) : null;
    }

    [GeneratedRegex(@"\s*,\s*(-?\d{1,9})\s*\z")]
    private static partial Regex IconIndex();

    [LibraryImport("shell32.dll", EntryPoint = "SHDefExtractIconW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHDefExtractIcon(string file, int index, uint flags, out nint large, nint small, uint size);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint icon);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetIconInfo(nint icon, out IconInfo info);

    [LibraryImport("user32.dll")]
    private static partial nint GetDC(nint window);

    [LibraryImport("user32.dll")]
    private static partial int ReleaseDC(nint window, nint context);

    [LibraryImport("gdi32.dll", EntryPoint = "GetObjectW")]
    private static partial int GetObject(nint handle, int size, out BitmapObject bitmap);

    [LibraryImport("gdi32.dll")]
    private static unsafe partial int GetDIBits(nint context, nint bitmap, uint start, uint lines, byte* bits, int* header, uint usage);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint handle);

    [LibraryImport("msi.dll", EntryPoint = "MsiGetProductInfoW", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial uint MsiGetProductInfo(string product, string property, char* value, ref uint length);

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        public int IsIcon;
        public uint HotspotX;
        public uint HotspotY;
        public nint Mask;
        public nint Color;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapObject
    {
        public int Type;
        public int Width;
        public int Height;
        public int WidthBytes;
        public ushort Planes;
        public ushort BitsPixel;
        public nint Bits;
    }
}
