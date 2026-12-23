param(
    [string]$NewKeystore = "$env:USERPROFILE\.nokandro-keys\nokandro-release.jks",
    [string]$KeyAlias = "nokandro",
    [string]$Lineage = "$env:USERPROFILE\.nokandro-keys\signing-lineage",
    [string]$OldKeystore = "$env:LOCALAPPDATA\Xamarin\Mono for Android\debug.keystore",
    [switch]$SkipBuild
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$csprojPath = Join-Path $repoRoot "nokandro\nokandro.csproj"
$releaseDir = Join-Path $repoRoot "release"
$unsignedApk = Join-Path $repoRoot "nokandro\bin\Release\net10.0-android\com.nokakoi.nokandro.apk"

# Read version info from csproj
[xml]$csproj = Get-Content -Path $csprojPath -Raw
$versionName = ($csproj.Project.PropertyGroup | ForEach-Object { $_.ApplicationDisplayVersion } | Where-Object { $_ } | Select-Object -First 1)
$versionCode = ($csproj.Project.PropertyGroup | ForEach-Object { $_.ApplicationVersion } | Where-Object { $_ } | Select-Object -First 1)
if ([string]::IsNullOrWhiteSpace($versionName) -or [string]::IsNullOrWhiteSpace($versionCode)) {
    Write-Error "Could not read ApplicationDisplayVersion / ApplicationVersion from $csprojPath"
    exit 1
}

Write-Host "Building nokandro v$versionName (versionCode $versionCode)" -ForegroundColor Cyan

# Ensure Java (OpenJDK) is on PATH for apksigner
if (-not (Get-Command java -ErrorAction SilentlyContinue)) {
    $jdkCandidates = @(
        "C:\Program Files\Android\openjdk\*\bin\java.exe",
        "C:\Program Files\Microsoft\jdk-*\bin\java.exe",
        "C:\Program Files\Eclipse Adoptium\jdk-*\bin\java.exe",
        "C:\Program Files\Java\*\bin\java.exe",
        "C:\Program Files\Android\Android Studio\jbr\bin\java.exe"
    )
    if (-not [string]::IsNullOrWhiteSpace($env:JAVA_HOME)) {
        $jdkCandidates = @((Join-Path $env:JAVA_HOME "bin\java.exe")) + $jdkCandidates
    }
    $jdkBin = Get-ChildItem -Path $jdkCandidates -ErrorAction SilentlyContinue | Sort-Object FullName -Descending | Select-Object -First 1
    if ($null -eq $jdkBin) {
        Write-Error "java.exe not found. Install OpenJDK or add its bin directory to PATH."
        exit 1
    }
    $env:PATH = "$($jdkBin.DirectoryName);$env:PATH"
    Write-Host "Using JDK: $($jdkBin.DirectoryName)"
}

# Locate latest Android SDK build-tools
$buildToolsRoots = @(
    "C:\Program Files (x86)\Android\android-sdk\build-tools",
    "$env:LOCALAPPDATA\Android\Sdk\build-tools"
)
$latestBuildTools = $null
foreach ($root in $buildToolsRoots) {
    if (Test-Path $root) {
        $cand = Get-ChildItem -Path $root -Directory | Sort-Object Name -Descending | Select-Object -First 1
        if ($null -ne $cand) {
            $latestBuildTools = $cand.FullName
            break
        }
    }
}
if ($null -eq $latestBuildTools) {
    Write-Error "Android SDK build-tools not found."
    exit 1
}
$zipalign = Join-Path $latestBuildTools "zipalign.exe"
$apksigner = Join-Path $latestBuildTools "apksigner.bat"
if (-not (Test-Path $zipalign) -or -not (Test-Path $apksigner)) {
    Write-Error "zipalign.exe or apksigner.bat missing in $latestBuildTools"
    exit 1
}
Write-Host "Using build-tools: $latestBuildTools"

# Validate required signing files
foreach ($req in @(
    @{ Label = "New keystore"; Path = $NewKeystore },
    @{ Label = "Signing lineage"; Path = $Lineage },
    @{ Label = "Old keystore (for Android 7-8 compatibility)"; Path = $OldKeystore }
)) {
    if (-not (Test-Path $req.Path)) {
        Write-Error "$($req.Label) not found: $($req.Path)"
        exit 1
    }
}

# Build Release APK unless -SkipBuild
if (-not $SkipBuild) {
    Write-Host "`n[1/4] Running dotnet build (Release)..." -ForegroundColor Cyan
    & dotnet build $csprojPath -c Release -f net10.0-android
    if ($LASTEXITCODE -ne 0) {
        Write-Error "dotnet build failed with exit code $LASTEXITCODE"
        exit $LASTEXITCODE
    }
} else {
    Write-Host "`n[1/4] Skipping dotnet build (-SkipBuild)" -ForegroundColor Yellow
}

if (-not (Test-Path $unsignedApk)) {
    Write-Error "Unsigned APK not found: $unsignedApk"
    exit 1
}

New-Item -ItemType Directory -Force -Path $releaseDir | Out-Null
$filePrefix = if ($versionName -like "*-*") { "nokandro-preview-" } else { "nokandro-v" }
$outApkName = "$filePrefix$versionName.apk"
$outApk = Join-Path $releaseDir $outApkName
$outSha = Join-Path $releaseDir "$filePrefix$versionName.sha256"
$alignedApk = Join-Path $env:TEMP "nokandro-aligned-$versionName-$PID.apk"

$securePass = Read-Host "Password for $NewKeystore" -AsSecureString
$bstr = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($securePass)
try {
    $env:NOKANDRO_KS_PASS = [System.Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr)
    if ([string]::IsNullOrEmpty($env:NOKANDRO_KS_PASS)) {
        Write-Error "Password cannot be empty."
        exit 1
    }

    Write-Host "`n[2/4] Aligning APK with zipalign..." -ForegroundColor Cyan
    & $zipalign -f -p 4 $unsignedApk $alignedApk
    if ($LASTEXITCODE -ne 0) {
        Write-Error "zipalign failed with exit code $LASTEXITCODE"
        exit $LASTEXITCODE
    }

    Write-Host "`n[3/4] Signing APK with v3 Signing Lineage..." -ForegroundColor Cyan
    & $apksigner sign `
        --v4-signing-enabled false `
        --ks $OldKeystore --ks-key-alias androiddebugkey --ks-pass pass:android --key-pass pass:android `
        --next-signer `
        --ks $NewKeystore --ks-key-alias $KeyAlias --ks-pass env:NOKANDRO_KS_PASS --key-pass env:NOKANDRO_KS_PASS `
        --lineage $Lineage `
        --rotation-min-sdk-version 28 `
        --out $outApk `
        $alignedApk
    if ($LASTEXITCODE -ne 0) {
        Write-Error "apksigner sign failed with exit code $LASTEXITCODE"
        exit $LASTEXITCODE
    }
}
finally {
    [System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr)
    Remove-Item Env:NOKANDRO_KS_PASS -ErrorAction SilentlyContinue
    if (Test-Path $alignedApk) { Remove-Item $alignedApk -Force -ErrorAction SilentlyContinue }
}

# Write SHA-256 checksum (ASCII without BOM, matching existing release/*.sha256 format)
$hash = (Get-FileHash -Path $outApk -Algorithm SHA256).Hash.ToLowerInvariant()
[System.IO.File]::WriteAllText($outSha, "$hash  $outApkName", [System.Text.Encoding]::ASCII)

Write-Host "`n[4/4] Verifying signature..." -ForegroundColor Cyan
& $apksigner verify --verbose --print-certs $outApk
if ($LASTEXITCODE -ne 0) {
    Write-Error "apksigner verify failed with exit code $LASTEXITCODE"
    exit $LASTEXITCODE
}

$zspCmd = Get-Command zsp -ErrorAction SilentlyContinue
$zspPath = if ($null -ne $zspCmd) { $zspCmd.Source } elseif (Test-Path "$env:USERPROFILE\.local\bin\zsp.exe") { "$env:USERPROFILE\.local\bin\zsp.exe" } else { $null }
if ($null -ne $zspPath) {
    Write-Host "`n--- zsp utils extract-apk check ---" -ForegroundColor Cyan
    $jsonOut = & $zspPath utils extract-apk $outApk
    if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($jsonOut)) {
        $info = $jsonOut | ConvertFrom-Json
        $apk = $info.apk
        Write-Host "package_id:          $($apk.package_id)"
        Write-Host "version_name:        $($apk.version_name)"
        Write-Host "version_code:        $($apk.version_code)"
        Write-Host "certificate_subject: $($apk.certificate_subject)"
        Write-Host "certificate_hash:    $($apk.certificate_hash)"
        if ($apk.certificate_subject -like "*Android Debug*") {
            Write-Error "WARNING: Extracted certificate is still Android Debug!"
            exit 1
        }
    } else {
        Write-Warning "zsp utils extract-apk returned exit code $LASTEXITCODE"
    }
}

Write-Host "`nDone!" -ForegroundColor Green
Write-Host "APK:    $outApk"
Write-Host "SHA256: $outSha ($hash)"
