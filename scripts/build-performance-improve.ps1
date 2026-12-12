$ErrorActionPreference = 'Stop'
$Workspace = Split-Path -Parent $PSScriptRoot
New-Item -ItemType Directory -Force -Path (Join-Path $Workspace 'analysis') | Out-Null
$env:NUGET_PACKAGES = 'E:\Program\Caches\NuGet\packages'
$env:NUGET_HTTP_CACHE_PATH = 'E:\Program\Caches\NuGet\http'
$env:DOTNET_CLI_HOME = 'E:\Program\Development\dotnet-home'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
& python (Join-Path $PSScriptRoot 'analyze_performance_log.py') --selftest
if ($LASTEXITCODE -ne 0) { throw 'Performance log selftest failed' }
& python (Join-Path $PSScriptRoot 'build-crowd-catalog.py') --check
if ($LASTEXITCODE -ne 0) { throw 'Crowd catalog verification failed' }
& python (Join-Path $PSScriptRoot 'inspect_hurlun.py') --selftest
if ($LASTEXITCODE -ne 0) { throw 'Read-only save inspector selftest failed' }
foreach ($CheckName in @('WrathLifecycleFix.Checks', 'WrathDeferredNpcViews.Checks', 'PerformanceImprove.Checks', 'PerformanceImprove.MerchantChecks', 'PerformanceImprove.DiagnosticsChecks', 'PerformanceImprove.LoadChecks', 'PerformanceImprove.GcChecks')) {
    $Project = Join-Path $Workspace "tests\$CheckName\$CheckName.csproj"
    & dotnet build $Project -c Release --nologo -p:UsePerformanceImprove=true
    if ($LASTEXITCODE -ne 0) { throw "$CheckName build failed" }
    $Output = if ($CheckName.StartsWith('PerformanceImprove.')) { 'bin\Release\net481' } else { 'bin\PerformanceImprove\Release\net481' }
    $Executable = Join-Path $Workspace "tests\$CheckName\$Output\$CheckName.exe"
    & $Executable | Tee-Object -FilePath (Join-Path $Workspace "analysis\performance-improve-$CheckName.txt")
    if ($LASTEXITCODE -ne 0) { throw "$CheckName failed" }
}

$Files = [ordered]@{
    'PerformanceImprove.dll' = 'src\PerformanceImprove\bin\Release\net481\PerformanceImprove.dll'
    'Info.json' = 'src\PerformanceImprove\Info.json'
    'README.md' = 'docs\performance-improve.md'
    'merchant-sale-cleanup.md' = 'docs\merchant-sale-cleanup.md'
    'load-cleanup.md' = 'docs\load-cleanup.md'
    'diagnostics-log.md' = 'docs\diagnostics-log.md'
}
$Info = Get-Content -LiteralPath (Join-Path $Workspace $Files['Info.json']) -Raw -Encoding UTF8 | ConvertFrom-Json
$Dll = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $Workspace $Files['PerformanceImprove.dll']))
$Version = $Dll.Version.ToString(3)
if ($Info.Id -cne 'PerformanceImprove' -or $Info.AssemblyName -cne 'PerformanceImprove.dll' -or
    $Dll.Name -cne $Info.Id -or $Version -cne $Info.Version -or $Dll.Version.Revision -ne 0) {
    throw "Info.json and DLL disagree: $($Info.Id) $($Info.Version) / $($Dll.Name) $($Dll.Version)"
}

Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$Dist = Join-Path $Workspace 'dist'
$Package = Join-Path $Dist 'PerformanceImprove'
$Archive = Join-Path $Dist "PerformanceImprove-$Version.zip"
$Temp = Join-Path $Dist ("PerformanceImprove-" + [guid]::NewGuid() + ".tmp")
foreach ($Path in @($Dist, $Package, $Archive) + @($Files.Keys | ForEach-Object { Join-Path $Package $_ })) {
    if ((Test-Path -LiteralPath $Path) -and ((Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Refusing to write through a link: $Path"
    }
}
if (Test-Path -LiteralPath $Archive -PathType Container) { throw "Archive path is a directory: $Archive" }
New-Item -ItemType Directory -Force -Path $Dist | Out-Null
try {
    # Only the manifest belongs in the archive. Never delete or package unrelated local files.
    $Zip = [IO.Compression.ZipFile]::Open($Temp, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($Name in $Files.Keys) {
            $Source = Join-Path $Workspace $Files[$Name]
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($Zip, $Source, "PerformanceImprove/$Name") | Out-Null
        }
    } finally { $Zip.Dispose() }

    $Zip = [IO.Compression.ZipFile]::OpenRead($Temp)
    try {
        if ($Zip.Entries.Count -ne $Files.Count) { throw 'Unexpected archive entry count' }
        foreach ($Name in $Files.Keys) {
            $Entry = $Zip.GetEntry("PerformanceImprove/$Name")
            if (!$Entry) { throw "Missing archive entry: $Name" }
            $Stream = $Entry.Open()
            try { $Hash = (Get-FileHash -InputStream $Stream).Hash } finally { $Stream.Dispose() }
            if ($Hash -ne (Get-FileHash -LiteralPath (Join-Path $Workspace $Files[$Name])).Hash) {
                throw "Archive content mismatch: $Name"
            }
        }
    } finally { $Zip.Dispose() }
    New-Item -ItemType Directory -Force -Path $Package | Out-Null
    foreach ($Name in $Files.Keys) {
        [IO.File]::Copy((Join-Path $Workspace $Files[$Name]), (Join-Path $Package $Name), $true)
    }
    Move-Item -LiteralPath $Temp -Destination $Archive -Force
} finally {
    if (Test-Path -LiteralPath $Temp -PathType Leaf) { Remove-Item -LiteralPath $Temp }
}
Write-Output $Archive
