param(
    # Gdy podany (np. z tagu v0.9.0 -> 0.9.0), wersja projektu musi mu odpowiadać.
    [string]$ExpectedVersion = ""
)

$ErrorActionPreference = "Stop"

$projectRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $projectRoot "src\KsefMonitor\KsefMonitor.csproj"

function Get-ProjectProperty([string]$name) {
    $node = Select-Xml -Path $project -XPath "/Project/PropertyGroup/$name" | Select-Object -First 1
    if ($null -eq $node) { return $null }
    return $node.Node.InnerText.Trim()
}

$version = Get-ProjectProperty "Version"
if ([string]::IsNullOrWhiteSpace($version) -or $version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Właściwość Version w KsefMonitor.csproj musi mieć format MAJOR.MINOR.PATCH (jest: '$version')."
}

if (-not [string]::IsNullOrEmpty($ExpectedVersion) -and $version -cne $ExpectedVersion) {
    throw "Oczekiwana wersja $ExpectedVersion nie odpowiada wersji projektu $version."
}

# Aplikacja zgłasza AssemblyVersion jako bieżącą wersję przy sprawdzaniu aktualizacji,
# a aktualizator weryfikuje FileVersion pobranego EXE. Rozjazd którejkolwiek z nich
# z Version powodowałby niekończące się proponowanie tej samej aktualizacji.
# Brak właściwości oznacza, że SDK wyliczy ją z Version, więc nie jest błędem.
$expectedFourPart = "$version.0"
$checks = @(
    @{ Name = "AssemblyVersion"; Expected = $expectedFourPart },
    @{ Name = "FileVersion"; Expected = $expectedFourPart },
    @{ Name = "InformationalVersion"; Expected = $version }
)

foreach ($check in $checks) {
    $actual = Get-ProjectProperty $check.Name
    if ($null -ne $actual -and $actual -cne $check.Expected) {
        throw "$($check.Name) w KsefMonitor.csproj ma wartość '$actual', a powinien '$($check.Expected)' (Version = $version)."
    }
}

Write-Host "Wersje projektu są spójne: $version"
