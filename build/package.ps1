<#
.SYNOPSIS
    Builds the Modbus Tool Box release: a portable zip and a signed MSIX installer.

.DESCRIPTION
    1. Publishes the app (ModbusToolBox.App.exe) and the command line (mbtb.exe) as self-contained
       single-file executables: no .NET install needed on the target PC.
    2. Signs both executables (when a certificate is given).
    3. Zips them with the schemas, sample sequences and a readme: the portable build.
    4. Packs an MSIX with makeappx and signs it with signtool (Windows SDK).

    Signing: pass -CertificatePath (a code-signing .pfx) for a release. -DevCertificate makes a
    self-signed one in the output folder instead, for testing: Windows only installs an MSIX signed
    with it after you trust that certificate yourself. This script never adds certificates to a
    certificate store and never installs anything.

.EXAMPLE
    powershell -File build/package.ps1 -DevCertificate
.EXAMPLE
    powershell -File build/package.ps1 -CertificatePath C:\keys\codesign.pfx -TimestampUrl http://timestamp.digicert.com
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [ValidateSet('win-x64', 'win-arm64')]
    [string]$Runtime = 'win-x64',
    [string]$OutputDir,
    # Code-signing certificate (.pfx). The password comes from -CertificatePassword or $env:MBTB_SIGN_PASSWORD.
    [string]$CertificatePath,
    [string]$CertificatePassword,
    # Make (or reuse) a self-signed development certificate in the output folder.
    [switch]$DevCertificate,
    # RFC 3161 timestamp server, so signatures stay valid after the certificate expires. Empty = no timestamp.
    [string]$TimestampUrl = '',
    [switch]$SkipMsix,
    [switch]$SkipZip
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $OutputDir) { $OutputDir = Join-Path $root 'artifacts' }
$OutputDir = [IO.Path]::GetFullPath($OutputDir)

function Step([string]$text) { Write-Host "==> $text" -ForegroundColor Cyan }

function Invoke-Tool([string]$exe, [string[]]$arguments) {
    & $exe @arguments
    if ($LASTEXITCODE -ne 0) { throw "$([IO.Path]::GetFileName($exe)) failed with exit code $LASTEXITCODE." }
}

function Find-SdkTool([string]$name) {
    $arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'arm64' } else { 'x64' }
    $kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $found = Get-ChildItem $kits -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } |
        Sort-Object { [version]$_.Name } -Descending |
        ForEach-Object { Join-Path $_.FullName "$arch\$name" } |
        Where-Object { Test-Path $_ } |
        Select-Object -First 1
    if (-not $found) { throw "$name not found. Install the Windows 10/11 SDK (it has makeappx.exe and signtool.exe)." }
    return $found
}

# ---------------- version ----------------
[xml]$props = Get-Content (Join-Path $root 'Directory.Build.props')
$version = ($props.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
if (-not $version) { throw 'No <Version> in Directory.Build.props.' }
$msixVersion = "$version.0"
$arch = $Runtime.Substring(4)
Write-Host "Modbus Tool Box $version ($Runtime) -> $OutputDir"

# ---------------- signing certificate ----------------
$password = if ($CertificatePassword) { $CertificatePassword } else { $env:MBTB_SIGN_PASSWORD }
if ($CertificatePath -and $DevCertificate) { throw 'Give -CertificatePath or -DevCertificate, not both.' }
New-Item -ItemType Directory -Force $OutputDir | Out-Null

if ($DevCertificate) {
    $CertificatePath = Join-Path $OutputDir 'dev-signing.pfx'
    if (-not $password) { $password = 'mbtb-dev' }
    if (-not (Test-Path $CertificatePath)) {
        Step 'Making a self-signed development code-signing certificate (file only, not added to any store)'
        $rsa = [System.Security.Cryptography.RSA]::Create(3072)
        $request = New-Object System.Security.Cryptography.X509Certificates.CertificateRequest(
            'CN=Modbus Tool Box (development), O=Modbus Tool Box', $rsa,
            [System.Security.Cryptography.HashAlgorithmName]::SHA256, [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
        $request.CertificateExtensions.Add((New-Object System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension($false, $false, 0, $true)))
        $request.CertificateExtensions.Add((New-Object System.Security.Cryptography.X509Certificates.X509KeyUsageExtension(
            [System.Security.Cryptography.X509Certificates.X509KeyUsageFlags]::DigitalSignature, $true)))
        $usages = New-Object System.Security.Cryptography.OidCollection
        [void]$usages.Add((New-Object System.Security.Cryptography.Oid '1.3.6.1.5.5.7.3.3')) # code signing
        $request.CertificateExtensions.Add((New-Object System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension($usages, $false)))
        $now = [DateTimeOffset]::UtcNow
        $dev = $request.CreateSelfSigned($now.AddDays(-1), $now.AddYears(2))
        [IO.File]::WriteAllBytes($CertificatePath, $dev.Export([System.Security.Cryptography.X509Certificates.X509ContentType]::Pfx, $password))
        [IO.File]::WriteAllBytes((Join-Path $OutputDir 'dev-signing.cer'), $dev.Export([System.Security.Cryptography.X509Certificates.X509ContentType]::Cert))
        $dev.Dispose(); $rsa.Dispose()
    }
}

$signing = $null
if ($CertificatePath) {
    if (-not (Test-Path $CertificatePath)) { throw "Certificate '$CertificatePath' not found." }
    $signing = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($CertificatePath, $password)
    if (-not $signing.HasPrivateKey) { throw "'$CertificatePath' has no private key." }
    Write-Host "Signing as: $($signing.Subject) (expires $($signing.NotAfter.ToString('yyyy-MM-dd')))"
} else {
    Write-Warning 'No certificate: the executables and MSIX will be unsigned (an unsigned MSIX cannot be installed). Use -CertificatePath or -DevCertificate.'
}

function Invoke-Sign([string[]]$files) {
    if (-not $signing) { return }
    $signtool = Find-SdkTool 'signtool.exe'
    $arguments = @('sign', '/fd', 'SHA256', '/f', $CertificatePath)
    if ($password) { $arguments += @('/p', $password) }
    if ($TimestampUrl) { $arguments += @('/tr', $TimestampUrl, '/td', 'SHA256') }
    Invoke-Tool $signtool ($arguments + $files)
}

# ---------------- publish ----------------
$publish = Join-Path $OutputDir "publish\$Runtime"
if (Test-Path $publish) { Remove-Item -Recurse -Force $publish }
$common = @('-c', $Configuration, '-r', $Runtime, '--self-contained', 'true', '-p:PublishSingleFile=true',
            '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:EnableCompressionInSingleFile=true', '-p:DebugType=None', '-nologo', '-v', 'q')
Step 'Publishing ModbusToolBox.App.exe'
Invoke-Tool 'dotnet' (@('publish', (Join-Path $root 'src\ModbusToolBox.App\ModbusToolBox.App.csproj'), '-o', $publish) + $common)
Step 'Publishing mbtb.exe'
Invoke-Tool 'dotnet' (@('publish', (Join-Path $root 'src\ModbusToolBox.Cli\ModbusToolBox.Cli.csproj'), '-o', $publish) + $common)
$exes = @((Join-Path $publish 'ModbusToolBox.App.exe'), (Join-Path $publish 'mbtb.exe'))
foreach ($e in $exes) { if (-not (Test-Path $e)) { throw "Publish didn't produce $e." } }
Get-ChildItem $publish -File | Where-Object { $_.Extension -ne '.exe' } | Remove-Item -Force

Step 'Signing the executables'
Invoke-Sign $exes

# ---------------- portable zip ----------------
if (-not $SkipZip) {
    Step 'Building the portable zip'
    $stage = Join-Path $OutputDir "stage\ModbusToolBox-$version"
    if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
    New-Item -ItemType Directory -Force $stage | Out-Null
    Copy-Item $exes $stage
    foreach ($dir in 'schemas', 'sequences') { Copy-Item -Recurse (Join-Path $root $dir) (Join-Path $stage $dir) }
    Copy-Item (Join-Path $root 'LICENSE') (Join-Path $stage 'LICENSE.txt')
    Copy-Item (Join-Path $root 'THIRD-PARTY-NOTICES.txt') $stage
    (Get-Content -Raw (Join-Path $PSScriptRoot 'portable-readme.txt')).Replace('$VERSION$', $version) |
        Set-Content -Encoding UTF8 (Join-Path $stage 'README.txt')
    $zip = Join-Path $OutputDir "ModbusToolBox-$version-$Runtime-portable.zip"
    if (Test-Path $zip) { Remove-Item -Force $zip }
    # Entry names with '/': Compress-Archive and ZipFile on .NET Framework write '\', which other unzip tools mishandle.
    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Create)
    try {
        $base = Split-Path -Parent $stage
        foreach ($file in Get-ChildItem -Recurse -File $stage) {
            $name = $file.FullName.Substring($base.Length + 1).Replace('\', '/')
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $name, [IO.Compression.CompressionLevel]::Optimal)
        }
    } finally { $archive.Dispose() }
    Remove-Item -Recurse -Force (Join-Path $OutputDir 'stage')
    Write-Host "Portable: $zip ($([math]::Round((Get-Item $zip).Length / 1MB, 1)) MB)"
}

# ---------------- MSIX ----------------
if (-not $SkipMsix) {
    Step 'Building the MSIX'
    $layout = Join-Path $OutputDir "msix-layout\$Runtime"
    if (Test-Path $layout) { Remove-Item -Recurse -Force $layout }
    New-Item -ItemType Directory -Force $layout | Out-Null
    Copy-Item $exes $layout
    Copy-Item (Join-Path $root 'LICENSE') (Join-Path $layout 'LICENSE.txt')
    Copy-Item (Join-Path $root 'THIRD-PARTY-NOTICES.txt') $layout
    Copy-Item -Recurse (Join-Path $PSScriptRoot 'msix\Assets') (Join-Path $layout 'Assets')
    $publisher = if ($signing) { $signing.Subject } else { 'CN=Modbus Tool Box (unsigned)' }
    $publisherName = if ($signing) { $signing.GetNameInfo([System.Security.Cryptography.X509Certificates.X509NameType]::SimpleName, $false) } else { 'Modbus Tool Box' }
    $manifest = (Get-Content -Raw (Join-Path $PSScriptRoot 'msix\AppxManifest.xml')).
        Replace('$PUBLISHER$', [Security.SecurityElement]::Escape($publisher)).
        Replace('$PUBLISHER_NAME$', [Security.SecurityElement]::Escape($publisherName)).
        Replace('$VERSION$', $msixVersion).Replace('$ARCH$', $arch)
    [IO.File]::WriteAllText((Join-Path $layout 'AppxManifest.xml'), $manifest, (New-Object Text.UTF8Encoding $false))

    $msix = Join-Path $OutputDir "ModbusToolBox-$version-$Runtime.msix"
    if (Test-Path $msix) { Remove-Item -Force $msix }
    Invoke-Tool (Find-SdkTool 'makeappx.exe') @('pack', '/d', $layout, '/p', $msix, '/o')
    Invoke-Sign @($msix)
    Remove-Item -Recurse -Force (Join-Path $OutputDir 'msix-layout')
    Write-Host "Installer: $msix ($([math]::Round((Get-Item $msix).Length / 1MB, 1)) MB)"
    if ($DevCertificate) {
        Write-Host ''
        Write-Host 'The MSIX is signed with a self-signed development certificate. To install it on a test PC, first trust'
        Write-Host "dev-signing.cer there (Local Machine > Trusted People). For release, sign with a real code-signing certificate."
    }
}

Write-Host ''
Write-Host 'Done.' -ForegroundColor Green
