[CmdletBinding()]
param (
    [Parameter(Mandatory = $true)]
    [string]$AppVersion,

    [Parameter()]
    [string]$ChangelogPath = "CHANGELOG.md",

    [Parameter()]
    [string]$WhatsNewDir = "docs/whats-new",

    [Parameter()]
    [string]$InstallerPath = "",

    [Parameter()]
    [string]$ManifestOutputPath = "",

    [Parameter()]
    [string]$ConfigOutputPath = "",

    [Parameter()]
    [string]$McpName = "RevitMCP",

    [Parameter()]
    [string]$McpTitle = "Revit MCP",

    [Parameter()]
    [string]$ManifestUrl = "https://github.com/DraftCodeLab/revit-mcp/releases/latest/download/update-manifest.json",

    [Parameter()]
    [string]$RepoUrl = "https://github.com/DraftCodeLab/revit-mcp",

    [Parameter()]
    [int]$MaxReleases = 20
)

$ErrorActionPreference = "Stop"

$cleanVersion = $AppVersion.Trim().TrimStart('v', 'V')
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

function Write-Utf8NoBom {
    param([string]$Path, [string]$Content)
    $dir = Split-Path -Parent $Path
    if ($dir -and -not (Test-Path $dir)) {
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
    }
    [System.IO.File]::WriteAllText($Path, $Content, $utf8NoBom)
}

function Parse-ReleaseSections {
    param([string]$Path)

    $result = @{
        Unreleased = ""
        Releases = New-Object System.Collections.Generic.List[object]
        ByVersion = @{}
    }

    if ([string]::IsNullOrWhiteSpace($Path) -or -not (Test-Path $Path)) {
        return $result
    }

    $lines = Get-Content -Path $Path -Encoding UTF8
    $currentKey = $null
    $currentDate = ""
    $buffer = New-Object System.Collections.Generic.List[string]

    $flush = {
        if ($null -ne $currentKey) {
            $body = ($buffer -join "`n").Trim()
            if ($currentKey -ieq "Unreleased") {
                $result.Unreleased = $body
            } elseif ($currentKey -match '^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$') {
                $entry = [ordered]@{
                    version = $currentKey
                    date = $currentDate
                    notes = $body
                }
                $result.Releases.Add($entry)
                if (-not $result.ByVersion.ContainsKey($currentKey)) {
                    $result.ByVersion[$currentKey] = $entry
                }
            }
        }
    }

    foreach ($line in $lines) {
        if ($line -match '^##\s+\[([^\]]+)\](?:\s*-\s*(\d{4}-\d{2}-\d{2}))?') {
            & $flush
            $currentKey = $matches[1].Trim()
            $currentDate = if ($matches[2]) { $matches[2].Trim() } else { "" }
            $buffer.Clear()
        } elseif ($null -ne $currentKey) {
            $buffer.Add($line)
        }
    }
    & $flush

    return $result
}

function Get-GitFallbackNotes {
    param([string]$Version)
    try {
        $prevTag = (& git describe --tags --abbrev=0 "HEAD^" 2>$null | Select-Object -First 1)
        if (-not $prevTag) {
            $prevTag = (& git describe --tags --abbrev=0 2>$null | Select-Object -First 1)
        }
        $commits = if ($prevTag) {
            & git log "$prevTag..HEAD" --no-merges --pretty=format:"- %s" 2>$null
        } else {
            & git log -n 10 --no-merges --pretty=format:"- %s" 2>$null
        }
        if ($commits -and $commits.Count -gt 0) {
            return ($commits -join "`n").Trim()
        }
    } catch {
        # Fallback below
    }
    return "- Release v$Version"
}

$parsedByLang = [ordered]@{}
$sources = New-Object System.Collections.Generic.List[object]

if (-not [string]::IsNullOrWhiteSpace($WhatsNewDir) -and (Test-Path $WhatsNewDir)) {
    $langFiles = Get-ChildItem -Path $WhatsNewDir -Filter "*.md" -File | Sort-Object {
        if ($_.BaseName -ieq "en") { "0" } else { "1_" + $_.BaseName.ToLowerInvariant() }
    }
    foreach ($file in $langFiles) {
        $langCode = $file.BaseName.ToLowerInvariant()
        $parsedLang = Parse-ReleaseSections -Path $file.FullName
        $parsedByLang[$langCode] = $parsedLang
        $sources.Add($parsedLang.Releases)
    }
}

$parsedChangelog = Parse-ReleaseSections -Path $ChangelogPath
$sources.Add($parsedChangelog.Releases)

# Determine ordered version list (preferring user-facing whats-new files, then CHANGELOG)
$orderedVersions = New-Object System.Collections.Generic.List[string]
$seenVersions = New-Object 'System.Collections.Generic.HashSet[string]'

foreach ($source in $sources) {
    foreach ($item in $source) {
        if ($seenVersions.Add($item.version)) {
            $orderedVersions.Add($item.version)
        }
    }
}

$releasesList = New-Object System.Collections.Generic.List[object]

if (-not $seenVersions.Contains($cleanVersion)) {
    $fallbackNotes = if (-not [string]::IsNullOrWhiteSpace($parsedChangelog.Unreleased)) {
        $parsedChangelog.Unreleased
    } else {
        Get-GitFallbackNotes -Version $cleanVersion
    }

    $notesByLang = [ordered]@{
        en = $fallbackNotes
    }

    $releasesList.Add([ordered]@{
        version = $cleanVersion
        date = (Get-Date).ToUniversalTime().ToString("yyyy-MM-dd")
        notes = $fallbackNotes
        notesByLang = $notesByLang
    })
}

foreach ($ver in $orderedVersions) {
    if ($releasesList.Count -ge $MaxReleases) { break }

    $clEntry = $parsedChangelog.ByVersion[$ver]
    $date = ""
    $notesByLang = [ordered]@{}

    foreach ($langCode in $parsedByLang.Keys) {
        $entry = $parsedByLang[$langCode].ByVersion[$ver]
        if ($entry) {
            if ([string]::IsNullOrWhiteSpace($date) -and -not [string]::IsNullOrWhiteSpace($entry.date)) {
                $date = $entry.date
            }
            if (-not [string]::IsNullOrWhiteSpace($entry.notes)) {
                $notesByLang[$langCode] = $entry.notes
            }
        }
    }

    if ([string]::IsNullOrWhiteSpace($date) -and $clEntry -and -not [string]::IsNullOrWhiteSpace($clEntry.date)) {
        $date = $clEntry.date
    }

    if (-not $notesByLang.Contains("en") -and $clEntry -and -not [string]::IsNullOrWhiteSpace($clEntry.notes)) {
        $notesByLang["en"] = $clEntry.notes
    }

    $defaultNotes = ""
    if ($notesByLang.Contains("en")) {
        $defaultNotes = $notesByLang["en"]
    } else {
        foreach ($langCode in $notesByLang.Keys) {
            $defaultNotes = $notesByLang[$langCode]
            break
        }
    }

    $releasesList.Add([ordered]@{
        version = $ver
        date = $date
        notes = $defaultNotes
        notesByLang = $notesByLang
    })
}

$releasesArray = @($releasesList.ToArray())

if (-not [string]::IsNullOrWhiteSpace($ConfigOutputPath)) {
    $configObj = [ordered]@{
        schemaVersion = 1
        version = $cleanVersion
        mcpName = $McpName
        mcpTitle = $McpTitle
        manifestUrl = $ManifestUrl
        recentReleases = $releasesArray
    }
    $configJson = $configObj | ConvertTo-Json -Depth 10
    Write-Utf8NoBom -Path $ConfigOutputPath -Content $configJson
    Write-Host "Generated update config: $ConfigOutputPath" -ForegroundColor DarkGray
}

if (-not [string]::IsNullOrWhiteSpace($InstallerPath) -and -not [string]::IsNullOrWhiteSpace($ManifestOutputPath)) {
    if (-not (Test-Path $InstallerPath)) {
        Write-Error "Installer file not found for manifest generation: $InstallerPath"
        exit 1
    }

    $fileItem = Get-Item $InstallerPath
    $installerFile = $fileItem.Name
    $sha256 = (Get-FileHash -Path $InstallerPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $repoBase = $RepoUrl.TrimEnd('/')

    $manifestObj = [ordered]@{
        schemaVersion = 1
        latestVersion = $cleanVersion
        installerFile = $installerFile
        installerUrl = "$repoBase/releases/download/v$cleanVersion/$installerFile"
        sha256 = $sha256
        sizeBytes = [int64]$fileItem.Length
        releaseUrl = "$repoBase/releases/tag/v$cleanVersion"
        releases = $releasesArray
    }

    $manifestJson = $manifestObj | ConvertTo-Json -Depth 10
    Write-Utf8NoBom -Path $ManifestOutputPath -Content $manifestJson
    Write-Host "Generated update manifest: $ManifestOutputPath (sha256: $sha256)" -ForegroundColor DarkGray
}
