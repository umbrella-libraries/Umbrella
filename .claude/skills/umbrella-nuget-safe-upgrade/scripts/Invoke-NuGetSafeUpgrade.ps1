[CmdletBinding()]
param(
    [ValidateSet('Analyze', 'Apply')]
    [string]$Mode = 'Analyze',

    [string]$RepoRoot,
    [string]$SolutionPath,
    [string]$ExclusionsPath = 'nuget-upgrade-exclusions.json',
    [string[]]$PackageId,
    [string[]]$Project,
    [string[]]$OverrideBlockedPackageId,
    [switch]$AllowPrerelease,
    [string]$ReportPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

. (Join-Path -Path $PSScriptRoot -ChildPath 'NuGetSafeUpgrade.Common.ps1')

function Get-RepoScopedTempReportPath {
    param(
        [string]$RootPath,
        [string]$FileStem
    )

    $sha256 = [System.Security.Cryptography.SHA256]::Create()
    try {
        $rootBytes = [System.Text.Encoding]::UTF8.GetBytes($RootPath.ToUpperInvariant())
        $hashBytes = $sha256.ComputeHash($rootBytes)
        $repoRootHash = ([System.BitConverter]::ToString($hashBytes)).Replace('-', '').Substring(0, 12).ToLowerInvariant()
    }
    finally {
        $sha256.Dispose()
    }

    return Join-Path -Path ([System.IO.Path]::GetTempPath()) -ChildPath "$FileStem-$repoRootHash.json"
}

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = Resolve-NuGetUpgradeRepoRoot
}
else {
    $RepoRoot = (Resolve-Path -Path $RepoRoot).Path
}

$SolutionPath = Get-NuGetUpgradeSolutionPath -RepoRoot $RepoRoot -SolutionPath $SolutionPath
$config = Get-NuGetUpgradeConfig -RepoRoot $RepoRoot -ConfigPath $ExclusionsPath
$inventory = Get-NuGetUpgradeInventory -RepoRoot $RepoRoot

$definitions = @($inventory.VersionDefinitions)

if ($null -ne $PackageId -and @($PackageId).Count -gt 0) {
    $definitions = $definitions | Where-Object {
        $requested = $_.PackageId
        $PackageId | Where-Object { $requested.Equals($_, [System.StringComparison]::OrdinalIgnoreCase) }
    }
}

if ($null -ne $Project -and @($Project).Count -gt 0) {
    $requestedProjects = $Project | ForEach-Object { $_.ToLowerInvariant() }
    $definitions = $definitions | Where-Object {
        foreach ($validation in @($_.ValidationReferences)) {
            $normalizedPath = $validation.RelativeProjectPath.ToLowerInvariant()
            $normalizedName = $validation.ProjectName.ToLowerInvariant()
            foreach ($requested in $requestedProjects) {
                if ($normalizedPath -eq $requested -or $normalizedName -eq $requested -or $normalizedPath.EndsWith($requested)) {
                    return $true
                }
            }
        }

        return $false
    }
}

[bool]$effectiveAllowPrerelease = $AllowPrerelease.IsPresent -or [bool]$config.Options.AllowPrerelease
$overrideIds = @(@($OverrideBlockedPackageId) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | ForEach-Object { $_.ToLowerInvariant() })

$report = [ordered]@{
    mode = $Mode
    repoRoot = $RepoRoot
    solutionPath = $SolutionPath
    exclusionsPath = $config.Path
    options = [ordered]@{
        packageIds = @($PackageId | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
        projects = @($Project | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
        overrideBlockedPackageIds = @($OverrideBlockedPackageId | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
        allowPrerelease = $effectiveAllowPrerelease
        frameworkMajorOverrides = $config.FrameworkMajorOverrides
    }
    successful = New-Object System.Collections.Generic.List[object]
    skipped = New-Object System.Collections.Generic.List[object]
    blocked = New-Object System.Collections.Generic.List[object]
    warnings = New-Object System.Collections.Generic.List[string]
}

# Set once a candidate has been restored, so the run ends with a restore of the files as
# they are left on disk instead of leaving obj folders resolved at a rejected candidate.
$candidateRestored = $false

foreach ($definition in $definitions) {
    $exclusion = Test-NuGetUpgradePackageExcluded -PackageId $definition.PackageId -Config $config
    if ($exclusion.IsExcluded) {
        $report.skipped.Add([pscustomobject]@{
            packageId = $definition.PackageId
            currentVersion = $definition.CurrentVersion
            file = $definition.RelativePath
            reason = "Excluded by '$($exclusion.Rule)': $($exclusion.Reason)"
        })
        continue
    }

    $unsupportedVersionReason = Get-NuGetUpgradeUnsupportedVersionReason -Version $definition.CurrentVersion
    if ($null -ne $unsupportedVersionReason) {
        $report.skipped.Add([pscustomobject]@{
            packageId = $definition.PackageId
            currentVersion = $definition.CurrentVersion
            file = $definition.RelativePath
            reason = $unsupportedVersionReason
        })
        continue
    }

    $currentInfo = ConvertTo-NuGetUpgradeVersionInfo -Version $definition.CurrentVersion
    $availableVersions = @(
        Get-NuGetUpgradeAvailableVersions -PackageId $definition.PackageId -RepoRoot $RepoRoot |
        ForEach-Object { ConvertTo-NuGetUpgradeVersionInfo -Version $_ } |
        Where-Object {
            ($effectiveAllowPrerelease -or -not $_.IsPrerelease) -and
            (Compare-NuGetUpgradeVersionInfo -Left $_ -Right $currentInfo) -gt 0
        } |
        Sort-Object -Property Major, Minor, Patch, Revision, @{ Expression = { if ($_.IsPrerelease) { 0 } else { 1 } } }, Suffix -Descending
    )

    if (@($availableVersions).Count -eq 0) {
        $report.skipped.Add([pscustomobject]@{
            packageId = $definition.PackageId
            currentVersion = $definition.CurrentVersion
            file = $definition.RelativePath
            reason = 'No newer allowed versions were found.'
        })
        continue
    }

    $attemptReasons = New-Object System.Collections.Generic.List[string]
    $selectedCandidate = $null

    $allValidationFrameworks = @(
        Sort-NuGetUpgradeTargetFrameworks -Frameworks @(
            $definition.ValidationReferences | ForEach-Object {
                foreach ($fw in @($_.TargetFrameworks)) { $fw }
            } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique
        )
    )

    foreach ($candidate in $availableVersions) {
        $candidateVersion = $candidate.Original
        $candidateGuardrailViolations = Test-NuGetUpgradeCandidateAgainstGuardrails -Definition $definition -CandidateVersion $candidateVersion -FrameworkCoupledFamilies $config.FrameworkCoupledFamilies -FrameworkMajorOverrides $config.FrameworkMajorOverrides
        $isOverride = $overrideIds -contains $definition.PackageId.ToLowerInvariant()

        # Frameworks where the candidate's own major exceeds the coupled-family cap. Treat these
        # the same way as transitive-graph violations: when the reference can be split per
        # framework, the capped TFMs keep the current version and the rest take the upgrade.
        # Only reject the candidate outright when no split is possible.
        $guardrailBlockedFrameworks = @()
        if (@($candidateGuardrailViolations).Count -gt 0 -and -not $isOverride) {
            $guardrailBlockedFrameworks = @(Sort-NuGetUpgradeTargetFrameworks -Frameworks (
                @($candidateGuardrailViolations | ForEach-Object { $_.TargetFramework }) | Select-Object -Unique
            ))

            $guardrailAllowedFrameworks = @($allValidationFrameworks | Where-Object { $guardrailBlockedFrameworks -notcontains $_ })

            $canSplitGuardrail = $guardrailAllowedFrameworks.Count -gt 0 -and
                                 [string]::IsNullOrWhiteSpace($definition.Condition) -and
                                 $definition.ItemName -eq 'PackageReference'

            if (-not $canSplitGuardrail) {
                foreach ($violation in $candidateGuardrailViolations) {
                    $attemptReasons.Add(
                        "Candidate $candidateVersion exceeds the allowed major version for $($violation.Project) ($($violation.TargetFramework)): max major $($violation.MaxAllowedMajor)."
                    )
                }
                continue
            }
        }

        $originalContent = Get-Content -Path $definition.FilePath -Raw -ErrorAction Stop

        try {
            # Validate the split state itself, so restore and the graph check see exactly what
            # would be committed rather than an over-cap version applied to every TFM.
            if ($guardrailBlockedFrameworks.Count -gt 0) {
                Split-NuGetUpgradePackageReference -FilePath $definition.FilePath -ItemName $definition.ItemName -PackageId $definition.PackageId -CurrentVersion $definition.CurrentVersion -NewVersion $candidateVersion -UpgradeFrameworks @($allValidationFrameworks | Where-Object { $guardrailBlockedFrameworks -notcontains $_ }) -KeepFrameworks $guardrailBlockedFrameworks
            }
            else {
                Set-NuGetUpgradeVersionInFile -FilePath $definition.FilePath -ItemName $definition.ItemName -PackageId $definition.PackageId -CurrentVersion $definition.CurrentVersion -NewVersion $candidateVersion -ItemIndex $definition.ItemIndex
            }

            $restoreTargets = if (@($definition.ValidationReferences).Count -gt 0) {
                @($definition.ValidationReferences | Select-Object -ExpandProperty ProjectPath -Unique)
            }
            else {
                @($SolutionPath)
            }

            $restoreSucceeded = $true
            $restoreMessages = New-Object System.Collections.Generic.List[string]

            foreach ($restoreTarget in $restoreTargets) {
                $candidateRestored = $true
                $restore = Invoke-NuGetUpgradeRestore -Path $restoreTarget
                if ($restore.ExitCode -ne 0) {
                    $restoreSucceeded = $false
                    $restoreMessages.Add($restore.Output)
                    break
                }
            }

            if (-not $restoreSucceeded) {
                $attemptReasons.Add("Candidate $candidateVersion failed restore: $($restoreMessages -join ' ')")
                continue
            }

            $graphViolationsByFramework = @{}

            foreach ($validation in @($definition.ValidationReferences)) {
                foreach ($framework in @($validation.TargetFrameworks)) {
                    $resolvedPackages = Get-NuGetUpgradeResolvedPackages -ProjectPath $validation.ProjectPath -TargetFramework $framework
                    $violations = @(Test-NuGetUpgradeResolvedPackages -ResolvedPackages $resolvedPackages -TargetFramework $framework -FrameworkCoupledFamilies $config.FrameworkCoupledFamilies -FrameworkMajorOverrides $config.FrameworkMajorOverrides)
                    if ($violations.Count -gt 0) {
                        if (-not $graphViolationsByFramework.ContainsKey($framework)) {
                            $graphViolationsByFramework[$framework] = New-Object System.Collections.Generic.List[object]
                        }
                        foreach ($v in $violations) {
                            $graphViolationsByFramework[$framework].Add([pscustomobject]@{
                                Project = $validation.RelativeProjectPath
                                TargetFramework = $framework
                                PackageId = $v.PackageId
                                Version = $v.Version
                                Kind = $v.Kind
                                MaxAllowedMajor = $v.MaxAllowedMajor
                            })
                        }
                    }
                }
            }

            $graphBlockedFrameworks = @(Sort-NuGetUpgradeTargetFrameworks -Frameworks $graphViolationsByFramework.Keys)

            # Legacy TFMs with an explicit framework-major baseline allow package major bumps
            # after restore and graph validation. Unconfigured legacy TFMs retain their guard.
            $candidateMajorVersion = (ConvertTo-NuGetUpgradeVersionInfo -Version $candidateVersion).Major
            $currentMajorVersion   = (ConvertTo-NuGetUpgradeVersionInfo -Version $definition.CurrentVersion).Major
            $legacyMajorBumpFrameworks = @()
            if ($candidateMajorVersion -gt $currentMajorVersion) {
                $legacyMajorBumpFrameworks = @($allValidationFrameworks | Where-Object {
                    ($_ -match '^netstandard' -or $_ -match '^net4') -and
                    $null -eq (Get-NuGetUpgradeFrameworkMajor -TargetFramework $_ -FrameworkMajorOverrides $config.FrameworkMajorOverrides)
                })
                if ($legacyMajorBumpFrameworks.Count -gt 0) {
                    $graphBlockedFrameworks = @(Sort-NuGetUpgradeTargetFrameworks -Frameworks (
                        @($graphBlockedFrameworks + $legacyMajorBumpFrameworks) | Select-Object -Unique
                    ))
                }
            }

            # Fold the direct-reference cap violations in, so the split decision below sees the
            # full set of TFMs that must keep the current version.
            if ($guardrailBlockedFrameworks.Count -gt 0) {
                $graphBlockedFrameworks = @(Sort-NuGetUpgradeTargetFrameworks -Frameworks (
                    @($graphBlockedFrameworks + $guardrailBlockedFrameworks) | Select-Object -Unique
                ))
            }

            $graphAllowedFrameworks = @(Sort-NuGetUpgradeTargetFrameworks -Frameworks (
                @($allValidationFrameworks | Where-Object { $graphBlockedFrameworks -notcontains $_ })
            ))

            if ($graphBlockedFrameworks.Count -gt 0 -and -not $isOverride) {
                $canSplit = $graphAllowedFrameworks.Count -gt 0 -and
                            [string]::IsNullOrWhiteSpace($definition.Condition) -and
                            $definition.ItemName -eq 'PackageReference'

                if ($canSplit) {
                    $splitEncoding = Get-NuGetUpgradeFileEncoding -Path $definition.FilePath
                    Write-NuGetUpgradeFileContent -Path $definition.FilePath -Content $originalContent -Encoding $splitEncoding
                    if ($Mode -eq 'Apply') {
                        Split-NuGetUpgradePackageReference -FilePath $definition.FilePath -ItemName $definition.ItemName -PackageId $definition.PackageId -CurrentVersion $definition.CurrentVersion -NewVersion $candidateVersion -UpgradeFrameworks $graphAllowedFrameworks -KeepFrameworks $graphBlockedFrameworks
                    }
                    $selectedCandidate = [pscustomobject]@{
                        packageId = $definition.PackageId
                        currentVersion = $definition.CurrentVersion
                        newVersion = $candidateVersion
                        file = $definition.RelativePath
                        upgradeFrameworks = @($graphAllowedFrameworks)
                        keepFrameworks = @($graphBlockedFrameworks)
                        validationProjects = @($definition.ValidationReferences | ForEach-Object { $_.RelativeProjectPath })
                        action = if ($Mode -eq 'Apply') { 'Applied (split by framework)' } else { 'Analyzed (split candidate)' }
                    }
                } else {
                    foreach ($fwEntry in $graphViolationsByFramework.GetEnumerator()) {
                        foreach ($violation in $fwEntry.Value) {
                            $attemptReasons.Add(
                                "Candidate $candidateVersion resolves $($violation.PackageId) $($violation.Version) ($($violation.Kind)) for $($violation.Project) [$($violation.TargetFramework)], above max major $($violation.MaxAllowedMajor)."
                            )
                        }
                    }
                    foreach ($legacyFw in $legacyMajorBumpFrameworks) {
                        $attemptReasons.Add(
                            "Candidate $candidateVersion is a major-version bump ($currentMajorVersion to $candidateMajorVersion) blocked for legacy TFM [$legacyFw]."
                        )
                    }
                    foreach ($violation in $candidateGuardrailViolations) {
                        $attemptReasons.Add(
                            "Candidate $candidateVersion exceeds the allowed major version for $($violation.Project) ($($violation.TargetFramework)): max major $($violation.MaxAllowedMajor)."
                        )
                    }
                    continue
                }
            } else {
                $selectedCandidate = [pscustomobject]@{
                    packageId = $definition.PackageId
                    currentVersion = $definition.CurrentVersion
                    newVersion = $candidateVersion
                    file = $definition.RelativePath
                    validationProjects = @($definition.ValidationReferences | ForEach-Object { $_.RelativeProjectPath })
                    action = if ($Mode -eq 'Apply') { 'Applied' } else { 'Analyzed' }
                }

                if ($Mode -eq 'Analyze') {
                    $encoding = Get-NuGetUpgradeFileEncoding -Path $definition.FilePath
                    Write-NuGetUpgradeFileContent -Path $definition.FilePath -Content $originalContent -Encoding $encoding
                }
            }

            break
        }
        finally {
            if ($null -eq $selectedCandidate) {
                $encoding = Get-NuGetUpgradeFileEncoding -Path $definition.FilePath
                Write-NuGetUpgradeFileContent -Path $definition.FilePath -Content $originalContent -Encoding $encoding
            }
        }
    }

    if ($null -ne $selectedCandidate) {
        $report.successful.Add($selectedCandidate)
        continue
    }

    $report.blocked.Add([pscustomobject]@{
        packageId = $definition.PackageId
        currentVersion = $definition.CurrentVersion
        file = $definition.RelativePath
        reasons = @($attemptReasons | Select-Object -Unique)
        options = @(
            "Skip $($definition.PackageId)"
            "Review the package family and target-framework constraints"
            "Rerun with -OverrideBlockedPackageId $($definition.PackageId) after manual review"
        )
    })
}

if ($candidateRestored) {
    $finalRestore = Invoke-NuGetUpgradeRestore -Path $SolutionPath
    if ($finalRestore.ExitCode -ne 0) {
        $report.warnings.Add("The closing restore of '$SolutionPath' failed, so obj folders may still hold a tested candidate; run dotnet restore before building: $($finalRestore.Output)")
    }
}

$reportObject = [pscustomobject]$report

if ([string]::IsNullOrWhiteSpace($ReportPath)) {
    $ReportPath = Get-RepoScopedTempReportPath -RootPath $RepoRoot -FileStem 'umbrella-nuget-safe-upgrade-report'
}
elseif (-not [System.IO.Path]::IsPathRooted($ReportPath)) {
    $ReportPath = Join-Path -Path $RepoRoot -ChildPath $ReportPath
}

$reportDirectory = Split-Path -Path $ReportPath -Parent
if (-not [string]::IsNullOrWhiteSpace($reportDirectory) -and -not (Test-Path -Path $reportDirectory)) {
    New-Item -Path $reportDirectory -ItemType Directory -Force | Out-Null
}

$reportObject | ConvertTo-Json -Depth 100 | Set-Content -Path $ReportPath -Encoding utf8

Write-Host ("NuGet safe upgrade mode: {0}`nReport written to: {1}`n" -f $Mode, $ReportPath)
Write-Host ("Successful items: {0}" -f $reportObject.successful.Count)
foreach ($item in $reportObject.successful) {
    $line = "  - $($item.packageId): $($item.currentVersion) -> $($item.newVersion) [$($item.action)]"
    $hasUpgradeFrameworks = ($item | Get-Member -Name upgradeFrameworks -MemberType NoteProperty) -ne $null
    if ($hasUpgradeFrameworks) {
        $line += " (upgrade: $($item.upgradeFrameworks -join ', '); keep: $($item.keepFrameworks -join ', '))"
    }
    Write-Host $line
}

Write-Host ""
Write-Host ("Skipped items: {0}" -f $reportObject.skipped.Count)
foreach ($item in $reportObject.skipped) {
    Write-Host "  - $($item.packageId): $($item.reason)"
}

Write-Host ""
Write-Host ("Blocked items: {0}" -f $reportObject.blocked.Count)
foreach ($item in $reportObject.blocked) {
    Write-Host "  - $($item.packageId):"
    foreach ($reason in @($item.reasons)) {
        Write-Host "      * $reason"
    }
    Write-Host "      * Options: $($item.options -join '; ')"
}

foreach ($warning in $reportObject.warnings) {
    Write-Host ""
    Write-Warning $warning
}
