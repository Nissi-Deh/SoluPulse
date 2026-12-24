using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using SoluPulse.Desktop.Services;

namespace SoluPulse.Desktop.Tests;

public sealed class LocTests
{
    private static string Embedded()
    {
        using var stream = typeof(Loc).Assembly.GetManifestResourceStream("SoluPulse.Desktop.Assets.en.json")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [Fact]
    public void TheDictionaryIsEmbeddedAndConsistent()
    {
        var entries = JsonSerializer.Deserialize<Dictionary<string, string>>(Embedded())!;

        Assert.True(entries.Count > 1000);
        foreach (var (french, english) in entries)
        {
            var a = Regex.Matches(french, @"\{(\d+)\}").Select(m => m.Value).Order();
            var b = Regex.Matches(english, @"\{(\d+)\}").Select(m => m.Value).Order();
            Assert.True(a.SequenceEqual(b), french);
        }
    }

    [Fact]
    public void TranslatesExactTextsPatternsAndLines()
    {
        Loc.Load(Embedded());

        Assert.True(Loc.TryTranslate("Tableau de bord", out var dashboard));
        Assert.Equal("Dashboard", dashboard);
        Assert.True(Loc.TryTranslate("12 appareils trouvés, tous connus.", out var devices));
        Assert.Equal("12 devices found, all known.", devices);
        Assert.True(Loc.TryTranslate("Lecture : 1911 Mo/s · Écriture : 871 Mo/s", out var speed));
        Assert.Equal("Read: 1911 MB/s · Write: 871 MB/s", speed);
        Assert.True(Loc.TryTranslate("Disque système presque plein", out var rule));
        Assert.Equal("System disk almost full", rule);
        Assert.False(Loc.TryTranslate("Texte inconnu du dictionnaire", out var unknown));
        Assert.Equal("Texte inconnu du dictionnaire", unknown);
    }

    /// <summary>De vraies phrases de l'application, telles qu'elles sont assemblées : aucun morceau ne reste en français.</summary>
    [Theory]
    [InlineData("Risque faible · environ 4 min · annulable", "Risk low · about 4 min · reversible")]
    [InlineData("Risque moyen · environ 2 h · annulable · redémarrage requis · automatique", "Risk medium · about 2 h · reversible · restart needed · automatic")]
    [InlineData("Risque élevé · moins d'une minute", "Risk high · less than a minute")]
    [InlineData("Dernière mesure il y a 3 min · service 2.0.0", "Last measurement 3 min ago · service 2.0.0")]
    [InlineData("Dernière mesure à l'instant · service 2.0.0", "Last measurement just now · service 2.0.0")]
    [InlineData("jamais", "never")]
    [InlineData("Réparer les fichiers de Windows", "Repair the Windows files")]
    [InlineData("SoluPulse démarre encore. Réessayez dans quelques instants.", "SoluPulse is still starting. Try again in a moment.")]
    [InlineData("Score de santé : 84/100, en hausse de 6 points. Cette semaine : 3 problèmes détectés, 2 réglés, 1 correction réussie. À traiter : 2 alertes, dont 1 critique.", "Health score: 84/100, up by 6. This week: 3 problems found, 2 solved, 1 fix applied. To do: 2 alerts, including 1 critical.")]
    [InlineData("Score de santé : 97/100. Rien à signaler cette semaine. Aucun problème en cours.", "Health score: 97/100. Nothing to report this week. No ongoing problem.")]
    [InlineData("Aucune zone illisible. 500 Go lus · vitesse de lecture 32 Mo/s. Vitesse typique de l'USB 2 : branchez-le sur un port USB 3 (bleu ou marqué SS) avec un câble USB 3 si le disque le permet.", "No unreadable areas. 500 GB read · reading speed 32 MB/s. Typical USB 2 speed: plug it into a USB 3 port (blue or marked SS) with a USB 3 cable if the disk supports it.")]
    [InlineData("3 zone(s) illisible(s) sur le disque. Copiez vos fichiers sans attendre. 500 Go lus · vitesse de lecture 112 Mo/s (minimum 60 Mo/s).", "3 unreadable area(s) on the disk. Copy your files right away. 500 GB read · reading speed 112 MB/s (minimum 60 MB/s).")]
    [InlineData("Capacité réelle vérifiée : 64 Go écrits et relus sans erreur · écriture 40 Mo/s · lecture 90 Mo/s.", "Real capacity checked: 64 GB written and read back without errors · write 40 MB/s · read 90 MB/s.")]
    [InlineData("Samsung T7 · 500 Go · à réparer", "Samsung T7 · 500 GB · needs repair")]
    [InlineData("Windows 11 (version 10.0.22631) sur E:", "Windows 11 (version 10.0.22631) on E:")]
    [InlineData("2 barrettes sur 4 emplacements · jusqu'à 64 Go", "2 modules in 4 slots · up to 64 GB")]
    [InlineData("16 Go de mémoire DDR4", "16 GB of DDR4 memory")]
    [InlineData("2 alertes (critique)", "2 alerts (critical)")]
    [InlineData("Commencé il y a 3 min · durée habituelle : environ 4 min", "Started 3 min ago · usual duration: about 4 min")]
    [InlineData("Avancement : environ 40 %", "Progress: about 40 %")]
    [InlineData("Un ventilateur peut s'arrêter tant que le PC reste frais (processeur à 55 °C). Il doit repartir quand la température monte.", "A fan can stop while the PC stays cool (processor at 55 °C). It should start again when the temperature rises.")]
    [InlineData("2 fichiers cochés sur 12", "2 files ticked out of 12")]
    [InlineData("Corbeille vidée : 12 fichiers, 3 Go libérés. 3 fichiers n'ont pas pu être supprimés.", "Recycle Bin emptied: 12 files, 3 GB freed. 3 files could not be deleted.")]
    [InlineData("Démarrage BIOS (MBR) : fichiers recréés sur la partition réservée au système.", "BIOS (MBR) boot: files recreated on the System Reserved partition.")]
    [InlineData("Pilote installé : Intel Wi-Fi 6. Redémarrez le PC pour finir.", "Driver installed: Intel Wi-Fi 6. Restart the PC to finish.")]
    [InlineData("Bonne connexion. Le temps de réponse est élevé : les appels vidéo peuvent couper.", "Good connection. Latency is high: video calls may drop.")]
    [InlineData("Point de restauration créé.\nRedémarrez le PC pour terminer.", "Restore point created.\nRestart the PC to finish.")]
    public void RealSentencesAreFullyTranslated(string french, string expected)
    {
        Loc.Load(Embedded());

        Assert.True(Loc.TryTranslate(french, out var english));
        Assert.Equal(expected, english);
    }

    [Fact]
    public void ValuesCapturedByAPatternAreTranslatedWhenKnown()
    {
        Loc.Load("""{ "Risque {0} · {1}{2}": "Risk {0} · {1}{2}", "faible": "low" }""");

        Assert.True(Loc.TryTranslate("Risque faible · environ 5 min", out var text));
        Assert.StartsWith("Risk low · ", text, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryConnectionFailureIsTranslated()
    {
        Loc.Load(Embedded());

        foreach (var failure in new[] { ConnectionFailure.NotResponding, ConnectionFailure.AccessRefused, ConnectionFailure.From(new SoluPulse.Contracts.UntrustedServerException()) })
        {
            Assert.True(Loc.TryTranslate(failure.Message, out _), failure.Message);
            Assert.True(Loc.TryTranslate(failure.Label, out _), failure.Label);
        }

        Assert.True(Loc.TryTranslate("Score indisponible dans cette fenêtre", out _));
    }

    [Fact]
    public void FrenchStaysTheDefault()
    {
        Assert.Equal("fr", typeof(Loc).GetProperty("Language", BindingFlags.Public | BindingFlags.Static)!.GetValue(null));
        Assert.Equal("Tableau de bord", Loc.T("Tableau de bord"));
    }
}
