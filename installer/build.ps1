# F-090 (ADR-017): builds artifacts\installer\Uninstaller-setup-X.Y.Z.exe. Nothing is installed or started (S-17).
# powershell -ExecutionPolicy Bypass -File installer\build.ps1 [-UpdateManifestUrl <url> -UpdatePublicKey <base64>]
# ASCII only: Windows PowerShell 5.1.
[CmdletBinding()]
param(
    [string]$UpdateManifestUrl = '',
    [string]$UpdatePublicKey = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$app = Join-Path $root 'src\Uninstaller.App\Uninstaller.App.csproj'
$tools = Join-Path $PSScriptRoot 'Installer.Tools.csproj'
$script = Join-Path $PSScriptRoot 'Uninstaller.iss'
$out = Join-Path $root 'artifacts\installer'
$publish = Join-Path $out 'publish'
$maxBytes = 200MB
$expected = @(
    'Uninstaller.App.exe', 'D3DCompiler_47_cor3.dll', 'PenImc_cor3.dll', 'PresentationNative_cor3.dll',
    'vcruntime140_cor3.dll', 'wpfgfx_cor3.dll', 'THIRD-PARTY-NOTICES.txt')

function Invoke-Checked([string]$Program, [string[]]$Arguments) {
    & $Program @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Program failed with exit code $LASTEXITCODE." }
}

function Get-ProjectProperty([string]$Project, [string]$Name) {
    $value = & dotnet msbuild $Project "-getProperty:$Name"
    if ($LASTEXITCODE -ne 0) { throw "Cannot read the property $Name of $Project." }
    return "$value".Trim()
}

# Characters MSBuild would split or unescape in a -p: value.
function ConvertTo-PropertyValue([string]$Value) {
    return $Value.Replace('%', '%25').Replace(';', '%3B').Replace(',', '%2C')
}

function Get-FileVersionText([string]$Path) {
    $info = (Get-Item -LiteralPath $Path).VersionInfo
    return '{0}.{1}.{2}' -f $info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart
}

$version = Get-ProjectProperty $app 'Version'
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "The version '$version' is not of the form X.Y.Z." }

if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out -Recurse -Force }
New-Item -ItemType Directory -Path $publish | Out-Null

$arguments = @(
    'publish', $app, '-c', 'Release', '-r', 'win-x64', '--self-contained', '-o', $publish, '-v', 'q', '--nologo',
    '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=false', '-p:IncludeAllContentForSelfExtract=false')
if ($UpdateManifestUrl) { $arguments += "-p:UpdateManifestUrl=$(ConvertTo-PropertyValue $UpdateManifestUrl)" }
if ($UpdatePublicKey) { $arguments += "-p:UpdatePublicKey=$(ConvertTo-PropertyValue $UpdatePublicKey)" }
Invoke-Checked 'dotnet' $arguments

$actual = @(Get-ChildItem -LiteralPath $publish -Recurse -File | Where-Object { $_.Extension -ne '.pdb' } |
    ForEach-Object { $_.FullName.Substring($publish.Length + 1) })
$difference = @(Compare-Object -ReferenceObject $expected -DifferenceObject $actual)
if ($difference.Count -ne 0) {
    throw "The published files differ from the expected set: $(($difference | ForEach-Object { "$($_.SideIndicator) $($_.InputObject)" }) -join '; ')"
}

Invoke-Checked 'dotnet' @('restore', $tools, '--locked-mode', '-v', 'q', '--nologo')
$compiler = [System.IO.Path]::GetFullPath((Get-ProjectProperty $tools 'InnoSetupCompiler'))

# ADR-017 p.1: the NuGet package is not built by the author of Inno Setup.
$signature = Get-AuthenticodeSignature -LiteralPath $compiler
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '(^|, )O="?Pyrsys B\.V\."?(,|$)') {
    throw "The signature of $compiler is not the expected one: $($signature.Status), $($signature.SignerCertificate.Subject)"
}

Invoke-Checked $compiler @('/Qp', "/DAppVersion=$version", "/DPublishDir=$publish", "/O$out", $script)

$setup = Join-Path $out "Uninstaller-setup-$version.exe"
if (-not (Test-Path -LiteralPath $setup)) { throw "The installer $setup was not produced." }
foreach ($file in @((Join-Path $publish 'Uninstaller.App.exe'), $setup)) {
    $fileVersion = Get-FileVersionText $file
    if ($fileVersion -ne $version) { throw "The version of $file is $fileVersion, expected $version." }
}

$size = (Get-Item -LiteralPath $setup).Length
if ($size -gt $maxBytes) { throw "The installer is $size bytes, more than $maxBytes." }

Write-Host ("OK: {0} ({1:N1} MB, version {2})" -f $setup, ($size / 1MB), $version)
