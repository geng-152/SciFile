[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PublishedDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$Compiler,
    [string]$ChineseLanguage
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (!$Compiler -or !$ChineseLanguage) { throw 'Specify -Compiler and -ChineseLanguage.' }
$source = (Get-Item -LiteralPath $PublishedDirectory).FullName
$compilerPath = (Get-Item -LiteralPath $Compiler).FullName
$language = (Get-Item -LiteralPath $ChineseLanguage).FullName
if ((Get-FileHash -LiteralPath $language).Hash -ne 'E0B0B350E2245F3C5E65586DFE43D574F6E7F06F2261149ABA284954B3FC9A8D') {
    throw 'Unexpected ChineseSimplified.isl. Check the translation version before rebuilding.'
}
& (Join-Path $PSScriptRoot 'check-publish.ps1') -PublishedDirectory $source
$project = Join-Path $root 'src\SciFile.App\SciFile.App.csproj'
$properties = & dotnet msbuild $project -nologo -getProperty:Version,FileVersion,InstallerFileName,AssemblyName
if ($LASTEXITCODE) { throw 'Cannot read application version.' }
$metadata = ($properties -join [Environment]::NewLine | ConvertFrom-Json).Properties
$version = $metadata.Version
$fileVersion = $metadata.FileVersion
$name = [IO.Path]::GetFileNameWithoutExtension($metadata.InstallerFileName)
if ($metadata.AssemblyName -ne 'SciFile' -or $name -ne "SciFile-$version-win-x64-Setup" -or
    $version -notmatch '^\d+\.\d+\.\d+(-beta\.\d+)?$') { throw 'Invalid release metadata.' }

$defines = @()
$inputs = @($source, $language)

$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if (Test-Path -LiteralPath $destination) { throw 'Use a new directory for each installer.' }
foreach ($path in ($inputs + $destination)) {
    if ($path -match '[{}";\r\n]') { throw "Unsupported setup path: $path" }
}
if (($destination + '\').StartsWith($source + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Installer output cannot be inside the payload.'
}
$null = New-Item -ItemType Directory -Path $destination
$catalog = Join-Path $destination 'payload.sha256'
$files = Get-ChildItem -LiteralPath $source -File -Recurse -Force | Sort-Object FullName
$lines = foreach ($file in $files) {
    $relative = $file.FullName.Substring($source.Length + 1)
    if ($relative -notmatch '^[a-zA-Z0-9_.\\-]+$' -or $relative.Contains('..')) { throw "Unexpected name: $relative" }
    (Get-FileHash -LiteralPath $file.FullName).Hash + ' ' + $relative
}
$lines | Set-Content -LiteralPath $catalog -Encoding Ascii
$bytes = ($files | Measure-Object Length -Sum).Sum + 16MB
$number = [Version]$fileVersion
$revision = if ($version.Contains('-beta.')) { $number.Revision } else { 65535 }
$order = '{0:D5}.{1:D5}.{2:D5}.{3:D5}' -f $number.Major,$number.Minor,$number.Build,$revision
$catalogHash = (Get-FileHash -LiteralPath $catalog).Hash
$setup = Join-Path $PSScriptRoot 'setup\SciFile.iss'
& $compilerPath '/Q' "/O$destination" "/F$name" "/DPayload=$source" "/DCatalog=$catalog" "/DCatalogHash=$catalogHash" "/DRequiredBytes=$bytes" "/DChinese=$language" "/DAppVersion=$version" "/DWinVersion=$fileVersion" "/DVersionOrder=$order" @defines $setup
if ($LASTEXITCODE -ne 0) { throw "Inno Setup compiler exited $LASTEXITCODE" }
$exe = Get-Item -LiteralPath (Join-Path $destination "$name.exe")
$info = $exe.VersionInfo
$numeric = "$($info.FileMajorPart).$($info.FileMinorPart).$($info.FileBuildPart).$($info.FilePrivatePart)"
if ($numeric -ne $fileVersion -or $info.ProductVersion.Trim() -ne $version) {
    throw 'Unexpected installer version.'
}
$hash = (Get-FileHash -LiteralPath $exe.FullName).Hash
"$hash  $($exe.Name)" | Set-Content -LiteralPath ($exe.FullName + '.sha256') -Encoding Ascii
Write-Host "Installer: $($exe.FullName) ($($exe.Length) bytes) SHA256 $hash"
