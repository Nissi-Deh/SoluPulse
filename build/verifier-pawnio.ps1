<#
.SYNOPSIS
    Vérifie qu'un fichier est bien l'installeur de PawnIO attendu, sans l'exécuter.

.DESCRIPTION
    Trois contrôles, tous obligatoires : l'empreinte SHA-256, la signature Authenticode (valide), et le
    sujet complet du certificat (égalité exacte). Les valeurs attendues sont dans build\pawnio.json.
    Le script s'arrête sur une erreur au premier contrôle manqué.

    Pour changer de version de PawnIO :
    1. dans build\pawnio.json, mettre la version et l'adresse, puis l'empreinte lue à deux endroits (page de la version sur GitHub et manifeste winget namazso.PawnIO) ;
    2. lancer ce script sur le fichier téléchargé : si le sujet du certificat a changé, comprendre pourquoi avant de le modifier.

.EXAMPLE
    ./build/verifier-pawnio.ps1 -Fichier installer\redist\PawnIO_setup.exe
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Fichier,
    [string]$Reference
)

$ErrorActionPreference = "Stop"
if (-not $Reference) { $Reference = Join-Path $PSScriptRoot "pawnio.json" }
$attendu = Get-Content -LiteralPath $Reference -Raw -Encoding UTF8 | ConvertFrom-Json

# Une valeur vide ou mal recopiée ne doit pas affaiblir le contrôle.
if ($attendu.sha256 -notmatch '^[0-9a-fA-F]{64}$' -or -not $attendu.sujetCertificat) {
    throw "$Reference est incomplet : il faut une empreinte SHA-256 et le sujet du certificat."
}
if (-not (Test-Path -LiteralPath $Fichier -PathType Leaf)) { throw "Fichier introuvable : $Fichier" }

$empreinte = (Get-FileHash -LiteralPath $Fichier -Algorithm SHA256).Hash
if ($empreinte -ne $attendu.sha256) {
    throw "PawnIO refusé : ce n'est pas la version $($attendu.version) attendue. Empreinte lue : $empreinte ; attendue : $($attendu.sha256.ToUpperInvariant()). Fichier : $Fichier"
}

$signature = Get-AuthenticodeSignature -LiteralPath $Fichier
if ($signature.Status -ne "Valid") {
    throw "PawnIO refusé : signature non valide ($($signature.Status)). Fichier : $Fichier"
}
$sujet = $signature.SignerCertificate.Subject
if ($sujet -cne $attendu.sujetCertificat) {
    throw "PawnIO refusé : éditeur inattendu. Certificat lu : $sujet ; attendu : $($attendu.sujetCertificat). Fichier : $Fichier"
}

Write-Host "PawnIO $($attendu.version) vérifié : empreinte, signature et éditeur conformes."
