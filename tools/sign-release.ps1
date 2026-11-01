# Signs dist\ScreenBright.exe and packs dist\ScreenBright_v<version>.zip (ScreenBright.exe + ScreenBright.exe.sig).
# ECDSA P-256 over SHA-256 of the exe, base64 text; installed copies verify it with the public key in Updater.cs.
# Uses the same release key as Quicklight.
param(
    [string]$Exe = (Join-Path $PSScriptRoot '..\dist\ScreenBright.exe'),
    [string]$Version = '',
    [string]$KeyPath = $(if ($env:QUICKLIGHT_SIGNING_KEY) { $env:QUICKLIGHT_SIGNING_KEY } else { Join-Path $env:USERPROFILE '.quicklight\update-signing-key.pem' })
)

$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path $Exe).Path
if (-not (Test-Path $KeyPath)) { throw "Signing key not found at $KeyPath." }

$ecdsa = [System.Security.Cryptography.ECDsa]::Create()
$ecdsa.ImportFromPem((Get-Content $KeyPath -Raw))
$bytes = [System.IO.File]::ReadAllBytes($Exe)
$signature = $ecdsa.SignData($bytes, [System.Security.Cryptography.HashAlgorithmName]::SHA256)

# A release signed with the wrong key would be refused by every installed copy: stop here instead.
$source = Get-Content (Join-Path $PSScriptRoot '..\src\ScreenBright.Core\Update\Updater.cs') -Raw
if ($source -notmatch '(?s)(-----BEGIN PUBLIC KEY-----.*?-----END PUBLIC KEY-----)') { throw 'Public key not found in Updater.cs.' }
$pem = ($Matches[1] -split "`n" | ForEach-Object { $_.Trim() }) -join "`n"
$verifier = [System.Security.Cryptography.ECDsa]::Create()
$verifier.ImportFromPem($pem)
if (-not $verifier.VerifyData($bytes, $signature, [System.Security.Cryptography.HashAlgorithmName]::SHA256)) {
    throw "The signing key at $KeyPath does not match the public key in Updater.cs."
}

$sig = "$Exe.sig"
Set-Content -Path $sig -Value ([Convert]::ToBase64String($signature)) -Encoding ascii -NoNewline

if (-not $Version) {
    $v = (Get-Item $Exe).VersionInfo
    $Version = "$($v.FileMajorPart).$($v.FileMinorPart).$($v.FileBuildPart)"
}
$Version = $Version.TrimStart('v', 'V')
$zip = Join-Path (Split-Path $Exe) "ScreenBright_v$Version.zip"
Get-ChildItem (Split-Path $Exe) -Filter 'ScreenBright*.zip' | Remove-Item
Compress-Archive -Path $Exe, $sig -DestinationPath $zip -CompressionLevel Optimal
Remove-Item $sig
Write-Host "Signed and packed: $zip"
