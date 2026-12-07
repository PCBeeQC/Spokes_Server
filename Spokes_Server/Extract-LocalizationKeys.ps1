<#
.SYNOPSIS
    Extracts localization keys from .razor and .cs files into AppResources.resx (Family/Shared)
    and optionally BusinessResources.resx (Business Edition in spokes monorepo).
.DESCRIPTION
    Enforces strict edition localization separation:
      - Spokes_Server (@Loc / Loc / _loc / loc["..."])       -> Spokes_Server/Resources/AppResources.resx (Family & shared common UI)
      - Spokes_Business (@BizLoc / BizLoc / _bizLoc / bizLoc["..."]) -> Spokes_Business/Resources/BusinessResources.resx (Business Edition RCL only)

    Keys already present in AppResources.resx are excluded from BusinessResources.resx because
    CompositeBusinessLocalizer automatically falls back to AppResources at runtime.

    When -Prune is specified, removes orphaned keys from .resx files (and satellites) that are
    no longer referenced in code.
    When -FamilyOnly is specified, skips BusinessResources processing even in the monorepo.
    When -CheckOnly is specified, checks for missing/orphaned/colliding keys without modifying files
    and exits with code 1 if any drift is detected.
#>
[CmdletBinding()]
param(
    [string]$ServerDir = $PSScriptRoot,
    [string]$BusinessDir = "",
    [switch]$CheckOnly,
    [switch]$Prune,
    [switch]$PruneSatellitesOnly,
    [switch]$FamilyOnly
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($ServerDir)) {
    $ServerDir = $PSScriptRoot
}
if ([string]::IsNullOrWhiteSpace($ServerDir)) {
    $ServerDir = "."
}

$serverResourcesDir = Join-Path $ServerDir "Resources"
if (-not (Test-Path $serverResourcesDir)) {
    throw "Resources directory not found at: $serverResourcesDir"
}

if (-not $FamilyOnly -and [string]::IsNullOrWhiteSpace($BusinessDir)) {
    $candidateBiz = [System.IO.Path]::GetFullPath((Join-Path $ServerDir "..\..\Spokes_Business\Spokes_Business"))
    if (Test-Path (Join-Path $candidateBiz "Resources\BusinessResources.resx")) {
        $BusinessDir = $candidateBiz
    }
}

$hasBusiness = (-not $FamilyOnly) -and (-not [string]::IsNullOrWhiteSpace($BusinessDir)) -and (Test-Path (Join-Path $BusinessDir "Resources\BusinessResources.resx"))
$businessResourcesDir = if ($hasBusiness) { Join-Path $BusinessDir "Resources" } else { "" }

function Save-ResxXml([xml]$xmlDoc, [string]$filePath) {
    $settings = [System.Xml.XmlWriterSettings]::new()
    $settings.Indent = $true
    $settings.IndentChars = "  "
    $settings.Encoding = [System.Text.Encoding]::UTF8
    $settings.OmitXmlDeclaration = $false

    $writer = [System.Xml.XmlWriter]::Create($filePath, $settings)
    try {
        $xmlDoc.Save($writer)
    }
    finally {
        $writer.Dispose()
    }
}

$serverFiles = @(Get-ChildItem -Path $ServerDir -Recurse -Include "*.razor", "*.cs" | Where-Object {
    $_.FullName -notmatch "[\\/](bin|obj|\.git|\.vs|Resources)[\\/]"
})

$businessFiles = if ($hasBusiness) {
    @(Get-ChildItem -Path $BusinessDir -Recurse -Include "*.razor", "*.cs" | Where-Object {
        $_.FullName -notmatch "[\\/](bin|obj|\.git|\.vs|Resources)[\\/]"
    })
} else {
    @()
}

function Process-LocalizationResource {
    param(
        [string]$ResourcesDir,
        [string]$ResourceBaseName,
        [string]$Pattern,
        [object[]]$FilesToScan,
        [System.Collections.Generic.HashSet[string]]$SharedKeysToIgnore = $null
    )

    $resxPath = Join-Path $ResourcesDir "$ResourceBaseName.resx"
    if (-not (Test-Path $resxPath)) {
        throw "$ResourceBaseName.resx not found at: $resxPath"
    }

    [xml]$resxXml = [System.IO.File]::ReadAllText($resxPath, [System.Text.Encoding]::UTF8)

    $existingKeys = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
    foreach ($dataNode in $resxXml.root.data) {
        if ($dataNode.name) {
            $null = $existingKeys.Add($dataNode.name)
        }
    }

    Write-Host "`n=== Processing $ResourceBaseName ($ResourcesDir) ===" -ForegroundColor Cyan
    Write-Host "Found $($existingKeys.Count) existing keys in $ResourceBaseName.resx" -ForegroundColor Gray

    $foundKeys = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
    foreach ($file in $FilesToScan) {
        $content = [System.IO.File]::ReadAllText($file.FullName)
        $matches = [System.Text.RegularExpressions.Regex]::Matches($content, $Pattern)
        foreach ($match in $matches) {
            $key = $match.Groups[1].Value
            if (-not [string]::IsNullOrWhiteSpace($key)) {
                if ($SharedKeysToIgnore -and $SharedKeysToIgnore.Contains($key)) {
                    continue
                }
                $null = $foundKeys.Add($key)
            }
        }
    }

    Write-Host "Discovered $($foundKeys.Count) unique localization keys in code." -ForegroundColor Cyan

    $seenLower = @{}
    $collisionCount = 0
    foreach ($k in $foundKeys) {
        $lower = $k.ToLowerInvariant()
        if ($seenLower.ContainsKey($lower) -and $seenLower[$lower] -ne $k) {
            Write-Warning "[$ResourceBaseName] Case collision detected: '$k' vs '$($seenLower[$lower])'"
            $collisionCount++
        } else {
            $seenLower[$lower] = $k
        }
    }

    $newKeys = @($foundKeys | Where-Object { -not $existingKeys.Contains($_) } | Sort-Object)
    $prunedKeys = @()

    if ($Prune) {
        $nodesToRemove = @()
        foreach ($dataNode in $resxXml.root.data) {
            if ($dataNode.name -and (-not $foundKeys.Contains($dataNode.name))) {
                $nodesToRemove += $dataNode
                $prunedKeys += $dataNode.name
            }
        }

        if ($nodesToRemove.Count -gt 0) {
            Write-Host "Found $($nodesToRemove.Count) orphaned keys to prune from $ResourceBaseName.resx:" -ForegroundColor Magenta
            $prunedKeys | ForEach-Object { Write-Host "  - $_" -ForegroundColor Magenta }

            if (-not $CheckOnly) {
                foreach ($node in $nodesToRemove) {
                    $null = $resxXml.root.RemoveChild($node)
                }
            }
        }
    }

    if ($newKeys.Count -gt 0) {
        Write-Host "Found $($newKeys.Count) new keys to append to $ResourceBaseName.resx:" -ForegroundColor Yellow
        $newKeys | ForEach-Object { Write-Host "  + $_" -ForegroundColor Yellow }
    }

    $activeKeys = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
    if ($Prune) {
        foreach ($k in $foundKeys) { $null = $activeKeys.Add($k) }
    } else {
        foreach ($k in $existingKeys) { $null = $activeKeys.Add($k) }
        foreach ($k in $foundKeys) { $null = $activeKeys.Add($k) }
    }

    if (-not $CheckOnly -and -not $PruneSatellitesOnly) {
        if ($newKeys.Count -gt 0) {
            foreach ($newKey in $newKeys) {
                $dataElem = $resxXml.CreateElement("data")
                $dataElem.SetAttribute("name", $newKey)
                $dataElem.SetAttribute("xml:space", "preserve")

                $valueElem = $resxXml.CreateElement("value")
                $valueElem.InnerText = $newKey
                $null = $dataElem.AppendChild($valueElem)

                $null = $resxXml.root.AppendChild($dataElem)
            }
        }

        if ($newKeys.Count -gt 0 -or $prunedKeys.Count -gt 0) {
            Save-ResxXml $resxXml $resxPath
            Write-Host "Saved updated $ResourceBaseName.resx (+$($newKeys.Count), -$($prunedKeys.Count))" -ForegroundColor Green
        }
    }

    $satellitePrunedTotal = 0
    if ($Prune -or $PruneSatellitesOnly) {
        $validKeys = if ($PruneSatellitesOnly) { $existingKeys } else { $foundKeys }
        $satelliteFiles = Get-ChildItem -Path $ResourcesDir -Filter "$ResourceBaseName.*.resx"
        foreach ($satFile in $satelliteFiles) {
            [xml]$satXml = [System.IO.File]::ReadAllText($satFile.FullName, [System.Text.Encoding]::UTF8)
            $satNodesToRemove = @()
            $seenSatKeys = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
            foreach ($dataNode in $satXml.root.data) {
                if ($dataNode.name) {
                    if ((-not $validKeys.Contains($dataNode.name)) -or ($seenSatKeys.Contains($dataNode.name))) {
                        $satNodesToRemove += $dataNode
                    } else {
                        $null = $seenSatKeys.Add($dataNode.name)
                    }
                }
            }
            if ($satNodesToRemove.Count -gt 0) {
                $satellitePrunedTotal += $satNodesToRemove.Count
                if ($CheckOnly) {
                    Write-Host "Found $($satNodesToRemove.Count) orphaned/duplicate keys in $($satFile.Name)" -ForegroundColor Magenta
                } else {
                    foreach ($node in $satNodesToRemove) {
                        $null = $satXml.root.RemoveChild($node)
                    }
                    Save-ResxXml $satXml $satFile.FullName
                    Write-Host "Pruned $($satNodesToRemove.Count) orphaned/duplicate keys from $($satFile.Name)" -ForegroundColor Green
                }
            }
        }
    }

    if ($newKeys.Count -eq 0 -and $prunedKeys.Count -eq 0 -and $satellitePrunedTotal -eq 0) {
        Write-Host "All keys in $ResourceBaseName.resx are up-to-date. No changes needed." -ForegroundColor Green
    }

    return [PSCustomObject]@{
        ResourceName     = $ResourceBaseName
        FoundCount       = $foundKeys.Count
        NewCount         = $newKeys.Count
        PrunedCount      = $prunedKeys.Count
        SatellitePruned  = $satellitePrunedTotal
        CaseCollisions   = $collisionCount
        ExistingKeys     = $existingKeys
        ActiveKeys       = $activeKeys
    }
}

# 1. Process Family Edition & Shared UI (AppResources.resx) — strictly from Spokes_Server only
$appPattern = '(?<![\w])(?:@?Loc|_loc|loc)\??\["([^"]+)"\]'
$appResult = Process-LocalizationResource -ResourcesDir $serverResourcesDir -ResourceBaseName "AppResources" -Pattern $appPattern -FilesToScan $serverFiles

$hasDrift = ($appResult.NewCount -gt 0) -or ($appResult.PrunedCount -gt 0) -or ($appResult.SatellitePruned -gt 0) -or ($appResult.CaseCollisions -gt 0)

# 2. Process Business Edition UI (BusinessResources.resx in Spokes_Business, when present and not -FamilyOnly)
if ($hasBusiness) {
    $bizPattern = '(?<![\w])(?:@?BizLoc|_bizLoc|bizLoc)\??\["([^"]+)"\]'
    $bizResult = Process-LocalizationResource -ResourcesDir $businessResourcesDir -ResourceBaseName "BusinessResources" -Pattern $bizPattern -FilesToScan $businessFiles -SharedKeysToIgnore $appResult.ActiveKeys
    $hasDrift = $hasDrift -or ($bizResult.NewCount -gt 0) -or ($bizResult.PrunedCount -gt 0) -or ($bizResult.SatellitePruned -gt 0) -or ($bizResult.CaseCollisions -gt 0)

    Write-Host "`n=== Extraction Complete ===" -ForegroundColor Cyan
    Write-Host "Family Edition (AppResources): $($appResult.FoundCount) active keys (+$($appResult.NewCount), -$($appResult.PrunedCount), sat -$($appResult.SatellitePruned))" -ForegroundColor Gray
    Write-Host "Business Edition (BusinessResources): $($bizResult.FoundCount) active keys (+$($bizResult.NewCount), -$($bizResult.PrunedCount), sat -$($bizResult.SatellitePruned))" -ForegroundColor Gray
} else {
    Write-Host "`n=== Extraction Complete (Standalone Family Mode) ===" -ForegroundColor Cyan
    Write-Host "Family Edition (AppResources): $($appResult.FoundCount) active keys (+$($appResult.NewCount), -$($appResult.PrunedCount), sat -$($appResult.SatellitePruned))" -ForegroundColor Gray
}

if ($CheckOnly -and $hasDrift) {
    Write-Error "Localization drift or case collisions detected. Run Extract-LocalizationKeys.ps1 -Prune to synchronize."
    exit 1
}
