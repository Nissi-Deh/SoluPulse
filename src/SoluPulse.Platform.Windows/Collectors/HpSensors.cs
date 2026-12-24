using System.Management;
using System.Runtime.InteropServices;
using SoluPulse.Core.Collection;
using SoluPulse.Platform.Windows.Interop;

namespace SoluPulse.Platform.Windows.Collectors;

/// <summary>
/// Ventilateurs et températures des PC professionnels HP (ZBook, EliteBook, ProBook…), par l'interface publiée
/// du BIOS : la classe WMI HPBIOS_BIOSNumericSensor. Elle ne sait que lire, et c'est Windows qui interroge la
/// puce du fabricant. Réservée aux administrateurs : sans ces droits, elle paraît absente.
/// </summary>
internal static class HpSensors
{
    private const string Scope = @"\\.\root\HP\InstrumentedBIOS";
    private const string Query = "SELECT Name, BaseUnits, UnitModifier, CurrentReading FROM HPBIOS_BIOSNumericSensor";

    // Unités définies par la norme CIM (CIM_NumericSensor).
    private const ushort Celsius = 2;
    private const ushort Fahrenheit = 3;
    private const ushort RevolutionsPerMinute = 19;

    public sealed record Reading(string Name, bool IsFan, double Value);

    public static IReadOnlyList<Reading> Read()
    {
        try
        {
            return Wmi.Query(Scope, Query, TimeSpan.FromSeconds(10))
                .Select(s => Parse(Wmi.Get<string>(s, "Name"), Wmi.Get<ushort>(s, "BaseUnits"), Wmi.Get<int>(s, "UnitModifier"), s["CurrentReading"] is null ? null : Wmi.Get<uint>(s, "CurrentReading")))
                .OfType<Reading>()
                .ToList();
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException or InvalidCastException or FormatException or OverflowException)
        {
            return []; // Pas un PC professionnel HP, ou interface absente de ce BIOS.
        }
    }

    /// <summary>Une valeur impossible est écartée plutôt qu'affichée ; un ventilateur à 0 est à l'arrêt, c'est une mesure ; une valeur absente n'en est pas une.</summary>
    internal static Reading? Parse(string? name, ushort unit, int modifier, uint? raw)
    {
        if (string.IsNullOrWhiteSpace(name) || raw is not { } reading)
        {
            return null;
        }

        var value = reading * Math.Pow(10, modifier);
        return unit switch
        {
            RevolutionsPerMinute when value <= 20_000 => new Reading(name.Trim(), true, Math.Round(value)),
            Celsius when value is > 0 and < 125 => new Reading(name.Trim(), false, Math.Round(value, 1)),
            Fahrenheit when value is > 32 and < 257 => new Reading(name.Trim(), false, Math.Round((value - 32) / 1.8, 1)),
            _ => null,
        };
    }

    /// <summary>
    /// Seul le ventilateur du processeur compte pour la règle « processeur chaud et ventilateur lent ». Celui de la
    /// carte graphique s'arrête souvent au repos, et un ventilateur de boîtier peut manquer : ils ont leur propre nom.
    /// </summary>
    internal static string FanMetric(string name) =>
        (name.Contains("CPU", StringComparison.OrdinalIgnoreCase) ? "ventilateur"
            : name.Contains("GPU", StringComparison.OrdinalIgnoreCase) ? "ventilateur_gpu"
            : "ventilateur_boitier") + $".{MetricName.Segment("HP " + name)}.tours_min";

    internal static string Label(string name) => name switch
    {
        "CPU Fan" => "Ventilateur du processeur",
        "GPU Fan" => "Ventilateur de la carte graphique",
        "CPU Temperature" => "Processeur",
        "Discrete Graphics Temperature" => "Carte graphique",
        "Remote Temperature" => "Zone éloignée du processeur",
        "Local Temperature" => "Intérieur du boîtier",
        "Battery Temperature" => "Batterie",
        _ => name,
    };
}
