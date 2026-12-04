$ErrorActionPreference = "Stop"

# Plik celowo bez polskich znakow: Windows PowerShell 5.1 czyta skrypty bez BOM jako ANSI.
$projectRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $projectRoot "src\KsefMonitor\KsefMonitor.csproj"
$output = Join-Path $projectRoot "artifacts\win-x64"
$exe = Join-Path $output "KSeFMonitor.exe"

# Usuwamy tylko stary EXE, aby po nieudanej publikacji nie zostal w folderze
# plik z poprzedniej wersji wygladajacy na swiezo zbudowany.
if (Test-Path -LiteralPath $exe) {
    Remove-Item -LiteralPath $exe -Force
}

dotnet publish $project `
    --configuration Release `
    --runtime win-x64 `
    --self-contained true `
    --output $output `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:PublishTrimmed=false

# $ErrorActionPreference nie dotyczy programow zewnetrznych, wiec kod wyjscia sprawdzamy jawnie.
if ($LASTEXITCODE -ne 0) {
    Write-Host ""
    Write-Host "Publikacja nie powiodla sie (kod $LASTEXITCODE)."
    exit $LASTEXITCODE
}

if (-not (Test-Path -LiteralPath $exe)) {
    Write-Host ""
    Write-Host "Publikacja zakonczyla sie bez pliku $exe."
    exit 1
}

Write-Host "Gotowe: $exe"
