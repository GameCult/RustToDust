[CmdletBinding()]
param(
    [string]$YmirRoot = "",
    [string]$CultLibRoot = "",
    [string]$ThingRoot = "",
    [string]$HbGpuDll = "",
    [string]$PackageVersion = "0.8.6-vendor"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$RepoRoot = Split-Path $PSScriptRoot -Parent

function Resolve-Root {
    param(
        [string]$Explicit,
        [string]$EnvName,
        [string]$SiblingName,
        [string]$FallbackPath
    )
    if (-not [string]::IsNullOrWhiteSpace($Explicit) -and (Test-Path $Explicit)) {
        return (Resolve-Path $Explicit).Path
    }
    $envVal = [Environment]::GetEnvironmentVariable($EnvName)
    if (-not [string]::IsNullOrWhiteSpace($envVal) -and (Test-Path $envVal)) {
        return (Resolve-Path $envVal).Path
    }
    $sibling = Join-Path (Split-Path $RepoRoot -Parent) $SiblingName
    if (Test-Path $sibling) {
        return (Resolve-Path $sibling).Path
    }
    if (Test-Path $FallbackPath) {
        return (Resolve-Path $FallbackPath).Path
    }
    throw "Could not locate $SiblingName root. Pass -$($SiblingName)Root or set `$env:$EnvName."
}

$ResolvedYmir = Resolve-Root -Explicit $YmirRoot -EnvName "YMIR_ROOT" -SiblingName "Ymir" -FallbackPath "F:\Projects\Ymir"
$ResolvedCultLib = Resolve-Root -Explicit $CultLibRoot -EnvName "CULTLIB_ROOT" -SiblingName "CultLib" -FallbackPath "F:\Projects\CultLib"
$ResolvedThing = Resolve-Root -Explicit $ThingRoot -EnvName "THING_ROOT" -SiblingName "Thing" -FallbackPath "F:\Projects\Thing"

$hbGpuCandidates = @(
    $HbGpuDll,
    (Join-Path $RepoRoot "artifacts\hbgpu-native\Release\bin\Release\rtd_hbgpu.dll"),
    "F:\aeth-wt\release-v086-rc1\artifacts\hbgpu-native\Release\bin\Release\rtd_hbgpu.dll",
    "F:\Temp\rtd-v086-rc1\RustToDust\rtd_hbgpu.dll"
)
$ResolvedHbGpuDll = $hbGpuCandidates | Where-Object { -not [string]::IsNullOrWhiteSpace($_) -and (Test-Path $_) } | Select-Object -First 1
if (-not $ResolvedHbGpuDll) {
    throw "Could not locate prebuilt Release rtd_hbgpu.dll. Pass -HbGpuDll or build RustToDust.HbGpu in Release."
}
$ResolvedHbGpuDll = (Resolve-Path $ResolvedHbGpuDll).Path

$PackagesOutDir = Join-Path $RepoRoot "vendor\packages"
$NativeOutDir = Join-Path $RepoRoot "vendor\native\win-x64"

if (Test-Path $PackagesOutDir) {
    Remove-Item -Recurse -Force $PackagesOutDir
}
New-Item -ItemType Directory -Force -Path $PackagesOutDir | Out-Null
New-Item -ItemType Directory -Force -Path $NativeOutDir | Out-Null

$projectsToPack = @(
    (Join-Path $ResolvedCultLib "packages\cultmath\src\CultMath\CultMath.csproj"),
    (Join-Path $ResolvedCultLib "src\GameCult.Logging\GameCult.Logging.csproj"),
    (Join-Path $ResolvedCultLib "src\GameCult.Caching\GameCult.Caching.csproj"),
    (Join-Path $ResolvedCultLib "src\GameCult.Caching.MessagePack\GameCult.Caching.MessagePack.csproj"),
    (Join-Path $ResolvedCultLib "src\GameCult.Networking\GameCult.Networking.csproj"),
    (Join-Path $ResolvedCultLib "src\GameCult.Networking.Quic\GameCult.Networking.Quic.csproj"),
    (Join-Path $ResolvedCultLib "src\GameCult.Einherjar\GameCult.Einherjar.csproj"),
    (Join-Path $ResolvedCultLib "src\GameCult.Hamr\GameCult.Hamr.csproj"),
    (Join-Path $ResolvedYmir "src\Ymir.Box3D\Ymir.Box3D.csproj"),
    (Join-Path $ResolvedThing "packages\GameCult.Thing.Contract\GameCult.Thing.Contract.csproj")
)

Write-Host "=== Packing managed vendor packages ($PackageVersion) ==="
foreach ($proj in $projectsToPack) {
    if (-not (Test-Path $proj)) {
        throw "Project not found: $proj"
    }
    Write-Host "Packing $(Split-Path $proj -Leaf)..."
    & dotnet pack $proj `
        -c Release `
        -o $PackagesOutDir `
        "-p:PackageVersion=$PackageVersion" `
        "-p:Version=$PackageVersion" `
        "-p:CultLibPackageVersion=$PackageVersion" `
        "-p:YmirNativeConfiguration=Release" `
        "-p:IncludeSymbols=false" `
        --nologo -v minimal
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet pack failed for '$proj' with exit code $LASTEXITCODE."
    }
}

Write-Host "`n=== Copying prebuilt win-x64 Release native DLLs ==="
$nativeMap = @(
    @{ Name = "ymir_box3d.dll";   Source = (Join-Path $ResolvedYmir "artifacts\box3d-native\production\Release\bin\Release\ymir_box3d.dll"); Min = 400000L;  Max = 2000000L },
    @{ Name = "rtd_hbgpu.dll";    Source = $ResolvedHbGpuDll;                                                                                   Min = 100000L;  Max = 2621440L },
    @{ Name = "cultnet_quic.dll"; Source = (Join-Path $ResolvedCultLib "artifacts\cultnet-quic-native\win-x64\cultnet_quic.dll");              Min = 500000L;  Max = 10485760L },
    @{ Name = "thing_ffi.dll";    Source = (Join-Path $ResolvedThing "target\release\thing_ffi.dll");                                          Min = 1000000L; Max = 25000000L }
)

foreach ($entry in $nativeMap) {
    if (-not (Test-Path $entry.Source)) {
        throw "Missing native DLL '$($entry.Name)' at '$($entry.Source)'."
    }
    $len = (Get-Item $entry.Source).Length
    if ($len -lt $entry.Min -or $len -gt $entry.Max) {
        throw "$($entry.Name) size ($len B) outside Release budget ($($entry.Min)..$($entry.Max) B): $($entry.Source)"
    }
    $dest = Join-Path $NativeOutDir $entry.Name
    Copy-Item -Path $entry.Source -Destination $dest -Force
    Write-Host "Copied $($entry.Name) ($len B) <- $($entry.Source)"
}

Write-Host "`n=== Packaged vendor summary ==="
$pkgFiles = Get-ChildItem -Path $PackagesOutDir -Filter *.nupkg | Sort-Object Name
$natFiles = Get-ChildItem -Path $NativeOutDir -Filter *.dll | Sort-Object Name
$pkgTotal = ($pkgFiles | Measure-Object -Property Length -Sum).Sum
$natTotal = ($natFiles | Measure-Object -Property Length -Sum).Sum
$pkgFiles | ForEach-Object { Write-Host ("  vendor/packages/{0,-48} {1,10:N0} B" -f $_.Name, $_.Length) }
$natFiles | ForEach-Object { Write-Host ("  vendor/native/win-x64/{0,-42} {1,10:N0} B" -f $_.Name, $_.Length) }
Write-Host ("Total: {0:N2} MiB ({1:N2} MiB packages + {2:N2} MiB native DLLs)" -f (($pkgTotal + $natTotal) / 1MB), ($pkgTotal / 1MB), ($natTotal / 1MB))
