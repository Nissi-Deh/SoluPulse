# Modèles des avis de composants tiers

`COMPOSANTS-TIERS.txt`, installé dans le dossier `Licences` de SoluPulse, n'est pas versionné :
`build/generer-avis-tiers.ps1` le produit à chaque construction de l'installeur, à partir des composants
réellement publiés. Une copie versionnée serait fausse dès la première mise à jour de paquet.

Pour le lire sans construire l'installeur : publiez le service et l'application, puis lancez le script ;
ou ouvrez le dossier `Licences` d'une installation. Ce dossier `modeles` n'est pas installé.

## Contenu

| Fichier | Rôle |
|---|---|
| `en-tete.txt` | Début du fichier : SoluPulse, PawnIO, WiX |
| `composants.psd1` | Précisions pour les paquets qui ne disent pas tout |
| `spdx/` | Textes standards, pour les paquets qui déclarent une licence sans en joindre le texte |
| `complements/` | Avis publiés par les projets, mais absents de leur paquet NuGet |

## Provenance des textes

Copies exactes, à ne pas corriger ni reformuler. Relevées le 23 décembre 2026.

| Texte | Source |
|---|---|
| `spdx/*.txt` | `spdx/license-list-data`, commit `8ef412df51e71cd92dafdf837676973375627222`, dossier `text` |
| `Avalonia-NOTICE.txt` | `AvaloniaUI/Avalonia`, étiquette `11.3.8`, `NOTICE.md` |
| `LibreHardwareMonitor-THIRD-PARTY-NOTICES.txt` | `LibreHardwareMonitor/LibreHardwareMonitor`, étiquette `v0.9.6` |
| `SQLitePCLRaw-NOTICE.txt` | `ericsink/SQLitePCL.raw`, commit `cbca586f45c727531091be43f76924580769ca54`, `NOTICE.TXT` |
| `Mono-LICENSE.txt` | `mono/mono`, commit `12dd9040252e5b9c63b8df9ef53777eb01232405`, `LICENSE` (cible du lien de licence du paquet) |
| `CsWinRT-LICENSE.txt` | `microsoft/CsWinRT`, commit `8649ee3eeb2445ca2a36d80d878ef60b96a6c65d` (celui de `WinRT.Runtime.dll`), `LICENSE` |
| `Windows-SDK-license.txt` | <https://aka.ms/WinSDKLicenseURL> (lien de licence du paquet), RTF converti en texte brut |

## Quand le script échoue

- **Licence sans modèle** : ajoutez le texte officiel dans `spdx/<identifiant>.txt`, après avoir vérifié
  que la licence est compatible avec la GPL-3.0.
- **Paquet sans licence, ou avec un simple lien** : ajoutez le texte publié par le projet dans `complements/`
  et une entrée dans `composants.psd1`.
- **Avertissement de version** : vérifiez que le complément est toujours exact, puis mettez à jour `Version`.
