<#
.SYNOPSIS
    Produit COMPOSANTS-TIERS.txt : les avis de copyright et les licences des composants livrés avec SoluPulse.

.DESCRIPTION
    La liste vient des fichiers *.deps.json du service et de l'application, écrits par le SDK .NET : ils
    recensent exactement les bibliothèques livrées pour win-x64, y compris les bibliothèques natives et le
    runtime .NET. Les paquets de test, d'analyse et de compilation n'y figurent pas.

    Pour chaque paquet, le script lit le .nuspec dans le cache NuGet local et recopie les fichiers de licence
    et d'avis du paquet. À défaut, il prend le texte standard de la licence déclarée dans
    installer\licences\modeles. Un même texte n'est écrit qu'une fois. Aucun accès réseau.

    Le script échoue si un composant livré n'a pas de licence identifiable.

.PARAMETER Controle
    Vérifie les licences sur la sortie de compilation (src\*\bin), sans rien écrire. Pour la CI : pas besoin
    de publier. Le runtime .NET n'y figure pas ; il est contrôlé à la construction de l'installeur.

.EXAMPLE
    ./build/generer-avis-tiers.ps1
    Après la publication dans artifacts\publish : écrit installer\licences\COMPOSANTS-TIERS.txt.

.EXAMPLE
    ./build/generer-avis-tiers.ps1 -Controle -Configuration Release
#>
[CmdletBinding()]
param(
    [switch]$Controle,
    [string]$Configuration = "Release",
    # Fichiers *.deps.json à lire ; par défaut, ceux de la publication ou, avec -Controle, de la compilation
    [string[]]$DepsJson,
    [string]$Sortie,
    [string]$CachePaquets
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$modeles = Join-Path $root "installer\licences\modeles"
if (-not $Sortie) { $Sortie = Join-Path $root "installer\licences\COMPOSANTS-TIERS.txt" }
if (-not $CachePaquets) {
    $CachePaquets = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE ".nuget\packages" }
}

$projets = [ordered]@{ "SoluPulse.Agent" = "Agent"; "SoluPulse.Desktop" = "App" }
$roles = @{ "SoluPulse.Agent" = "service"; "SoluPulse.Desktop" = "application" }

if (-not $DepsJson) {
    $DepsJson = foreach ($projet in $projets.Keys) {
        if ($Controle) {
            $dossier = Join-Path $root "src\$projet\bin\$Configuration"
            # Le plus récent : un ancien framework cible peut laisser un dossier périmé.
            $fichier = Get-ChildItem $dossier -Recurse -Filter "$projet.deps.json" -ErrorAction SilentlyContinue |
                Sort-Object LastWriteTime -Descending | Select-Object -First 1
            if (-not $fichier) { throw "$projet.deps.json introuvable dans $dossier : compilez d'abord la solution en $Configuration." }
            $fichier.FullName
        } else {
            Join-Path $root "artifacts\publish\$($projets[$projet])\$projet.deps.json"
        }
    }
}

# PowerShell 7 ne connaît Windows-1252 qu'avec ce fournisseur ; Windows PowerShell le connaît d'office.
if ($PSVersionTable.PSEdition -eq "Core") { [Text.Encoding]::RegisterProvider([Text.CodePagesEncodingProvider]::Instance) }

# Texte d'un fichier : UTF-8, ou Windows-1252 pour un vieil avis qui n'est pas en UTF-8 valide.
function Read-Texte([string]$Chemin) {
    $octets = [IO.File]::ReadAllBytes($Chemin)
    try {
        $texte = (New-Object Text.UTF8Encoding($false, $true)).GetString($octets)
    } catch {
        $texte = [Text.Encoding]::GetEncoding(1252).GetString($octets)
    }
    return $texte.TrimStart([char]0xFEFF).Replace("`r`n", "`n").Replace("`r", "`n").Trim("`n")
}

# Composants livrés : ceux qui apportent au moins un fichier (les métapaquets n'en apportent aucun).
function Get-Composants([string]$Chemin) {
    if (-not (Test-Path -LiteralPath $Chemin)) { throw "$Chemin introuvable : publiez d'abord le service et l'application." }
    $deps = [IO.File]::ReadAllText($Chemin) | ConvertFrom-Json
    $cible = $deps.runtimeTarget.name
    if ($cible -notmatch '/win-x64$') { throw "$Chemin : cible win-x64 attendue, « $cible » trouvée." }

    foreach ($entree in $deps.targets.$cible.PSObject.Properties) {
        $type = $deps.libraries.($entree.Name).type
        $id, $version = $entree.Name -split '/', 2
        if ($type -eq "project") { continue }
        if ($type -eq "runtimepack") {
            $id = $id -replace '^runtimepack\.', ''
        } elseif ($type -eq "package") {
            $fichiers = "runtime", "native", "resources", "runtimeTargets" | Where-Object { $entree.Value.$_ }
            if (-not $fichiers) { continue }
        } else {
            throw "$Chemin : « $($entree.Name) » est livré sans passer par un paquet NuGet (type $type). Sa licence ne peut pas être établie."
        }
        [pscustomobject]@{ Id = $id; Version = $version }
    }
}

function Get-Valeur($Metadata, [string]$Nom) {
    $noeud = $Metadata.SelectSingleNode("*[local-name()='$Nom']")
    if ($noeud) { return $noeud.InnerText.Trim() }
    return ""
}

# --- Inventaire ---------------------------------------------------------------------------------

$composants = @{}
foreach ($chemin in $DepsJson) {
    $projet = [IO.Path]::GetFileName($chemin) -replace '\.deps\.json$', ''
    $role = if ($roles[$projet]) { $roles[$projet] } else { $projet }
    $livres = @(Get-Composants $chemin)
    if (-not $Controle -and -not ($livres | Where-Object { $_.Id -like "Microsoft.NETCore.App.Runtime.*" })) {
        throw "$chemin ne contient pas le runtime .NET : l'installeur attend une publication autonome (--self-contained true)."
    }
    foreach ($livre in $livres) {
        $cle = "$($livre.Id)/$($livre.Version)"
        if (-not $composants.ContainsKey($cle)) {
            $composants[$cle] = [pscustomobject]@{
                Id = $livre.Id; Version = $livre.Version; Roles = New-Object Collections.Generic.List[string]
                Licence = ""; Copyright = ""; Auteurs = ""; Sources = ""; Commit = ""; Note = ""
                Textes = New-Object Collections.Generic.List[object]
            }
        }
        $composants[$cle].Roles.Add($role)
    }
}
$composants = @($composants.Values | Sort-Object Id, Version)

# --- Licences -----------------------------------------------------------------------------------

$precisions = Import-PowerShellDataFile (Join-Path $modeles "composants.psd1")
$problemes = New-Object Collections.Generic.List[string]
# Textes distincts, dans l'ordre d'apparition. Titre, contenu, et composants pour un texte standard.
$textes = New-Object Collections.Generic.List[object]

function Add-Texte($Composant, [string]$Titre, [string]$Contenu, [bool]$Standard) {
    $texte = $textes | Where-Object { $_.Contenu -ceq $Contenu } | Select-Object -First 1
    if (-not $texte) {
        $texte = [pscustomobject]@{
            Numero = $textes.Count + 1; Titre = $Titre; Contenu = $Contenu; Standard = $Standard
            Composants = New-Object Collections.Generic.List[object]
        }
        $textes.Add($texte)
    }
    if (-not $texte.Composants.Contains($Composant)) {
        $texte.Composants.Add($Composant)
        $Composant.Textes.Add($texte)
    }
}

foreach ($composant in $composants) {
    $nom = "$($composant.Id) $($composant.Version)"
    $dossier = Join-Path $CachePaquets "$($composant.Id.ToLowerInvariant())\$($composant.Version.ToLowerInvariant())"
    $nuspec = Get-ChildItem -LiteralPath $dossier -Filter "*.nuspec" -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $nuspec) {
        $problemes.Add("$nom : paquet absent du cache NuGet ($dossier). Lancez dotnet restore.")
        continue
    }

    $xml = New-Object Xml.XmlDocument
    $xml.Load($nuspec.FullName)
    $metadata = $xml.DocumentElement.SelectSingleNode("*[local-name()='metadata']")
    $composant.Copyright = (Get-Valeur $metadata "copyright") -replace '\s+', ' '
    $composant.Auteurs = Get-Valeur $metadata "authors"
    $depot = $metadata.SelectSingleNode("*[local-name()='repository']")
    if ($depot -and $depot.GetAttribute("url")) {
        $composant.Sources = $depot.GetAttribute("url")
        $composant.Commit = $depot.GetAttribute("commit")
    } else {
        $composant.Sources = Get-Valeur $metadata "projectUrl"
    }

    $precision = $precisions[$composant.Id]
    $licence = $metadata.SelectSingleNode("*[local-name()='license']")
    $expression = if ($licence -and $licence.GetAttribute("type") -eq "expression") { $licence.InnerText.Trim() } else { "" }
    $fichierDeclare = if ($licence -and $licence.GetAttribute("type") -eq "file") { $licence.InnerText.Trim() } else { "" }
    $composant.Licence = $expression
    $trouvee = $false

    # 1. Textes de licence joints au paquet
    $racine = @(Get-ChildItem -LiteralPath $dossier -File)
    $fichiers = @($racine | Where-Object { $_.Name -match '^(licen[cs]e|copying)' } | ForEach-Object FullName)
    if ($fichierDeclare) {
        $declare = Join-Path $dossier $fichierDeclare
        if (Test-Path -LiteralPath $declare -PathType Leaf) {
            $fichiers = @($fichiers) + (Get-Item -LiteralPath $declare).FullName | Select-Object -Unique
            $composant.Licence = "voir le texte joint"
        } else {
            $problemes.Add("$nom : le fichier de licence déclaré, $fichierDeclare, est absent du paquet.")
            continue
        }
    }
    foreach ($fichier in $fichiers) {
        $contenu = Read-Texte $fichier
        if (-not $contenu.Trim()) { continue }
        Add-Texte $composant "Licence de $($composant.Id)" $contenu $false
        $trouvee = $true
    }

    # 2. À défaut, texte standard de chaque licence déclarée
    if (-not $trouvee -and $expression) {
        $identifiants = @($expression -split '[()\s]+' | Where-Object { $_ -and $_ -cnotin "AND", "OR", "WITH" } | Select-Object -Unique)
        $absents = @($identifiants | Where-Object { -not (Test-Path -LiteralPath (Join-Path $modeles "spdx\$_.txt")) })
        if ($absents) {
            $problemes.Add("$nom : licence $expression sans texte dans le paquet ni modèle dans installer\licences\modeles\spdx ($($absents -join ', ')).")
            continue
        }
        foreach ($identifiant in $identifiants) {
            Add-Texte $composant "Licence $identifiant (texte standard)" (Read-Texte (Join-Path $modeles "spdx\$identifiant.txt")) $true
        }
        $trouvee = $true
    }

    # 3. Compléments relevés auprès du projet
    if ($precision) {
        if ($precision.Licence) { $composant.Licence = $precision.Licence }
        if ($precision.Note) { $composant.Note = $precision.Note }
        foreach ($fichier in $precision.Fichiers) {
            Add-Texte $composant "$($composant.Id) : $([IO.Path]::GetFileNameWithoutExtension($fichier))" (Read-Texte (Join-Path $modeles "complements\$fichier")) $false
            $trouvee = $true
        }
        if ($precision.Version -and $precision.Version -ne $composant.Version) {
            $message = "$nom : les précisions de composants.psd1 ont été relevées pour la version $($precision.Version). Vérifiez-les, puis mettez à jour leur version."
            if ($env:GITHUB_ACTIONS -eq "true") { Write-Host "::warning::$message" } else { Write-Warning $message }
        }
    }

    if (-not $trouvee -or -not $composant.Licence) {
        $lien = Get-Valeur $metadata "licenseUrl"
        $indice = if ($lien) { "seulement un lien, $lien" } else { "ni licence, ni fichier, ni lien" }
        $problemes.Add("$nom : aucune licence identifiable ($indice). Complétez installer\licences\modeles\composants.psd1.")
        continue
    }

    # 4. Avis des composants que le paquet embarque lui-même
    foreach ($fichier in $racine | Where-Object { $_.Name -match '^(notice|third-?party-?notices?)' }) {
        $contenu = Read-Texte $fichier.FullName
        if ($contenu.Trim()) { Add-Texte $composant "Avis de tiers de $($composant.Id)" $contenu $false }
    }

    if (-not $composant.Copyright -and -not $composant.Auteurs) {
        $problemes.Add("$nom : ni copyright ni auteur déclaré.")
    }
    # MPL, LGPL et GPL : l'emplacement des sources doit être indiqué.
    if ($composant.Licence -match 'GPL|MPL' -and $composant.Sources -notmatch '^https?://') {
        $problemes.Add("$nom : licence $($composant.Licence), mais le paquet n'indique pas l'emplacement des sources.")
    }
}

if ($problemes.Count) {
    throw "Avis des composants tiers incomplets, $($problemes.Count) problème(s) :`n  - $($problemes -join "`n  - ")"
}

if ($Controle) {
    Write-Host "Licences vérifiées : $($composants.Count) composants livrés, tous avec une licence identifiée."
    return
}

# --- Rédaction ----------------------------------------------------------------------------------

function Get-Avis($Composant) {
    if ($Composant.Copyright) { return $Composant.Copyright }
    return "Auteurs déclarés : $($Composant.Auteurs)"
}

$lignes = New-Object Collections.Generic.List[string]
$lignes.Add((Read-Texte (Join-Path $modeles "en-tete.txt")))
$lignes.Add("")
$lignes.Add("Composants livrés avec SoluPulse")
$lignes.Add("--------------------------------")
$lignes.Add("$($composants.Count) composants, utilisés sans modification. Les numéros renvoient aux textes complets, plus bas.")

foreach ($composant in $composants) {
    $lignes.Add("")
    $lignes.Add("$($composant.Id) $($composant.Version)")
    $lignes.Add("  Licence   : $($composant.Licence)")
    if ($composant.Copyright) { $lignes.Add("  Copyright : $($composant.Copyright)") }
    else { $lignes.Add("  Auteurs   : $($composant.Auteurs) (le paquet ne déclare pas de copyright)") }
    if ($composant.Sources) {
        $commit = if ($composant.Commit) { " (commit $($composant.Commit))" } else { "" }
        $lignes.Add("  Sources   : $($composant.Sources)$commit")
    }
    $lignes.Add("  Livraison : $($composant.Roles -join ', ')")
    if ($composant.Note) { $lignes.Add("  Note      : $($composant.Note)") }
    $lignes.Add("  Textes    : $(($composant.Textes | ForEach-Object Numero) -join ', ')")
}

$lignes.Add("")
$lignes.Add("Textes des licences et avis")
$lignes.Add("---------------------------")
$separateur = "=" * 80
foreach ($texte in $textes) {
    $contenu = $texte.Contenu
    # Le texte standard MIT ou BSD commence par une ligne de copyright à remplir : celles des composants.
    if ($texte.Standard -and $contenu -match '(?m)^Copyright \(c\) <year> <[^>\n]+>.*$') {
        $avis = $texte.Composants | Group-Object { Get-Avis $_ } | ForEach-Object {
            "$($_.Name)`n    ($(($_.Group | ForEach-Object Id) -join ', '))"
        }
        $contenu = $contenu.Replace($Matches[0], ($avis -join "`n"))
    }
    $lignes.Add("")
    $lignes.Add($separateur)
    $lignes.Add("Texte $($texte.Numero) - $($texte.Titre)")
    $lignes.Add("Concerne : $(($texte.Composants | ForEach-Object Id) -join ', ')")
    $lignes.Add($separateur)
    $lignes.Add("")
    $lignes.Add($contenu)
}

$resultat = ($lignes -join "`n").Replace("`n", "`r`n") + "`r`n"
[IO.File]::WriteAllText($Sortie, $resultat, (New-Object Text.UTF8Encoding($true)))
Write-Host "Avis des composants tiers : $Sortie ($($composants.Count) composants, $($textes.Count) textes, $([math]::Round($resultat.Length / 1KB)) Ko)"
