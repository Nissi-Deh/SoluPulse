using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;

namespace SoluPulse.Platform.Windows.Interop;

/// <summary>
/// Opérations sur les fichiers pour un service SYSTEM qui travaille dans des dossiers où un utilisateur
/// peut écrire. Entre la lecture d'un chemin et son utilisation, l'utilisateur peut remplacer un dossier
/// par une jonction vers C:\Windows : le service agirait alors là-bas avec tous les droits.
///
/// Chaque opération ouvre donc l'objet d'abord, demande à Windows où il se trouve vraiment, et n'agit que
/// si c'est l'endroit prévu, toujours à travers ce même handle. Ce qui a été vérifié est ce qui est modifié.
/// </summary>
internal static unsafe partial class SafeFiles
{
    private const uint AccessDelete = 0x00010000;
    private const uint AccessListDirectory = 0x0001;
    private const uint AccessReadData = 0x0001;
    private const uint AccessWriteData = 0x0002;
    private const uint AccessReadAttributes = 0x0080;
    private const uint AccessWriteAttributes = 0x0100;
    private const uint AccessReadControl = 0x00020000;
    private const uint AccessWriteDac = 0x00040000;
    private const uint ShareAll = 7;
    private const uint ShareReadWrite = 3;
    private const uint OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint BackupSemantics = 0x02000000;
    private const uint VolumeNameGuid = 1;
    private const string VolumePrefix = @"\\?\Volume{";

    private const int FileExists = unchecked((int)0x80070050);
    private const int AlreadyExists = unchecked((int)0x800700B7);

    private const int FileBasicInfo = 0;
    private const int FileDispositionInfo = 4;
    private const int FileDispositionInfoEx = 21;
    private const uint DispositionDelete = 0x1;
    private const uint DispositionPosix = 0x2;
    private const uint DispositionIgnoreReadOnly = 0x10;
    private const uint DaclSecurityInformation = 4;
    private const uint ProtectedDaclSecurityInformation = 0x80000000;

    /// <summary>
    /// Supprime un fichier, ou un dossier vide, seulement s'il se trouve réellement à ce chemin. Faux
    /// s'il est utilisé, absent, non vide, ou si le chemin passe par un lien.
    /// </summary>
    public static bool Delete(string path)
    {
        using var handle = Open(path, AccessDelete | AccessReadAttributes | AccessWriteAttributes, ShareAll);
        return !handle.IsInvalid && IsAt(handle, path) && Delete(handle);
    }

    /// <summary>
    /// Garde un dossier ouvert pour empêcher qu'il soit renommé ou supprimé. <c>null</c> si ce n'est pas un
    /// vrai dossier à cet endroit (lien, jonction).
    /// </summary>
    public static SafeFileHandle? Pin(string directory)
    {
        // Sans droit de lecture demandé, Windows ne tient pas compte du partage et laisserait renommer le dossier.
        var handle = Open(directory, AccessListDirectory | AccessReadAttributes, ShareReadWrite);
        if (!handle.IsInvalid && IsAt(handle, directory)
            && GetFileInformationByHandle(handle, out var information)
            && ((FileAttributes)information.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory)
        {
            return handle;
        }

        handle.Dispose();
        return null;
    }

    /// <summary>Vrai si ce chemin existe et ne passe par aucun lien.</summary>
    public static bool IsGenuine(string path)
    {
        using var handle = Open(path, AccessReadAttributes, ShareAll);
        return !handle.IsInvalid && IsAt(handle, path)
            && GetFileInformationByHandle(handle, out var information)
            && ((FileAttributes)information.Attributes & FileAttributes.ReparsePoint) == 0;
    }

    /// <summary>
    /// Lit un fichier en entier. <c>null</c> s'il est absent, illisible, plus gros que la limite, ou si le
    /// chemin passe par un lien.
    /// </summary>
    public static byte[]? Read(string path, int maximum)
    {
        try
        {
            using var handle = OpenRead(path);
            if (handle is null || RandomAccess.GetLength(handle) is var length && length > maximum)
            {
                return null;
            }

            var content = new byte[length];
            var read = 0;
            while (read < content.Length && RandomAccess.Read(handle, content.AsSpan(read), read) is > 0 and var count)
            {
                read += count;
            }

            return read == content.Length ? content : content[..read];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Ouvre un fichier en lecture, même utilisé par un autre programme ; <c>null</c> si le chemin passe par un lien.</summary>
    public static SafeFileHandle? OpenRead(string path)
    {
        if (LocalPaths.HasLink(path) != false)
        {
            return null;
        }

        var handle = Open(path, AccessReadData | AccessReadAttributes, ShareAll);
        if (IsPlainFile(handle, path))
        {
            return handle;
        }

        handle.Dispose();
        return null;
    }

    /// <summary>
    /// Remplace le contenu d'un fichier, ou le crée s'il n'existe plus. Le fichier est vérifié une fois
    /// ouvert, puis écrit à travers ce même handle.
    /// </summary>
    public static void Write(string path, ReadOnlySpan<byte> content)
    {
        using var handle = LocalPaths.HasLink(path) switch
        {
            false => Open(path, AccessReadData | AccessWriteData | AccessReadAttributes, 0),
            null when LocalPaths.IsDirectory(Path.GetDirectoryName(path)!) => CreateNew(path, FileOptions.None, 0),
            _ => throw new IOException($"Le dossier de {Path.GetFileName(path)} est absent ou est un lien : opération arrêtée."),
        };
        if (!IsPlainFile(handle, path, onlyName: true))
        {
            throw new IOException($"{Path.GetFileName(path)} est utilisé par un autre programme ou est un lien : opération arrêtée.");
        }

        RandomAccess.Write(handle, content, 0);
        RandomAccess.SetLength(handle, content.Length);
        RandomAccess.FlushToDisk(handle);
    }

    /// <summary>
    /// Copie un fichier vers un fichier neuf, en vérifiant les deux une fois ouverts. Faux si la source est
    /// absente, est un lien ou dépasse la limite ; une copie incomplète est supprimée.
    /// </summary>
    public static bool Copy(string source, string destination, long maximum = long.MaxValue)
    {
        using var input = OpenRead(source);
        if (input is null || RandomAccess.GetLength(input) > maximum)
        {
            return false;
        }

        try
        {
            using var output = CreateNew(destination, FileOptions.None, 0);
            var buffer = new byte[1 << 20];
            long offset = 0;
            for (int read; (read = RandomAccess.Read(input, buffer, offset)) > 0; offset += read)
            {
                if (offset + read > maximum)
                {
                    throw new IOException($"{Path.GetFileName(source)} a grossi pendant la copie : opération arrêtée.");
                }

                RandomAccess.Write(output, buffer.AsSpan(0, read), offset);
            }

            return true;
        }
        catch (IOException ex) when (ex.HResult is not (AlreadyExists or FileExists))
        {
            Delete(destination);
            throw;
        }
    }

    /// <param name="onlyName">Refuse aussi un fichier qui a un autre nom ailleurs (lien physique) : y écrire modifierait l'autre.</param>
    private static bool IsPlainFile(SafeFileHandle handle, string path, bool onlyName = false) =>
        !handle.IsInvalid && IsAt(handle, path)
        && GetFileInformationByHandle(handle, out var information)
        && (!onlyName || information.Links <= 1)
        && ((FileAttributes)information.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;

    /// <summary>
    /// Crée un fichier neuf et vérifie qu'il est bien à l'endroit demandé avant d'y écrire quoi que ce soit.
    /// S'il a été créé ailleurs, il est supprimé tout de suite et l'opération échoue.
    /// </summary>
    public static SafeFileHandle CreateNew(string path, FileOptions options, long length)
    {
        // Suppression partagée : le fichier créé au mauvais endroit peut être supprimé sans être fermé.
        var handle = File.OpenHandle(path, FileMode.CreateNew, FileAccess.Write, FileShare.Delete, options);
        try
        {
            if (!IsAt(handle, path))
            {
                DeleteAt(FinalPath(handle));
                throw new IOException($"Le dossier de {Path.GetFileName(path)} a été remplacé par un lien : opération arrêtée.");
            }

            if (length > 0)
            {
                RandomAccess.SetLength(handle, length);
            }

            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Crée les dossiers manquants un par un en vérifiant chacun, puis donne au dernier les droits demandés
    /// (et eux seuls), à travers le handle vérifié.
    /// </summary>
    public static void CreateDirectory(string path, DirectorySecurity security)
    {
        CreateDirectory(path);
        using var handle = Open(path, AccessReadAttributes | AccessReadControl | AccessWriteDac, ShareReadWrite);
        if (handle.IsInvalid || !IsAt(handle, path))
        {
            throw new IOException($"{path} a changé pendant l'opération.");
        }

        if (!SetKernelObjectSecurity(handle, DaclSecurityInformation | ProtectedDaclSecurityInformation, security.GetSecurityDescriptorBinaryForm()))
        {
            throw new IOException($"Droits d'accès de {path} non appliqués.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }
    }

    /// <summary>Crée les dossiers manquants un par un ; s'arrête au premier qui est un lien, sans rien créer derrière.</summary>
    public static void CreateDirectory(string path)
    {
        var root = Path.GetPathRoot(path)!;
        var current = root;
        foreach (var segment in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            Directory.CreateDirectory(current);
            if (!IsGenuine(current))
            {
                throw new IOException($"{current} est un lien vers un autre dossier : opération arrêtée.");
            }
        }
    }

    /// <summary>
    /// Compare l'emplacement réel d'un objet ouvert au chemin demandé. Les noms courts (NISSID~1) sont
    /// d'abord convertis en noms longs ; cette conversion ne suit pas les liens. Une partition sans lettre est
    /// désignée par son identifiant (\\?\Volume{…}\).
    /// </summary>
    internal static bool IsAt(SafeFileHandle handle, string path)
    {
        var byVolume = path.StartsWith(VolumePrefix, StringComparison.OrdinalIgnoreCase);
        var expected = LongPath(Path.GetFullPath(path));
        return FinalPath(handle, byVolume ? VolumeNameGuid : 0) is { } actual
            && string.Equals(actual, Path.TrimEndingDirectorySeparator(byVolume && expected.StartsWith(@"\\?\", StringComparison.Ordinal) ? expected[4..] : expected), StringComparison.OrdinalIgnoreCase);
    }

    private static SafeFileHandle Open(string path, uint access, uint share) =>
        CreateFile(Extended(path), access, share, 0, OpenExisting, OpenReparsePoint | BackupSemantics, 0);

    private static bool Delete(SafeFileHandle handle)
    {
        // Suppression POSIX (Windows 10 1809) : le nom disparaît tout de suite, même en lecture seule.
        var flags = DispositionDelete | DispositionPosix | DispositionIgnoreReadOnly;
        if (SetFileInformationByHandle(handle, FileDispositionInfoEx, &flags, sizeof(uint)))
        {
            return true;
        }

        // FAT32 et exFAT ne connaissent que la suppression classique, refusée en lecture seule.
        var basic = new BasicInfo { Attributes = (uint)FileAttributes.Normal };
        _ = SetFileInformationByHandle(handle, FileBasicInfo, &basic, (uint)sizeof(BasicInfo));
        byte delete = 1;
        return SetFileInformationByHandle(handle, FileDispositionInfo, &delete, sizeof(byte));
    }

    private static void DeleteAt(string? actualPath)
    {
        if (actualPath is not null)
        {
            Delete(actualPath);
        }
    }

    private static string? FinalPath(SafeFileHandle handle, uint nameKind = 0)
    {
        var buffer = new char[512];
        while (true)
        {
            uint length;
            fixed (char* pointer = buffer)
            {
                length = GetFinalPathNameByHandle(handle, pointer, (uint)buffer.Length, nameKind);
            }

            if (length == 0)
            {
                return null;
            }

            if (length < buffer.Length)
            {
                var text = new string(buffer, 0, (int)length);
                return Path.TrimEndingDirectorySeparator(
                    text.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + text[8..]
                    : text.StartsWith(@"\\?\", StringComparison.Ordinal) ? text[4..]
                    : text);
            }

            buffer = new char[length + 1];
        }
    }

    private static string LongPath(string path)
    {
        if (!path.Contains('~', StringComparison.Ordinal))
        {
            return path;
        }

        var buffer = new char[32768];
        uint length;
        fixed (char* pointer = buffer)
        {
            length = GetLongPathName(Extended(path), pointer, (uint)buffer.Length);
        }

        if (length == 0 || length >= buffer.Length)
        {
            return path;
        }

        var text = new string(buffer, 0, (int)length);
        return text.StartsWith(@"\\?\", StringComparison.Ordinal) ? text[4..] : text;
    }

    /// <summary>Le préfixe \\?\ accepte les chemins de plus de 260 caractères.</summary>
    private static string Extended(string path)
    {
        var full = Path.GetFullPath(path);
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? full : @"\\?\" + full;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleInformation
    {
        public uint Attributes;
        public fixed uint Times[6];
        public uint VolumeSerial;
        public uint SizeHigh;
        public uint SizeLow;
        public uint Links;
        public uint IndexHigh;
        public uint IndexLow;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static partial uint GetFinalPathNameByHandle(SafeFileHandle handle, char* path, uint length, uint flags);

    [LibraryImport("kernel32.dll", EntryPoint = "GetLongPathNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetLongPathName(string shortPath, char* longPath, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleInformation information);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle handle, int kind, void* information, uint size);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetKernelObjectSecurity(SafeFileHandle handle, uint information, byte[] descriptor);
}
