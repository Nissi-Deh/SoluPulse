# Précisions sur les paquets dont le contenu ne suffit pas à établir l'avis de licence.
# Lu par build/generer-avis-tiers.ps1. Pour chaque paquet, toutes les clés sont facultatives :
#   Licence  : nom de la licence quand le .nuspec ne donne qu'un fichier ou un lien
#   Fichiers : textes de complements\ à joindre (ils valent licence si le paquet n'en déclare pas)
#   Version  : version pour laquelle le complément a été relevé ; une autre version livrée déclenche un avertissement
#   Note     : précision affichée avec le composant
# Provenance des textes : voir LISEZMOI.md. Ne jamais écrire un texte de licence de mémoire.
@{
    'Avalonia' = @{
        Version  = '11.3.8'
        Fichiers = @('Avalonia-NOTICE.txt')
        Note     = "Le texte joint couvre le code tiers repris dans l'ensemble des bibliothèques Avalonia."
    }
    'Avalonia.Angle.Windows.Natives' = @{
        Licence = 'BSD-3-Clause (projet ANGLE)'
    }
    'DiskInfoToolkit' = @{
        Version = '1.1.2'
        Note    = "Contient les bases pci.ids (Martin Mares et Albert Pool, https://pci-ids.ucw.cz) et usb.ids (Stephen J. Gowdy, http://www.linux-usb.org/usb-ids.html), toutes deux sous GPL version 2 ou ultérieure, au choix BSD à 3 clauses. SoluPulse les redistribue sous GPL (texte : SoluPulse-GPL-3.0.txt)."
    }
    'HidSharp' = @{
        Licence = 'Apache-2.0'
    }
    'LibreHardwareMonitorLib' = @{
        Version  = '0.9.6'
        Fichiers = @('LibreHardwareMonitor-THIRD-PARTY-NOTICES.txt')
        Note     = "Contient les modules PawnIO signés, version 0.1.6, sous LGPL-2.1 (sources : https://github.com/namazso/PawnIO.Modules/releases/tag/0.1.6)."
    }
    'Microsoft.NETCore.App.Runtime.win-x64' = @{
        Note = "Runtime .NET embarqué. Les lanceurs SoluPulse.Agent.exe et SoluPulse.Desktop.exe proviennent du même projet, sous la même licence."
    }
    'Microsoft.Windows.SDK.NET.Ref' = @{
        Licence  = 'Termes du SDK Windows (Microsoft) ; MIT pour WinRT.Runtime.dll (C#/WinRT)'
        Fichiers = @('Windows-SDK-license.txt', 'CsWinRT-LICENSE.txt')
        Note     = "Accès aux API de Windows depuis .NET. Ces termes ne sont pas ceux d'une licence libre."
    }
    'Mono.Posix.NETStandard' = @{
        Licence  = 'MIT, avec du code tiers BSD (licence du projet Mono)'
        Version  = '1.0.0'
        Fichiers = @('Mono-LICENSE.txt')
        Note     = "Le texte joint est celui que le paquet désigne ; il couvre tout le projet Mono, donc aussi du code non livré ici."
    }
    'HarfBuzzSharp.NativeAssets.Win32' = @{
        Note = "Contient HarfBuzz (« Old MIT ») ; son avis figure dans les avis de tiers joints."
    }
    'SkiaSharp.NativeAssets.Win32' = @{
        Note = "Contient Skia (BSD-3-Clause) ; son avis figure dans les avis de tiers joints."
    }
    'SQLitePCLRaw.lib.e_sqlite3' = @{
        Version  = '2.1.13'
        Fichiers = @('SQLitePCLRaw-NOTICE.txt')
        Note     = "Contient SQLite, placé dans le domaine public (https://www.sqlite.org/copyright.html)."
    }
}
