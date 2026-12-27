[CmdletBinding()]
param(
    [string]$OutDir = "dist",
    [string]$Tag = "",
    [switch]$Publish,
    [string]$ForgeUrl = "https://eureka.gamecult.org/forge",
    [string]$Repo = "GameCult/RustToDust",
    [string]$Token = "",
    [string]$GodotExe = "",
    [string]$YmirRoot = "",
    [string]$CultLibRoot = "",
    [string]$ThingRoot = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
}
catch {
    # Ignore on runtimes where SecurityProtocol is managed by OS
}

$MinReleaseYmirDllBytes = 400000L
$MaxReleaseYmirDllBytes = 2000000L # Release is ~750-900 KB; Debug (with BOX3D_VALIDATE) is > 4 MB
$MinReleaseHbGpuDllBytes = 100000L
$MaxReleaseHbGpuDllBytes = 2621440L # < 2.5 MiB HarfBuzz 15.2.0 hb-gpu DLL budget
$MinReleaseThingFfiDllBytes = 1000000L
$MaxReleaseThingFfiDllBytes = 25000000L # Release thing-ffi DLL (~9-11 MiB; Debug is much larger)
$MinReleaseCultNetQuicDllBytes = 500000L
$MaxReleaseCultNetQuicDllBytes = 10485760L # Release cultnet_quic.dll (~1-10 MB)

function Resolve-RepoPath {
    param([string]$PathValue, [string]$BaseDir)
    if ([System.IO.Path]::IsPathRooted($PathValue)) {
        return [System.IO.Path]::GetFullPath($PathValue)
    }
    return [System.IO.Path]::GetFullPath((Join-Path $BaseDir $PathValue))
}

function Resolve-DependencyRoot {
    param(
        [string]$Explicit,
        [string]$EnvName,
        [string]$SiblingName,
        [string]$FallbackPath,
        [string]$RepoRoot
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
    throw "Could not locate $SiblingName root. Set -$($SiblingName)Root or `$env:$EnvName."
}

function Resolve-GodotConsoleExe {
    param([string]$Explicit)
    if (-not [string]::IsNullOrWhiteSpace($Explicit)) {
        if (-not (Test-Path $Explicit)) {
            throw "Godot console executable not found at '$Explicit'."
        }
        return (Resolve-Path $Explicit).Path
    }
    $candidates = @(
        $env:GODOT_CONSOLE_EXE,
        "F:\Projects\godot\bin\godot.windows.editor.x86_64.mono.console.exe"
    )
    foreach ($c in $candidates) {
        if (-not [string]::IsNullOrWhiteSpace($c) -and (Test-Path $c)) {
            return (Resolve-Path $c).Path
        }
    }
    $cmd = Get-Command "godot.windows.editor.x86_64.mono.console.exe" -ErrorAction SilentlyContinue
    if ($cmd) {
        return $cmd.Source
    }
    throw "Could not locate Godot 4.9-dev Mono console executable (F:\Projects\godot\bin\godot.windows.editor.x86_64.mono.console.exe). Pass -GodotExe or set GODOT_CONSOLE_EXE."
}

function Resolve-ForgejoToken {
    param([string]$Explicit, [string]$ForgeBaseUrl)
    if (-not [string]::IsNullOrWhiteSpace($Explicit)) {
        return $Explicit.Trim()
    }
    if (-not [string]::IsNullOrWhiteSpace($env:FORGEJO_TOKEN)) {
        return $env:FORGEJO_TOKEN.Trim()
    }

    $eurekaTokenPath = Join-Path $env:USERPROFILE ".config\forgejo\eureka-pr-token"
    if (Test-Path $eurekaTokenPath) {
        $tok = (Get-Content $eurekaTokenPath -Raw).Trim()
        if (-not [string]::IsNullOrWhiteSpace($tok)) {
            return $tok
        }
    }

    $teaPaths = @(
        (Join-Path $env:USERPROFILE ".config\tea\config.yml"),
        (Join-Path $env:APPDATA "tea\config.yml")
    )
    $forgeHost = ([Uri]$ForgeBaseUrl).Host
    foreach ($teaPath in $teaPaths) {
        if (Test-Path $teaPath) {
            $blockUrl = ""
            $blockToken = ""
            foreach ($line in (Get-Content $teaPath)) {
                if ($line -match "^\s*-\s+") {
                    if ($blockUrl -match [regex]::Escape($forgeHost) -and -not [string]::IsNullOrWhiteSpace($blockToken)) {
                        return $blockToken
                    }
                    $blockUrl = ""
                    $blockToken = ""
                }
                if ($line -match "url:\s*(.+)") {
                    $blockUrl = $Matches[1].Trim().Trim('"').Trim("'")
                }
                elseif ($line -match "token:\s*(.+)") {
                    $blockToken = $Matches[1].Trim().Trim('"').Trim("'")
                }
            }
            if ($blockUrl -match [regex]::Escape($forgeHost) -and -not [string]::IsNullOrWhiteSpace($blockToken)) {
                return $blockToken
            }
        }
    }

    $gitCredPath = Join-Path $env:USERPROFILE ".git-credentials"
    if (Test-Path $gitCredPath) {
        foreach ($line in Get-Content $gitCredPath) {
            if ($line -match "^https?://[^:]+:([^@]+)@$([regex]::Escape($forgeHost))") {
                return [Uri]::UnescapeDataString($Matches[1])
            }
        }
    }

    throw "Forgejo token not found. Pass -Token, set `$env:FORGEJO_TOKEN, or store a token in ~/.config/forgejo/eureka-pr-token or ~/.config/tea/config.yml."
}

function Copy-FilteredTree {
    param(
        [string]$SourceDir,
        [string]$DestDir,
        [string[]]$IncludeExtensions
    )
    if (-not (Test-Path $SourceDir)) {
        throw "Required asset source directory missing: '$SourceDir'"
    }
    $srcFull = (Resolve-Path $SourceDir).Path.TrimEnd('\', '/')
    New-Item -ItemType Directory -Force -Path $DestDir | Out-Null
    $files = Get-ChildItem -Path $srcFull -Recurse -File
    $count = 0
    foreach ($file in $files) {
        if ($IncludeExtensions -notcontains $file.Extension.ToLowerInvariant()) {
            continue
        }
        $rel = $file.FullName.Substring($srcFull.Length + 1)
        $target = Join-Path $DestDir $rel
        $targetParent = Split-Path $target -Parent
        if (-not (Test-Path $targetParent)) {
            New-Item -ItemType Directory -Force -Path $targetParent | Out-Null
        }
        Copy-Item -Path $file.FullName -Destination $target -Force
        $count++
    }
    return $count
}

function Invoke-ForgeApiJson {
    param(
        [string]$Method,
        [string]$Url,
        [string]$Token,
        [object]$Body = $null
    )
    $headers = @{
        "Authorization" = "token $Token"
        "Accept"        = "application/json"
    }
    $params = @{
        Method      = $Method
        Uri         = $Url
        Headers     = $headers
        ErrorAction = "Stop"
    }
    if ($null -ne $Body) {
        $params["ContentType"] = "application/json"
        $params["Body"] = ($Body | ConvertTo-Json -Depth 6)
    }
    return Invoke-RestMethod @params
}

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$ClientDir = Join-Path $RepoRoot "client"
$AssetsSrcDir = Join-Path $RepoRoot "assets"

$fullSha = (& git -C $RepoRoot rev-parse HEAD).Trim()
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($fullSha)) {
    throw "Failed to resolve git HEAD SHA."
}

if ([string]::IsNullOrWhiteSpace($Tag)) {
    $shortSha = (& git -C $RepoRoot rev-parse --short HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($shortSha)) {
        throw "Failed to resolve git short SHA for default tag."
    }
    $dateStamp = (Get-Date).ToUniversalTime().ToString("yyyyMMdd")
    $Tag = "rtd-$dateStamp-$shortSha"
}

$ResolvedOutDir = Resolve-RepoPath -PathValue $OutDir -BaseDir $RepoRoot
$StageDir = Join-Path $ResolvedOutDir "stage-$Tag"
$ZipName = "RustToDust-win64-$Tag.zip"
$ZipPath = Join-Path $ResolvedOutDir $ZipName
$ShaPath = Join-Path $ResolvedOutDir "SHA256SUMS.txt"

$YmirRoot = Resolve-DependencyRoot -Explicit $YmirRoot -EnvName "YMIR_ROOT" -SiblingName "Ymir" -FallbackPath "F:\Projects\Ymir" -RepoRoot $RepoRoot
$CultLibRoot = Resolve-DependencyRoot -Explicit $CultLibRoot -EnvName "CULTLIB_ROOT" -SiblingName "CultLib" -FallbackPath "F:\Projects\CultLib" -RepoRoot $RepoRoot
$ThingRoot = Resolve-DependencyRoot -Explicit $ThingRoot -EnvName "THING_ROOT" -SiblingName "Thing" -FallbackPath "F:\Projects\Thing" -RepoRoot $RepoRoot
$GodotConsole = Resolve-GodotConsoleExe -Explicit $GodotExe

$TemplateDir = Join-Path $env:APPDATA "Godot\export_templates\4.9.dev.mono"
if (-not (Test-Path $TemplateDir)) {
    throw "Godot 4.9.dev.mono export templates missing at '$TemplateDir'."
}

$env:YMIR_ROOT = $YmirRoot
$env:CULTLIB_ROOT = $CultLibRoot
$env:THING_ROOT = $ThingRoot
$env:RTD_BUILD_NATIVE = "1"
if ($Tag -match '^v(\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?)$') {
    $env:RTD_RELEASE_VERSION = $Matches[1]
} else {
    Remove-Item Env:RTD_RELEASE_VERSION -ErrorAction SilentlyContinue
}
$env:MSBUILDDISABLENODEREUSE = "1"
$env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = "1"
$env:UseSharedCompilation = "false"

Write-Host "=== Rust to Dust win64 Release Build ==="
Write-Host "RepoRoot   : $RepoRoot"
Write-Host "Tag        : $Tag"
Write-Host "YmirRoot   : $YmirRoot"
Write-Host "CultLibRoot: $CultLibRoot"
Write-Host "ThingRoot  : $ThingRoot"
Write-Host "Godot      : $GodotConsole"
Write-Host "OutDir     : $ResolvedOutDir"

# Step 1: Build Release ymir_box3d.dll and verify exact Release binary size
Write-Host "`n[1/5] Building Release ymir_box3d.dll..."
$ymirProj = Join-Path $YmirRoot "src\Ymir.Box3D\Ymir.Box3D.csproj"
& dotnet build $ymirProj -c Release -p:YmirNativeConfiguration=Release --disable-build-servers -p:UseSharedCompilation=false -nr:false
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build Ymir.Box3D failed with exit code $LASTEXITCODE."
}

$ymirDllPath = Join-Path $YmirRoot "artifacts\box3d-native\production\Release\bin\Release\ymir_box3d.dll"
if (-not (Test-Path $ymirDllPath)) {
    throw "Release ymir_box3d.dll not found at '$ymirDllPath'."
}
$ymirDllLen = (Get-Item $ymirDllPath).Length
if ($ymirDllLen -lt $MinReleaseYmirDllBytes -or $ymirDllLen -gt $MaxReleaseYmirDllBytes) {
    throw "ymir_box3d.dll size outside Release range ($MinReleaseYmirDllBytes..$MaxReleaseYmirDllBytes B; Debug is >4 MB): got $ymirDllLen bytes at '$ymirDllPath'."
}
Write-Host "Verified Release ymir_box3d.dll ($ymirDllLen B)."

Write-Host "`n[1b/5] Building Release rtd_hbgpu.dll..."
$hbGpuProj = Join-Path $RepoRoot "src\RustToDust.HbGpu\RustToDust.HbGpu.csproj"
& dotnet build $hbGpuProj -c Release -p:HbGpuNativeConfiguration=Release --disable-build-servers -p:UseSharedCompilation=false -nr:false
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build RustToDust.HbGpu failed with exit code $LASTEXITCODE."
}

$hbGpuDllPath = Join-Path $RepoRoot "artifacts\hbgpu-native\Release\bin\Release\rtd_hbgpu.dll"
if (-not (Test-Path $hbGpuDllPath)) {
    throw "Release rtd_hbgpu.dll not found at '$hbGpuDllPath'."
}
$hbGpuDllLen = (Get-Item $hbGpuDllPath).Length
if ($hbGpuDllLen -lt $MinReleaseHbGpuDllBytes -or $hbGpuDllLen -gt $MaxReleaseHbGpuDllBytes) {
    throw "rtd_hbgpu.dll size outside Release range ($MinReleaseHbGpuDllBytes..$MaxReleaseHbGpuDllBytes B): got $hbGpuDllLen bytes at '$hbGpuDllPath'."
}
Write-Host "Verified Release rtd_hbgpu.dll ($hbGpuDllLen B)."

Write-Host "`n[1c/5] Building Release thing_ffi.dll..."
$thingBridgeProj = Join-Path $RepoRoot "src\RustToDust.ThingBridge\RustToDust.ThingBridge.csproj"
& dotnet build $thingBridgeProj -c Release -p:ThingNativeConfiguration=Release --disable-build-servers -p:UseSharedCompilation=false -nr:false
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build RustToDust.ThingBridge failed with exit code $LASTEXITCODE."
}

$thingFfiDllPath = Join-Path $ThingRoot "target\release\thing_ffi.dll"
if (-not (Test-Path $thingFfiDllPath)) {
    throw "Release thing_ffi.dll not found at '$thingFfiDllPath'."
}
$thingFfiDllLen = (Get-Item $thingFfiDllPath).Length
if ($thingFfiDllLen -lt $MinReleaseThingFfiDllBytes -or $thingFfiDllLen -gt $MaxReleaseThingFfiDllBytes) {
    throw "thing_ffi.dll size outside Release range ($MinReleaseThingFfiDllBytes..$MaxReleaseThingFfiDllBytes B): got $thingFfiDllLen bytes at '$thingFfiDllPath'."
}
Write-Host "Verified Release thing_ffi.dll ($thingFfiDllLen B)."

Write-Host "`n[1d/5] Building Release cultnet_quic.dll..."
$cultNetQuicBuildScript = Join-Path $CultLibRoot "scripts\build-cultnet-quic-native.ps1"
$cultNetQuicOutDir = Join-Path $CultLibRoot "artifacts\cultnet-quic-native\win-x64"
& powershell -NoProfile -ExecutionPolicy Bypass -File $cultNetQuicBuildScript -Configuration Release -OutputDirectory $cultNetQuicOutDir
if ($LASTEXITCODE -ne 0) {
    throw "build-cultnet-quic-native.ps1 failed with exit code $LASTEXITCODE."
}

$cultNetQuicDllPath = Join-Path $cultNetQuicOutDir "cultnet_quic.dll"
if (-not (Test-Path $cultNetQuicDllPath)) {
    throw "Release cultnet_quic.dll not found at '$cultNetQuicDllPath'."
}
$cultNetQuicDllLen = (Get-Item $cultNetQuicDllPath).Length
if ($cultNetQuicDllLen -lt $MinReleaseCultNetQuicDllBytes -or $cultNetQuicDllLen -gt $MaxReleaseCultNetQuicDllBytes) {
    throw "cultnet_quic.dll size outside Release range ($MinReleaseCultNetQuicDllBytes..$MaxReleaseCultNetQuicDllBytes B): got $cultNetQuicDllLen bytes at '$cultNetQuicDllPath'."
}
Write-Host "Verified Release cultnet_quic.dll ($cultNetQuicDllLen B)."

# Step 2: Export Windows Desktop Release via Godot
Write-Host "`n[2/5] Exporting Windows Desktop Release..."
if (Test-Path $StageDir) {
    Remove-Item -Recurse -Force $StageDir
}
New-Item -ItemType Directory -Force -Path $StageDir | Out-Null

$exportExePath = Join-Path $StageDir "RustToDust.exe"
$clientSlnPath = Join-Path $ClientDir "RustToDust.Client.sln"
$createdTempSln = $false

try {
    if (-not (Test-Path $clientSlnPath)) {
        Write-Host "Creating temporary client/RustToDust.Client.sln for Godot export..."
        & dotnet new sln -n "RustToDust.Client" -o $ClientDir --format sln | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet new sln failed with exit code $LASTEXITCODE."
        }
        $createdTempSln = $true
        & dotnet sln $clientSlnPath add (Join-Path $ClientDir "RustToDust.Client.csproj") | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet sln add failed with exit code $LASTEXITCODE."
        }
    }

    if (-not (Test-Path (Join-Path $ClientDir ".godot"))) {
        Write-Host "Bootstrapping client/.godot import cache (headless)..."
        & $GodotConsole --headless --audio-driver Dummy --path $ClientDir --import --quit
        if ($LASTEXITCODE -ne 0) {
            throw "Godot headless --import failed with exit code $LASTEXITCODE."
        }
    }

    $exportExit = 0
    for ($attempt = 1; $attempt -le 2; $attempt++) {
        & $GodotConsole --headless --audio-driver Dummy --path $ClientDir --quit --export-release "Windows Desktop" $exportExePath
        $exportExit = $LASTEXITCODE
        if ($exportExit -eq 0) {
            break
        }
        if ($attempt -eq 1 -and $exportExit -eq -1073741819) {
            Write-Warning "Godot --export-release hit teardown crash (-1073741819) on attempt 1; retrying cleanly once..."
            Get-ChildItem -Path $StageDir -Force | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
            continue
        }
        throw "Godot --export-release failed with exit code $exportExit."
    }
}
finally {
    if ($createdTempSln -and (Test-Path $clientSlnPath)) {
        Remove-Item -Force $clientSlnPath -ErrorAction SilentlyContinue
    }
}
if (-not (Test-Path $exportExePath)) {
    throw "Expected exported executable missing: '$exportExePath'."
}

$dataDirCandidates = @(
    (Join-Path $StageDir "data_RustToDust_windows_x86_64"),
    (Join-Path $StageDir "data_RustToDust.Client_windows_x86_64")
)
$stagedDataDir = $dataDirCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $stagedDataDir) {
    throw "Expected Godot Mono data directory missing under '$StageDir'."
}

# Remove PDBs if any slipped through
Get-ChildItem -Path $StageDir -Recurse -Filter "*.pdb" -File | Remove-Item -Force

# Step 3: Stage Release ymir_box3d.dll, rtd_hbgpu.dll, thing_ffi.dll, cultnet_quic.dll, licenses & runtime assets/
Write-Host "`n[3/5] Staging Release native DLLs, licenses, and runtime assets/..."
Copy-Item -Path $ymirDllPath -Destination (Join-Path $StageDir "ymir_box3d.dll") -Force
Copy-Item -Path $ymirDllPath -Destination (Join-Path $stagedDataDir "ymir_box3d.dll") -Force
Copy-Item -Path $hbGpuDllPath -Destination (Join-Path $StageDir "rtd_hbgpu.dll") -Force
Copy-Item -Path $hbGpuDllPath -Destination (Join-Path $stagedDataDir "rtd_hbgpu.dll") -Force
Copy-Item -Path $thingFfiDllPath -Destination (Join-Path $StageDir "thing_ffi.dll") -Force
Copy-Item -Path $thingFfiDllPath -Destination (Join-Path $stagedDataDir "thing_ffi.dll") -Force
Copy-Item -Path $cultNetQuicDllPath -Destination (Join-Path $StageDir "cultnet_quic.dll") -Force
Copy-Item -Path $cultNetQuicDllPath -Destination (Join-Path $stagedDataDir "cultnet_quic.dll") -Force

$fontLicenseSrc = Join-Path $AssetsSrcDir "fonts\OFL-1.1.txt"
if (-not (Test-Path $fontLicenseSrc)) {
    throw "Required font license notice missing: '$fontLicenseSrc'."
}
Copy-Item -Path $fontLicenseSrc -Destination (Join-Path $StageDir "OFL-1.1.txt") -Force

$thirdPartySrc = Join-Path $RepoRoot "THIRD_PARTY_NOTICES.txt"
if (-not (Test-Path $thirdPartySrc)) {
    throw "Required third-party notices missing: '$thirdPartySrc'."
}
Copy-Item -Path $thirdPartySrc -Destination (Join-Path $StageDir "THIRD_PARTY_NOTICES.txt") -Force

$stagedAssetsDir = Join-Path $StageDir "assets"
$vCount = Copy-FilteredTree -SourceDir (Join-Path $AssetsSrcDir "vehicles") -DestDir (Join-Path $stagedAssetsDir "vehicles") -IncludeExtensions @(".glb", ".cc", ".json")
$gCount = Copy-FilteredTree -SourceDir (Join-Path $AssetsSrcDir "gear") -DestDir (Join-Path $stagedAssetsDir "gear") -IncludeExtensions @(".glb")
$dCount = Copy-FilteredTree -SourceDir (Join-Path $AssetsSrcDir "decals") -DestDir (Join-Path $stagedAssetsDir "decals") -IncludeExtensions @(".png")
$aCount = Copy-FilteredTree -SourceDir (Join-Path $AssetsSrcDir "audio") -DestDir (Join-Path $stagedAssetsDir "audio") -IncludeExtensions @(".wav", ".md")
$fCount = Copy-FilteredTree -SourceDir (Join-Path $AssetsSrcDir "fonts") -DestDir (Join-Path $stagedAssetsDir "fonts") -IncludeExtensions @(".ttf", ".txt", ".md")
$matCount = Copy-FilteredTree -SourceDir (Join-Path $AssetsSrcDir "materials") -DestDir (Join-Path $stagedAssetsDir "materials") -IncludeExtensions @(".png", ".glb", ".json", ".md")
$propsSrcDir = Join-Path $AssetsSrcDir "props"
$pCount = 0
if (Test-Path $propsSrcDir) {
    $pCount = Copy-FilteredTree -SourceDir $propsSrcDir -DestDir (Join-Path $stagedAssetsDir "props") -IncludeExtensions @(".glb", ".json")
}
$mCount = Copy-FilteredTree -SourceDir (Join-Path $AssetsSrcDir "maps\sion") -DestDir (Join-Path $stagedAssetsDir "maps\sion") -IncludeExtensions @(".json", ".u16z", ".png", ".bin", ".glb", ".rcga", ".rclf", ".rstr", ".rdtk", ".rdpr", ".clod", ".rsgd")
$kCount = Copy-FilteredTree -SourceDir (Join-Path $AssetsSrcDir "kits") -DestDir (Join-Path $stagedAssetsDir "kits") -IncludeExtensions @(".glb", ".json")
foreach ($reqSionFile in @(
    "ground_sion.rsgd",
    "valere_tourbillon_cliffs.rclf",
    "valere_tourbillon_cliff_mask.png",
    "valere_tourbillon_cliffs.clod",
    "city_rcga.clod",
    "foliage_species.clod",
    "foliage_species_meta.json",
    "city_kit.clod",
    "city_kit_meta.json"
)) {
    $reqSionPath = Join-Path (Join-Path $stagedAssetsDir "maps\sion") $reqSionFile
    if (-not (Test-Path $reqSionPath)) {
        throw "Required staged Sion asset missing: '$reqSionPath'."
    }
}
foreach ($reqFontFile in @("Krypton.ttf", "OFL-1.1.txt", "HARFBUZZ-COPYING.txt")) {
    $reqPath = Join-Path (Join-Path $stagedAssetsDir "fonts") $reqFontFile
    if (-not (Test-Path $reqPath)) {
        throw "Required staged font/license file missing: '$reqPath'."
    }
}
Write-Host "Staged runtime assets: vehicles=$vCount gear=$gCount decals=$dCount audio=$aCount fonts=$fCount materials=$matCount props=$pCount sion=$mCount kits=$kCount"

# Step 4: Create ZIP and SHA256SUMS.txt
Write-Host "`n[4/5] Packaging $ZipName..."
New-Item -ItemType Directory -Force -Path $ResolvedOutDir | Out-Null
if (Test-Path $ZipPath) {
    Remove-Item -Force $ZipPath
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($StageDir, $ZipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)

$zipInfo = Get-Item $ZipPath
$zipHash = (Get-FileHash -Path $ZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
"$zipHash  $ZipName" | Set-Content -Path $ShaPath -Encoding ASCII
Write-Host "Created $ZipPath ($($zipInfo.Length) B, sha256=$zipHash)"

# Remove intermediate stage directory so dist/ holds clean release outputs
Remove-Item -Recurse -Force $StageDir

# Step 5: Optional Forgejo Release publish
if ($Publish) {
    Write-Host "`n[5/5] Publishing release '$Tag' to $ForgeUrl ($Repo)..."
    $resolvedToken = Resolve-ForgejoToken -Explicit $Token -ForgeBaseUrl $ForgeUrl
    $apiBase = "$($ForgeUrl.TrimEnd('/'))/api/v1/repos/$Repo"

    $release = $null
    try {
        $release = Invoke-ForgeApiJson -Method "GET" -Url "$apiBase/releases/tags/$Tag" -Token $resolvedToken
        Write-Host "Found existing release id=$($release.id) for tag '$Tag'."
    }
    catch {
        $statusCode = $null
        $ex = $_.Exception
        if ($ex -is [System.Net.WebException] -and $ex.Response) {
            $statusCode = [int]$ex.Response.StatusCode
        }
        elseif ($ex.PSObject.Properties['Response'] -and $ex.Response -and $ex.Response.PSObject.Properties['StatusCode']) {
            $statusCode = [int]$ex.Response.StatusCode
        }
        if ($statusCode -ne 404) {
            throw
        }
    }

    $releaseNotes = "Standalone Windows x64 build ($Tag). Unzip and run RustToDust.exe."
    if ($null -eq $release) {
        $release = Invoke-ForgeApiJson -Method "POST" -Url "$apiBase/releases" -Token $resolvedToken -Body @{
            tag_name         = $Tag
            target_commitish = $fullSha
            name             = $Tag
            body             = $releaseNotes
            draft            = $false
            prerelease       = $false
        }
        Write-Host "Created release id=$($release.id) for tag '$Tag' ($fullSha)."
    }
    else {
        $release = Invoke-ForgeApiJson -Method "PATCH" -Url "$apiBase/releases/$($release.id)" -Token $resolvedToken -Body @{
            name       = $Tag
            body       = $releaseNotes
            draft      = $false
            prerelease = $false
        }
    }

    foreach ($assetPath in @($ZipPath, $ShaPath)) {
        $assetName = [System.IO.Path]::GetFileName($assetPath)
        if ($release.assets) {
            foreach ($existing in $release.assets) {
                if ($existing.name -eq $assetName) {
                    Write-Host "Removing existing release asset '$assetName' (id=$($existing.id))..."
                    Invoke-ForgeApiJson -Method "DELETE" -Url "$apiBase/releases/$($release.id)/assets/$($existing.id)" -Token $resolvedToken | Out-Null
                }
            }
        }
        Write-Host "Uploading '$assetName'..."
        $uploadUrl = "$apiBase/releases/$($release.id)/assets?name=$([Uri]::EscapeDataString($assetName))"
        & curl.exe -fsS -X POST -H "Authorization: token $resolvedToken" -F "attachment=@$assetPath" $uploadUrl | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "curl.exe failed uploading '$assetName' (exit $LASTEXITCODE)."
        }
    }
    Write-Host "Published: $($ForgeUrl.TrimEnd('/'))/$Repo/releases/tag/$Tag"
}
else {
    Write-Host "`n[5/5] Skipping Forgejo publish (-Publish not set)."
}
