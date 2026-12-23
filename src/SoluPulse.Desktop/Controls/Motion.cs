using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace SoluPulse.Desktop.Controls;

/// <summary>
/// Animations autorisées ou non. SoluPulse suit le réglage de Windows « Effets d'animation »
/// (Paramètres, Accessibilité, Effets visuels) ; il est relu chaque fois que la fenêtre revient au premier plan.
/// </summary>
public static partial class Motion
{
    private const uint GetClientAreaAnimation = 0x1042;

    public static bool Enabled { get; private set; } = Read();

    public static event EventHandler? Changed;

    /// <summary>Pose ou retire la classe « anime » de la fenêtre, dont dépendent toutes les transitions (Styles/Mouvement.axaml).</summary>
    public static void Follow(Window window)
    {
        void Update(object? sender, EventArgs e) => window.Classes.Set("anime", Enabled);
        Update(null, EventArgs.Empty);
        Changed += Update;
        window.Closed += (_, _) => Changed -= Update;
    }

    public static void Refresh() => Apply(Read());

    internal static void Apply(bool enabled)
    {
        if (Enabled != enabled)
        {
            Enabled = enabled;
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    private static bool Read() => !SystemParametersInfo(GetClientAreaAnimation, 0, out var enabled, 0) || enabled != 0;

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfo(uint action, uint parameter, out int value, uint update);
}
