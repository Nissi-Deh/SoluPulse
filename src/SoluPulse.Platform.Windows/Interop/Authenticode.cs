using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace SoluPulse.Platform.Windows.Interop;

public enum SignatureState
{
    Valide,
    NonSigne,
    Invalide,
    Introuvable,

    /// <summary>La signature est bonne, mais impossible de savoir si le certificat a été révoqué.</summary>
    RevocationInconnue,
}

/// <summary>
/// Vérifie la signature numérique intégrée à un programme (WinVerifyTrust), sans interface. Internet n'est
/// contacté que sur demande, pour savoir si le certificat a été révoqué. Les fichiers de Windows signés par catalogue apparaissent « non signés » :
/// l'appelant les écarte d'abord par leur emplacement.
/// </summary>
public static partial class Authenticode
{
    private const uint UiNone = 2;
    private const uint RevokeNone = 0;
    private const uint RevokeWholeChain = 1;
    private const uint ChoiceFile = 1;
    private const uint StateVerify = 1;
    private const uint StateClose = 2;
    private const uint CacheOnlyUrlRetrieval = 0x1000;
    private const uint RevocationCheckChainExcludeRoot = 0x80;
    private const int RevocationFailure = unchecked((int)0x800B010E);
    private const int NoRevocationCheck = unchecked((int)0x80092012);
    private const int RevocationOffline = unchecked((int)0x80092013);
    private const int NoSignature = unchecked((int)0x800B0100);
    private const int SubjectFormUnknown = unchecked((int)0x800B0003);
    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    public static SignatureState Check(string path) => Check(path, online: false);

    /// <param name="path">Fichier à vérifier.</param>
    /// <param name="online">Interroge aussi l'autorité de certification : le certificat a pu être révoqué.</param>
    public static SignatureState Check(string path, bool online)
    {
        if (!File.Exists(path))
        {
            return SignatureState.Introuvable;
        }

        var pathPointer = Marshal.StringToHGlobalUni(path);
        var fileInfo = new FileInfoData { Size = (uint)Marshal.SizeOf<FileInfoData>(), FilePath = pathPointer };
        var filePointer = Marshal.AllocHGlobal(Marshal.SizeOf<FileInfoData>());
        try
        {
            Marshal.StructureToPtr(fileInfo, filePointer, false);
            var data = new TrustData
            {
                Size = (uint)Marshal.SizeOf<TrustData>(),
                UiChoice = UiNone,
                RevocationChecks = online ? RevokeWholeChain : RevokeNone,
                UnionChoice = ChoiceFile,
                File = filePointer,
                StateAction = StateVerify,
                ProviderFlags = online ? RevocationCheckChainExcludeRoot : CacheOnlyUrlRetrieval,
            };
            var result = WinVerifyTrust(-1, GenericVerifyV2, ref data);
            data.StateAction = StateClose;
            _ = WinVerifyTrust(-1, GenericVerifyV2, ref data);
            return result switch
            {
                0 => SignatureState.Valide,
                NoSignature or SubjectFormUnknown => SignatureState.NonSigne,
                RevocationFailure or NoRevocationCheck or RevocationOffline => SignatureState.RevocationInconnue,
                _ => SignatureState.Invalide,
            };
        }
        finally
        {
            Marshal.FreeHGlobal(filePointer);
            Marshal.FreeHGlobal(pathPointer);
        }
    }

    /// <summary>Le certificat qui a signé le fichier est au nom exact de cet éditeur (nom commun et organisation).</summary>
    public static bool IsSignedBy(string path, string publisher) => Signer(path) is { } name && IsNamed(name, publisher);

    /// <summary>
    /// Égalité stricte, attribut par attribut : chercher le nom dans le texte entier accepterait
    /// « CN=SignPath Foundation Fake » ou un nom d'éditeur glissé dans un autre champ.
    /// </summary>
    internal static bool IsNamed(X500DistinguishedName name, string expected)
    {
        var parts = name.EnumerateRelativeDistinguishedNames().ToList();
        return !parts.Exists(p => p.HasMultipleElements) && Only("2.5.4.3") && Only("2.5.4.10");

        bool Only(string oid) =>
            parts.Where(p => p.GetSingleElementType().Value == oid).Select(p => p.GetSingleElementValue()).ToList() is [var value]
            && string.Equals(value, expected, StringComparison.Ordinal);
    }

    private static X500DistinguishedName? Signer(string path)
    {
        try
        {
            // X509CertificateLoader ne sait pas lire le signataire Authenticode d'un fichier : cette méthode
            // reste la seule disponible, et la validité de la signature est vérifiée à part (Check).
#pragma warning disable SYSLIB0057
            using var signed = X509Certificate.CreateFromSignedFile(path);
            using var certificate = new X509Certificate2(signed);
#pragma warning restore SYSLIB0057
            return certificate.SubjectName;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoData
    {
        public uint Size;
        public nint FilePath;
        public nint File;
        public nint KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint Size;
        public nint PolicyCallbackData;
        public nint SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public nint File;
        public uint StateAction;
        public nint StateData;
        public nint UrlReference;
        public uint ProviderFlags;
        public uint UiContext;
        public nint SignatureSettings;
    }

    [LibraryImport("wintrust.dll")]
    private static partial int WinVerifyTrust(nint window, in Guid action, ref TrustData data);
}

