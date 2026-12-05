param(
    [string]$Version = '1.0.0',
    [int]$VersionCode = 0,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if ($Version -notmatch '^(\d+)\.(\d+)\.(\d+)(?:-[0-9A-Za-z.-]+)?$') {
    throw "Versão inválida '$Version'. Use semver (ex.: 1.0.0)."
}
$numericVersion = "$($Matches[1]).$($Matches[2]).$($Matches[3])"
if ($VersionCode -le 0) {
    $VersionCode = ([int]$Matches[1] * 10000) + ([int]$Matches[2] * 100) + [int]$Matches[3]
}

$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$artifactsRoot = [IO.Path]::GetFullPath((Join-Path $repositoryRoot 'artifacts'))
$packageName = "DeskInk-$Version"
$packageRoot = [IO.Path]::GetFullPath((Join-Path $artifactsRoot $packageName))
$zipPath = [IO.Path]::GetFullPath((Join-Path $artifactsRoot "$packageName-win-x64.zip"))
$installerPath = [IO.Path]::GetFullPath((Join-Path $artifactsRoot "DeskInk-Setup-$Version-win-x64.exe"))
$standaloneApkPath = [IO.Path]::GetFullPath((Join-Path $artifactsRoot "DeskInk-Android-$Version.apk"))
$checksumPath = [IO.Path]::GetFullPath((Join-Path $artifactsRoot 'SHA256SUMS.txt'))

if (-not $packageRoot.StartsWith($artifactsRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'O diretório calculado do pacote saiu de artifacts.'
}
foreach ($targetPath in @($packageRoot, $zipPath, $installerPath, $standaloneApkPath, $checksumPath)) {
    if (Test-Path -LiteralPath $targetPath) {
        if (-not $Force) { throw "'$targetPath' já existe. Use -Force para recriar este pacote." }
        Remove-Item -LiteralPath $targetPath -Recurse -Force
    }
}

New-Item -ItemType Directory -Path $packageRoot -Force | Out-Null

$hostProject = Join-Path $repositoryRoot 'apps\windows\DeskInk.WindowsHost\DeskInk.WindowsHost.csproj'
& dotnet publish $hostProject `
    --configuration Release `
    --runtime win-x64 `
    --self-contained true `
    --source 'https://api.nuget.org/v3/index.json' `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -p:Version=$Version `
    -p:AssemblyVersion="$numericVersion.0" `
    -p:FileVersion="$numericVersion.0" `
    --output $packageRoot
if ($LASTEXITCODE -ne 0) { throw 'Falha ao publicar o host Windows.' }

$publishedHost = Join-Path $packageRoot 'DeskInk.WindowsHost.exe'
$portableHost = Join-Path $packageRoot 'DeskInk.exe'
if (Test-Path -LiteralPath $publishedHost) {
    Move-Item -LiteralPath $publishedHost -Destination $portableHost -Force
}
if (-not (Test-Path -LiteralPath $portableHost)) {
    throw "Executável publicado não encontrado em '$portableHost'."
}

& (Join-Path $PSScriptRoot 'build-android.ps1') -Configuration Release -Version $Version -VersionCode $VersionCode
$apkSource = Join-Path $repositoryRoot 'apps\android\app\build\outputs\apk\release\app-release.apk'
if (-not (Test-Path -LiteralPath $apkSource)) { throw "APK não encontrado em '$apkSource'." }
Copy-Item -LiteralPath $apkSource -Destination (Join-Path $packageRoot "DeskInk-Android-$Version.apk")
Copy-Item -LiteralPath $apkSource -Destination $standaloneApkPath

Copy-Item -LiteralPath (Join-Path $repositoryRoot 'docs\install-and-troubleshooting.md') -Destination (Join-Path $packageRoot 'LEIA-ME.md')
Copy-Item -LiteralPath (Join-Path $repositoryRoot 'LICENSE') -Destination (Join-Path $packageRoot 'LICENSE')

Compress-Archive -LiteralPath $packageRoot -DestinationPath $zipPath -CompressionLevel Optimal

$innoFromPath = Get-Command ISCC.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -ErrorAction SilentlyContinue
$innoCandidates = @(
    $innoFromPath,
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
) | Where-Object { $_ -and (Test-Path -LiteralPath $_) }
$innoCompiler = $innoCandidates | Select-Object -First 1
if (-not $innoCompiler) {
    throw 'Inno Setup 6 não encontrado. Instale JRSoftware.InnoSetup via winget ou Chocolatey.'
}

$installerScript = Join-Path $PSScriptRoot 'package\DeskInk.iss'
& $innoCompiler `
    "/DPackageRoot=$packageRoot" `
    "/DOutputDirectory=$artifactsRoot" `
    "/DAppVersion=$Version" `
    "/DNumericVersion=$numericVersion" `
    $installerScript
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $installerPath)) {
    throw 'Falha ao criar o instalador Windows.'
}

$checksumLines = foreach ($artifact in @($installerPath, $zipPath, $standaloneApkPath)) {
    $hash = (Get-FileHash -LiteralPath $artifact -Algorithm SHA256).Hash.ToLowerInvariant()
    $name = [IO.Path]::GetFileName($artifact)
    "$hash  $name"
}
$checksumLines | Set-Content -LiteralPath $checksumPath -Encoding ascii

Write-Host "Pacote criado:   $packageRoot"
Write-Host "ZIP portátil:    $zipPath"
Write-Host "Instalador EXE:  $installerPath"
Write-Host "APK Android:     $standaloneApkPath"
Write-Host "Checksums:       $checksumPath"
