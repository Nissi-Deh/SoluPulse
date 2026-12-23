<#
.SYNOPSIS
    Construit l'installeur de SoluPulse : le MSI, puis l'installeur complet (.exe) qui ajoute PawnIO.

.DESCRIPTION
    1. Publie le service et l'application en mode autonome (runtime .NET embarqué).
    2. Produit les avis des composants tiers livrés (build/generer-avis-tiers.ps1).
    3. Signe les exécutables et bibliothèques SoluPulse si un certificat est fourni.
    4. Construit le MSI avec WiX.
    5. Construit l'installeur complet SoluPulse-Setup-<version>.exe (PawnIO + MSI).

    PawnIO est cherché dans cet ordre : -PawnIOSetup, installer\redist\PawnIO_setup.exe, puis
    téléchargement sur GitHub. La version, l'adresse, l'empreinte et l'éditeur attendus sont fixés dans
    build\pawnio.json, et contrôlés par build\verifier-pawnio.ps1 (qui explique comment changer de
    version). Un fichier différent arrête toujours la construction.

    Si PawnIO est introuvable, seul le MSI est produit, avec un avertissement. En publication
    (-Publication, automatique pour une étiquette dans l'intégration continue), c'est une erreur.

    La signature utilise un certificat du magasin de l'utilisateur, désigné par son empreinte :
    -CertificateThumbprint ou variable d'environnement SOLUPULSE_SIGN_THUMBPRINT. Pour les tests et
    la bêta, build/new-test-certificate.ps1 crée un certificat auto-signé gratuit.

.EXAMPLE
    ./build/build-installer.ps1 -Version 1.0.0
#>
[CmdletBinding()]
param(
    [string]$Version = "1.0.0",
    [string]$Configuration = "Release",
    [string]$CertificateThumbprint = $env:SOLUPULSE_SIGN_THUMBPRINT,
    [string]$TimestampUrl = "http://timestamp.digicert.com",
    [string]$PawnIOSetup,
    # Publication d'une version : refuse de continuer sans l'installeur complet
    [switch]$Publication = ($env:GITHUB_REF_TYPE -eq "tag")
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root "artifacts"
$publishAgent = Join-Path $artifacts "publish\Agent"
$publishApp = Join-Path $artifacts "publish\App"
$installerOut = Join-Path $artifacts "installer"
$redist = Join-Path $root "installer\redist"

function Invoke-Checked([string]$File, [string[]]$Arguments) {
    & $File @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$File a échoué (code $LASTEXITCODE)." }
}

function Get-SignTool {
    $kits = "${env:ProgramFiles(x86)}\Windows Kits\10\bin"
    $tool = Get-ChildItem $kits -Recurse -Filter signtool.exe -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '\\x64\\' } |
        Sort-Object FullName -Descending |
        Select-Object -First 1
    if (-not $tool) { throw "signtool.exe introuvable : installez le SDK Windows." }
    return $tool.FullName
}

function Invoke-Sign([string[]]$Files) {
    if (-not $CertificateThumbprint) { return }
    $signtool = Get-SignTool
    Invoke-Checked $signtool (@("sign", "/sha1", $CertificateThumbprint, "/fd", "SHA256", "/tr", $TimestampUrl, "/td", "SHA256") + $Files)
}

# Installeur PawnIO : fichier fourni, copie locale, ou téléchargement. Il n'est rendu qu'après contrôle ;
# un téléchargement refusé n'est pas gardé.
function Resolve-PawnIO {
    $verifier = Join-Path $PSScriptRoot "verifier-pawnio.ps1"
    $local = Join-Path $redist "PawnIO_setup.exe"
    if ($PawnIOSetup) {
        & $verifier -Fichier $PawnIOSetup
        return (Resolve-Path -LiteralPath $PawnIOSetup).Path
    }
    if (Test-Path -LiteralPath $local) {
        try { & $verifier -Fichier $local }
        catch { throw "$($_.Exception.Message)`nSi ce fichier est une ancienne version, supprimez-le et relancez." }
        return $local
    }

    $url = (Get-Content (Join-Path $PSScriptRoot "pawnio.json") -Raw -Encoding UTF8 | ConvertFrom-Json).url
    $recu = Join-Path $redist "telechargement-PawnIO_setup.exe"
    New-Item -ItemType Directory -Force $redist | Out-Null
    try {
        for ($i = 1; $i -le 3; $i++) {
            Write-Host "Téléchargement de PawnIO depuis $url…"
            try {
                Invoke-WebRequest -Uri $url -OutFile $recu -UseBasicParsing -TimeoutSec 120
                break
            } catch {
                Remove-Item $recu -ErrorAction SilentlyContinue
                Write-Warning "Tentative $i : $($_.Exception.Message)"
                if ($i -lt 3) { Start-Sleep -Seconds 5 }
            }
        }
        if (Test-Path -LiteralPath $recu) {
            & $verifier -Fichier $recu
            Move-Item -LiteralPath $recu -Destination $local
            return $local
        }
    } finally {
        Remove-Item $recu -ErrorAction SilentlyContinue
    }

    $aide = "PawnIO n'a pas pu être téléchargé (réseau bloqué ?). Téléchargez $url depuis un autre réseau, puis déposez-le dans installer\redist\PawnIO_setup.exe ou passez -PawnIOSetup."
    if ($Publication) { throw "Publication arrêtée, l'installeur complet est obligatoire. $aide" }
    Write-Warning "Seul le MSI sera produit, sans SoluPulse-Setup.exe. $aide"
    return $null
}

# Avant la compilation, qui est longue : un PawnIO refusé ou absent se sait tout de suite.
$pawnio = Resolve-PawnIO

Remove-Item $artifacts -Recurse -Force -ErrorAction SilentlyContinue

$publishArgs = @("-c", $Configuration, "-r", "win-x64", "--self-contained", "true",
    "-p:PublishReadyToRun=true", "-p:Version=$Version", "-p:DebugType=none")

Write-Host "Publication du service…"
Invoke-Checked dotnet (@("publish", (Join-Path $root "src\SoluPulse.Agent\SoluPulse.Agent.csproj"), "-o", $publishAgent) + $publishArgs)

Write-Host "Publication de l'application…"
Invoke-Checked dotnet (@("publish", (Join-Path $root "src\SoluPulse.Desktop\SoluPulse.Desktop.csproj"), "-o", $publishApp) + $publishArgs)

Write-Host "Avis des composants tiers…"
& (Join-Path $PSScriptRoot "generer-avis-tiers.ps1")

if ($CertificateThumbprint) {
    Write-Host "Signature des binaires SoluPulse…"
    $ours = Get-ChildItem $publishAgent, $publishApp -Recurse -Include "SoluPulse.*.exe", "SoluPulse.*.dll" | ForEach-Object FullName
    Invoke-Sign $ours
} else {
    Write-Warning "Aucun certificat : l'installeur ne sera pas signé. Windows SmartScreen affichera « Éditeur inconnu »."
}

Write-Host "Construction du MSI…"
Invoke-Checked dotnet @("build", (Join-Path $root "installer\SoluPulse.Installer.wixproj"), "-c", $Configuration,
    "-p:ProductVersion=$Version", "-p:AgentDir=$publishAgent", "-p:AppDir=$publishApp", "-o", $installerOut)
$msi = Get-ChildItem $installerOut -Filter "*.msi" | Select-Object -First 1
Invoke-Sign @($msi.FullName)
Write-Host "MSI : $($msi.FullName) ($([math]::Round($msi.Length / 1MB, 1)) Mo)"

if ($pawnio) {
    Write-Host "Construction de l'installeur complet (PawnIO + SoluPulse)…"
    Invoke-Checked dotnet @("build", (Join-Path $root "installer\bundle\SoluPulse.Bundle.wixproj"), "-c", $Configuration,
        "-p:ProductVersion=$Version", "-p:MsiPath=$($msi.FullName)", "-p:PawnIOSetup=$pawnio", "-o", $installerOut)
    $setup = Get-ChildItem $installerOut -Filter "SoluPulse-Setup-*.exe" | Select-Object -First 1
    # Avec un certificat acheté, signer aussi le moteur Burn (wix burn detach / reattach) avant ce dernier passage.
    Invoke-Sign @($setup.FullName)
    Write-Host "Installeur complet : $($setup.FullName) ($([math]::Round($setup.Length / 1MB, 1)) Mo)"
}
