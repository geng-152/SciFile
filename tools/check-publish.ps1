[CmdletBinding()]
param([Parameter(Mandatory)][string]$PublishedDirectory)
$ErrorActionPreference = 'Stop'
$dir = (Get-Item -LiteralPath $PublishedDirectory).FullName
$source = Join-Path (Split-Path -Parent $PSScriptRoot) 'src\SciFile.App'

function Get-RequiredFile([string]$relative) {
    $path = Join-Path $dir $relative
    if (!(Test-Path -LiteralPath $path -PathType Leaf) -or !(Get-Item -LiteralPath $path).Length) {
        throw "Missing or empty: $relative"
    }
    return $path
}

$runtime = (Get-Content -Raw -LiteralPath (Get-RequiredFile 'SciFile.runtimeconfig.json') | ConvertFrom-Json).runtimeOptions
$deps = Get-Content -Raw -LiteralPath (Get-RequiredFile 'SciFile.deps.json') | ConvertFrom-Json
if ($runtime.tfm -ne 'net10.0' -or $deps.runtimeTarget.name -notlike '*/win-x64' -or
    $runtime.includedFrameworks.name -notcontains 'Microsoft.NETCore.App' -or
    $runtime.includedFrameworks.name -notcontains 'Microsoft.WindowsDesktop.App') {
    throw 'Expected a self-contained .NET 10 Windows desktop x64 directory.'
}

$native = @('SciFile.exe','GraphSwap.dll','e_sqlite3.dll','hostfxr.dll','hostpolicy.dll','coreclr.dll',
            'PresentationNative_cor3.dll','wpfgfx_cor3.dll','vcruntime140_cor3.dll')
foreach ($name in $native) {
    $reader = [IO.BinaryReader]::new([IO.File]::OpenRead((Get-RequiredFile $name)))
    try {
        $reader.BaseStream.Position = 0x3c
        $reader.BaseStream.Position = $reader.ReadInt32()
        if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x8664) { throw "Not an x64 PE: $name" }
    } finally { $reader.Dispose() }
}

$exe = (Get-Item -LiteralPath (Get-RequiredFile 'SciFile.exe')).VersionInfo
$version = ([xml](Get-Content -Raw -LiteralPath (Join-Path $source 'SciFile.App.csproj'))).Project.PropertyGroup.Version
if ($exe.ProductVersion -ne $version -or $exe.FileVersion -ne $version.Replace('-beta.', '.')) {
    throw 'Published executable does not match project version.'
}
if (Test-Path -LiteralPath (Join-Path $dir 'Help\QuickStart.pdf')) { throw 'Stale offline guide in publish output.' }
$assets = @('Help\GPL-3.0.txt','Help\ThirdPartyNotices.txt','Rendering\Graph.hlsl')
foreach ($asset in $assets) {
    if ((Get-FileHash -LiteralPath (Get-RequiredFile $asset)).Hash -ne (Get-FileHash -LiteralPath (Join-Path $source $asset)).Hash) {
        throw "Stale published asset: $asset"
    }
}

$required = @('SciFile.dll','SciFile.Core.dll','PresentationFramework.dll','Microsoft.Data.Sqlite.dll',
              'Microsoft.Windows.SDK.NET.dll','WinRT.Runtime.dll','Help\dotnet\LICENSE.TXT',
              'Help\dotnet\THIRD-PARTY-NOTICES.TXT','Help\dotnet\WindowsDesktop-LICENSE.TXT')
$libraries = $deps.targets.($deps.runtimeTarget.name).PSObject.Properties.Value
if (!$libraries) { throw 'No runtime dependency manifest entries.' }
foreach ($library in $libraries) {
    foreach ($kind in 'runtime','native') {
        foreach ($item in $library.$kind.PSObject.Properties) {
            $required += [IO.Path]::GetFileName($item.Name)
        }
    }
}
foreach ($file in $required | Sort-Object -Unique) { $null = Get-RequiredFile $file }
$allowed = $required + $assets + $native + @('SciFile.deps.json','SciFile.runtimeconfig.json')
$files = Get-ChildItem -LiteralPath $dir -Recurse -File -Force
foreach ($file in $files) {
    $relative = $file.FullName.Substring($dir.Length + 1)
    if ($relative -notin $allowed -and $relative -notmatch '^[a-z]{2}(-[a-z]{2,4})?\\[^\\]+\.resources\.dll$') {
        throw "Unexpected published file: $relative"
    }
}
# Integrity labels are filesystem metadata and do not affect the executable hash.
# Refuse a known restricted test location without changing the ACL or running the app.
foreach ($path in $dir, (Join-Path $dir 'SciFile.exe')) {
    $acl = & "$env:SystemRoot\System32\icacls.exe" $path
    if ($LASTEXITCODE -ne 0) { throw "Could not inspect the integrity label: $path" }
    if ($acl -match '(Mandatory Label\\(Low|Untrusted) Mandatory Level|S-1-16-(0|4096)):\(') {
        throw "Low integrity label on $path. Project writes may be denied. Check the build environment before testing."
    }
}
Write-Host "Verified $($files.Count) files, x64 native components, packaged assets and self-contained runtime for SciFile $version."
