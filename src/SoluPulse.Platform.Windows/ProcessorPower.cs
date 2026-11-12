using System.Runtime.InteropServices;
using SoluPulse.Core.Power;
using SoluPulse.Platform.Windows.Interop;

namespace SoluPulse.Platform.Windows;

/// <summary>
/// Lit et écrit le turbo et la préférence économie/vitesse du processeur dans le mode d'alimentation
/// actif de Windows (les mêmes réglages que « powercfg »), puis réapplique le mode pour qu'ils prennent
/// effet tout de suite. Aucun redémarrage n'est nécessaire.
/// </summary>
public static partial class ProcessorPower
{
    private static readonly Guid ProcessorGroup = new("54533251-82be-4824-96c1-47b60b740d00");
    private static readonly Guid BoostMode = new("be337238-0d82-4146-a960-4f3749d470c7");
    private static readonly Guid Preference = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6863");

    /// <summary>Réglages actuels, ou null si Windows ne les expose pas sur ce PC.</summary>
    public static ProcessorSettings? Read()
    {
        if (NativeMethods.GetActivePowerScheme() is not { } scheme)
        {
            return null;
        }

        return PowerReadACValueIndex(0, scheme, ProcessorGroup, BoostMode, out var boostAc) == 0
            && PowerReadDCValueIndex(0, scheme, ProcessorGroup, BoostMode, out var boostDc) == 0
            && PowerReadACValueIndex(0, scheme, ProcessorGroup, Preference, out var preferenceAc) == 0
            && PowerReadDCValueIndex(0, scheme, ProcessorGroup, Preference, out var preferenceDc) == 0
                ? new ProcessorSettings(boostAc, boostDc, preferenceAc, preferenceDc)
                : null;
    }

    /// <summary>Écrit les réglages dans le mode d'alimentation actif et les applique.</summary>
    public static void Write(ProcessorSettings settings)
    {
        if (NativeMethods.GetActivePowerScheme() is not { } scheme)
        {
            throw new InvalidOperationException("Mode d'alimentation de Windows introuvable.");
        }

        Check(PowerWriteACValueIndex(0, scheme, ProcessorGroup, BoostMode, settings.BoostAc));
        Check(PowerWriteDCValueIndex(0, scheme, ProcessorGroup, BoostMode, settings.BoostDc));
        Check(PowerWriteACValueIndex(0, scheme, ProcessorGroup, Preference, settings.PreferenceAc));
        Check(PowerWriteDCValueIndex(0, scheme, ProcessorGroup, Preference, settings.PreferenceDc));
        Check(NativeMethods.PowerSetActiveScheme(0, scheme));

        static void Check(uint error)
        {
            if (error != 0)
            {
                throw new InvalidOperationException($"Windows a refusé le réglage du processeur (erreur {error}).");
            }
        }
    }

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerReadACValueIndex(nint rootPowerKey, in Guid scheme, in Guid subGroup, in Guid setting, out uint value);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerReadDCValueIndex(nint rootPowerKey, in Guid scheme, in Guid subGroup, in Guid setting, out uint value);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerWriteACValueIndex(nint rootPowerKey, in Guid scheme, in Guid subGroup, in Guid setting, uint value);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerWriteDCValueIndex(nint rootPowerKey, in Guid scheme, in Guid subGroup, in Guid setting, uint value);
}
