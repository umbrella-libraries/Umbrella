[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

. (Join-Path -Path $PSScriptRoot -ChildPath 'NuGetSafeUpgrade.Common.ps1')

function Assert-NuGetUpgradeTest {
    param(
        [bool]$Condition,
        [string]$Message
    )

    if (-not $Condition) {
        throw $Message
    }
}

$testRoot = Join-Path -Path ([System.IO.Path]::GetTempPath()) -ChildPath ('umbrella-nuget-safe-upgrade-' + [guid]::NewGuid().ToString('N'))
[System.IO.Directory]::CreateDirectory($testRoot) | Out-Null

try {
    $solutionTestRoot = Join-Path $testRoot 'solution-discovery'
    $nestedSolutionDirectory = Join-Path $solutionTestRoot 'src'
    [System.IO.Directory]::CreateDirectory($nestedSolutionDirectory) | Out-Null
    $slnx = Join-Path $solutionTestRoot 'Example.slnx'
    [System.IO.File]::WriteAllText($slnx, '<Solution />')
    Assert-NuGetUpgradeTest -Condition ((Resolve-NuGetUpgradeRepoRoot -StartPath $nestedSolutionDirectory) -eq $solutionTestRoot) -Message 'An SLNX-only repository was not discovered from a subdirectory.'
    Assert-NuGetUpgradeTest -Condition ((Get-NuGetUpgradeSolutionPath -RepoRoot $solutionTestRoot) -eq $slnx) -Message 'The SLNX was not selected automatically.'
    $sln = Join-Path $solutionTestRoot 'Example.sln'
    [System.IO.File]::WriteAllText($sln, '')
    Assert-NuGetUpgradeTest -Condition ((Get-NuGetUpgradeSolutionPath -RepoRoot $solutionTestRoot) -eq $sln) -Message 'Discovery no longer prefers the existing SLN.'
    Assert-NuGetUpgradeTest -Condition ((Get-NuGetUpgradeSolutionPath -RepoRoot $solutionTestRoot -SolutionPath 'Example.slnx') -eq $slnx) -Message 'An explicit SLNX path was not respected.'

    # Exercise the configured source selection and NuGet's structured search response offline.
    & {
        $feedTestRoot = Join-Path $testRoot 'package-sources'
        [System.IO.Directory]::CreateDirectory($feedTestRoot) | Out-Null
        $baseConfigPath = Join-Path $feedTestRoot 'base.config'
        $repoConfigPath = Join-Path $feedTestRoot 'NuGet.Config'
        [System.IO.File]::WriteAllText($baseConfigPath, '<configuration><packageSourceMapping><packageSource key="Public"><package pattern="*" /></packageSource><packageSource key="Shared"><package pattern="Example.*" /></packageSource></packageSourceMapping></configuration>')
        [System.IO.File]::WriteAllText($repoConfigPath, @'
<configuration>
  <disabledPackageSources><add key="Disabled Mirror" value="true" /></disabledPackageSources>
  <packageSourceMapping>
    <packageSource key="Private"><package pattern="Example.Private.*" /></packageSource>
    <packageSource key="Exact"><package pattern="Example.Private.Exact" /></packageSource>
    <packageSource key="Disabled Mirror"><package pattern="Example.Private.*" /></packageSource>
  </packageSourceMapping>
</configuration>
'@)

        function dotnet {
            $global:LASTEXITCODE = 0
            Assert-NuGetUpgradeTest -Condition ((Get-Location).Path -eq $feedTestRoot) -Message 'NuGet did not run from the target repository.'
            if ($args[0] -eq 'nuget') {
                return @($repoConfigPath, $baseConfigPath)
            }
            Assert-NuGetUpgradeTest -Condition ($args[0] -eq 'package' -and $args[1] -eq 'search' -and $args -contains '--exact-match' -and $args -contains '--prerelease') -Message 'Version lookup did not request an exact NuGet search with prerelease metadata.'
            Assert-NuGetUpgradeTest -Condition (($args[-2..-1] -join ',') -eq '--source,Private') -Message 'The private package query reached an unrelated or disabled source.'
            if ($args[2] -eq 'Example.Private.Missing') {
                return '{"version":2,"problems":[],"searchResult":[{"sourceName":"Private","packages":[]}]}'
            }
            if ($args[2] -eq 'Example.Private.Failed') {
                return '{"version":2,"problems":[],"searchResult":[{"sourceName":"Private","problems":[{"level":"Error","text":"401 Unauthorized"}]}]}'
            }
            return '{"version":2,"problems":[],"searchResult":[{"sourceName":"Private","packages":[{"id":"Example.Private.Package","version":"2.0.0"},{"id":"Example.Private.Package","version":"3.0.0-preview.1"}]}]}'
        }

        $versions = @(Get-NuGetUpgradeAvailableVersions -PackageId 'Example.Private.Package' -RepoRoot $feedTestRoot)
        Assert-NuGetUpgradeTest -Condition (($versions -join ',') -eq '2.0.0,3.0.0-preview.1') -Message 'The search did not return the private package versions.'
        $sourceMapping = Get-NuGetUpgradeSourceMapping -RepoRoot $feedTestRoot
        Assert-NuGetUpgradeTest -Condition ((Get-NuGetUpgradeMappedSources -PackageId 'Example.Private.Exact' -Mapping $sourceMapping) -eq 'Exact') -Message 'An exact mapping did not beat a prefix mapping.'
        Assert-NuGetUpgradeTest -Condition ((Get-NuGetUpgradeMappedSources -PackageId 'Public.Package' -Mapping $sourceMapping) -eq 'Public') -Message 'The inherited wildcard mapping was not used.'
        Assert-NuGetUpgradeTest -Condition (@(Get-NuGetUpgradeAvailableVersions -PackageId 'Example.Private.Missing' -RepoRoot $feedTestRoot).Count -eq 0) -Message 'A successful empty search returned package versions.'
        $failure = ''
        try {
            $null = Get-NuGetUpgradeAvailableVersions -PackageId 'Example.Private.Failed' -RepoRoot $feedTestRoot
        }
        catch {
            $failure = $_.Exception.Message
        }
        Assert-NuGetUpgradeTest -Condition ($failure -like "*'Private'*401 Unauthorized*") -Message 'A private feed error with a zero exit code was incorrectly treated as an empty result.'
    }

    if ($env:OS -eq 'Windows_NT') {
        Add-Type -TypeDefinition @'
using System.IO;
using System.Threading;
public static class NuGetUpgradeLockFixture {
    public static Thread HoldFile(string path) {
        var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var thread = new Thread(() => { Thread.Sleep(500); stream.Dispose(); });
        thread.Start();
        return thread;
    }
}
'@
        $lockedFilePath = Join-Path $testRoot 'locked.props'
        [System.IO.File]::WriteAllText($lockedFilePath, 'before')
        $lockThread = [NuGetUpgradeLockFixture]::HoldFile($lockedFilePath)
        Write-NuGetUpgradeFileContent -Path $lockedFilePath -Content 'after' -Encoding ([System.Text.UTF8Encoding]::new($true))
        $lockThread.Join()
        $writtenBytes = [System.IO.File]::ReadAllBytes($lockedFilePath)
        Assert-NuGetUpgradeTest -Condition ((Get-Content -LiteralPath $lockedFilePath -Raw) -eq 'after') -Message 'A transient sharing lock prevented the package-file write.'
        Assert-NuGetUpgradeTest -Condition ($writtenBytes[0] -eq 0xEF -and $writtenBytes[1] -eq 0xBB -and $writtenBytes[2] -eq 0xBF) -Message 'The retry writer did not preserve the requested encoding.'
    }
    $nonTransientFailure = $false
    try { Write-NuGetUpgradeFileContent -Path $testRoot -Content 'invalid target' -Encoding ([System.Text.UTF8Encoding]::new($false)) }
    catch { $nonTransientFailure = $true }
    Assert-NuGetUpgradeTest -Condition $nonTransientFailure -Message 'A non-sharing write failure was suppressed.'

    $policyTestRoot = Join-Path -Path $testRoot -ChildPath 'framework-policy'
    [System.IO.Directory]::CreateDirectory($policyTestRoot) | Out-Null
    $policyConfigPath = Join-Path $policyTestRoot 'nuget-upgrade-exclusions.json'
    $policyConfigContent = '{"packages":[],"patterns":[],"frameworkCoupledFamilies":["Microsoft.Extensions.","System.Text.Json"],"frameworkMajorOverrides":{"netstandard2.0":10,"net462":10},"options":{"allowPrerelease":false}}'
    [System.IO.File]::WriteAllText($policyConfigPath, $policyConfigContent, [System.Text.UTF8Encoding]::new($false))
    $policyConfig = Get-NuGetUpgradeConfig -RepoRoot $policyTestRoot
    $policyArguments = @{
        FrameworkCoupledFamilies = $policyConfig.FrameworkCoupledFamilies
        FrameworkMajorOverrides = $policyConfig.FrameworkMajorOverrides
    }
    Assert-NuGetUpgradeTest -Condition ($policyConfig.FrameworkMajorOverrides['netstandard2.0'] -eq 10) -Message 'The configured netstandard2.0 baseline was not loaded.'
    Assert-NuGetUpgradeTest -Condition ($policyConfig.FrameworkMajorOverrides['net462'] -eq 10) -Message 'The configured net462 baseline was not loaded.'
    foreach ($policyFramework in @('netstandard2.0', 'net462', 'net8.0', 'net9.0', 'net10.0')) {
        $policyCap = Get-NuGetUpgradeGuardrail -PackageId 'System.Text.Json' -TargetFramework $policyFramework -CurrentVersion '6.0.11' @policyArguments
        $expectedCap = if ($policyFramework -eq 'net8.0') { 8 } elseif ($policyFramework -eq 'net9.0') { 9 } else { 10 }
        Assert-NuGetUpgradeTest -Condition ($policyCap -eq $expectedCap) -Message "Incorrect direct-package cap for $policyFramework."
        $policyDefinition = [pscustomobject]@{
            PackageId = 'System.Text.Json'
            CurrentVersion = '6.0.11'
            ValidationReferences = @([pscustomobject]@{ RelativeProjectPath = 'Policy.csproj'; TargetFrameworks = @($policyFramework) })
        }
        $directViolations = @(Test-NuGetUpgradeCandidateAgainstGuardrails -Definition $policyDefinition -CandidateVersion '10.0.5' @policyArguments)
        $expectedViolationCount = if ($expectedCap -lt 10) { 1 } else { 0 }
        Assert-NuGetUpgradeTest -Condition ($directViolations.Count -eq $expectedViolationCount) -Message "Incorrect direct-package decision for $policyFramework."
        $resolvedPolicyPackages = @(
            [pscustomobject]@{ PackageId = 'Microsoft.Extensions.Logging.Abstractions'; Version = '10.0.5'; Kind = 'Transitive' }
            [pscustomobject]@{ PackageId = 'Microsoft.Extensions.DependencyInjection.Abstractions'; Version = '10.0.5'; Kind = 'Transitive' }
            [pscustomobject]@{ PackageId = 'System.Text.Json'; Version = '10.0.5'; Kind = 'Transitive' }
        )
        $transitiveViolations = @(Test-NuGetUpgradeResolvedPackages -ResolvedPackages $resolvedPolicyPackages -TargetFramework $policyFramework @policyArguments)
        Assert-NuGetUpgradeTest -Condition ($transitiveViolations.Count -eq (3 * $expectedViolationCount)) -Message "Incorrect transitive-package decision for $policyFramework."
    }
    $futurePackage = @([pscustomobject]@{ PackageId = 'System.Text.Json'; Version = '11.0.0'; Kind = 'Transitive' })
    foreach ($legacyFramework in @('netstandard2.0', 'net462')) {
        $futureViolations = @(Test-NuGetUpgradeResolvedPackages -ResolvedPackages $futurePackage -TargetFramework $legacyFramework @policyArguments)
        Assert-NuGetUpgradeTest -Condition ($futureViolations.Count -eq 1 -and $futureViolations[0].MaxAllowedMajor -eq 10) -Message "The $legacyFramework transitive cap allowed major 11."
        $policyDefinition.ValidationReferences[0].TargetFrameworks = @($legacyFramework)
        $futureDirectViolations = @(Test-NuGetUpgradeCandidateAgainstGuardrails -Definition $policyDefinition -CandidateVersion '11.0.0' @policyArguments)
        Assert-NuGetUpgradeTest -Condition ($futureDirectViolations.Count -eq 1) -Message "The $legacyFramework direct framework-coupled cap allowed major 11."
    }
    $legacyCap = Get-NuGetUpgradeGuardrail -PackageId 'System.Text.Json' -TargetFramework 'net48' -CurrentVersion '6.0.11' @policyArguments
    Assert-NuGetUpgradeTest -Condition ($legacyCap -eq 6) -Message 'An unconfigured .NET Framework target lost its existing direct-package cap.'
    $oldConfigContent = $policyConfigContent.Replace(',"frameworkMajorOverrides":{"netstandard2.0":10,"net462":10}', '')
    [System.IO.File]::WriteAllText($policyConfigPath, $oldConfigContent, [System.Text.UTF8Encoding]::new($false))
    $oldConfig = Get-NuGetUpgradeConfig -RepoRoot $policyTestRoot
    Assert-NuGetUpgradeTest -Condition ($oldConfig.FrameworkMajorOverrides.Count -eq 0) -Message 'An existing configuration acquired an implicit framework override.'
    $missingConfig = Get-NuGetUpgradeConfig -RepoRoot $testRoot
    Assert-NuGetUpgradeTest -Condition ($missingConfig.FrameworkMajorOverrides.Count -eq 0) -Message 'A missing configuration acquired an implicit framework override.'
    foreach ($invalidOverride in @('{"net8.0":10}', '{"netstandard2.0":4}', '{"netstandard2.0":10.5}', '{"netstandard2.0":"10"}', 'null')) {
        $invalidConfigContent = $policyConfigContent.Replace('{"netstandard2.0":10,"net462":10}', $invalidOverride)
        [System.IO.File]::WriteAllText($policyConfigPath, $invalidConfigContent, [System.Text.UTF8Encoding]::new($false))
        $invalidConfigRejected = $false
        try { $null = Get-NuGetUpgradeConfig -RepoRoot $policyTestRoot } catch { $invalidConfigRejected = $true }
        Assert-NuGetUpgradeTest -Condition $invalidConfigRejected -Message "Invalid framework override was accepted: $invalidOverride."
    }
    [System.IO.File]::WriteAllText($policyConfigPath, $policyConfigContent, [System.Text.UTF8Encoding]::new($false))

    # Exercise the full workflow without network access, including major-bump policy,
    # graph-cap rejection, failed restore rollback, and framework-specific splitting.
    $workflowTestRoot = Join-Path $testRoot 'workflow-policy'
    [System.IO.Directory]::CreateDirectory($workflowTestRoot) | Out-Null
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Invoke-NuGetSafeUpgrade.ps1') -Destination $workflowTestRoot
    $workflowStubs = @'
function Get-NuGetUpgradeAvailableVersions { param([string]$PackageId, [string]$RepoRoot) return @('2.0.0') }
function Invoke-NuGetUpgradeRestore {
    param([string]$Path)
    if (Test-Path -LiteralPath (Join-Path (Split-Path $Path -Parent) 'fail-restore')) {
        return [pscustomobject]@{ ExitCode = 1; Output = 'NU1202: No assets compatible with the requested target framework.' }
    }
    return [pscustomobject]@{ ExitCode = 0; Output = 'Restore succeeded.' }
}
function Get-NuGetUpgradeResolvedPackages {
    param([string]$ProjectPath, [string]$TargetFramework)
    $versionPath = Join-Path (Split-Path $ProjectPath -Parent) 'resolved-version.txt'
    return @([pscustomobject]@{ PackageId = 'System.Text.Json'; Version = (Get-Content -LiteralPath $versionPath -Raw).Trim(); Kind = 'Transitive' })
}
'@
    $workflowCommon = (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'NuGetSafeUpgrade.Common.ps1') -Raw) + [Environment]::NewLine + $workflowStubs
    [System.IO.File]::WriteAllText((Join-Path $workflowTestRoot 'NuGetSafeUpgrade.Common.ps1'), $workflowCommon, [System.Text.UTF8Encoding]::new($false))
    [System.IO.File]::WriteAllText((Join-Path $workflowTestRoot 'Policy.sln'), '', [System.Text.UTF8Encoding]::new($false))
    [System.IO.File]::WriteAllText((Join-Path $workflowTestRoot 'nuget-upgrade-exclusions.json'), $policyConfigContent, [System.Text.UTF8Encoding]::new($false))
    $workflowProjectPath = Join-Path $workflowTestRoot 'Policy.csproj'
    $workflowProjectContent = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>netstandard2.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include="Example.Package" Version="1.0.0" /></ItemGroup></Project>'
    [System.IO.File]::WriteAllText($workflowProjectPath, $workflowProjectContent, [System.Text.UTF8Encoding]::new($false))
    $workflowReportPath = Join-Path $workflowTestRoot 'report.json'
    $resolvedVersionPath = Join-Path $workflowTestRoot 'resolved-version.txt'
    $testPowerShellPath = (Get-Process -Id $PID).Path
    foreach ($workflowScenario in @('compatible', 'above-cap', 'incompatible-assets', 'unconfigured-legacy', 'net462-compatible', 'net462-above-cap', 'net462-incompatible-assets', 'net462-unconfigured-legacy', 'framework-split')) {
        $scenarioConfig = if ($workflowScenario -like '*unconfigured-legacy') { $oldConfigContent } else { $policyConfigContent }
        [System.IO.File]::WriteAllText((Join-Path $workflowTestRoot 'nuget-upgrade-exclusions.json'), $scenarioConfig, [System.Text.UTF8Encoding]::new($false))
        $scenarioProject = if ($workflowScenario -eq 'framework-split') { $workflowProjectContent.Replace('<TargetFramework>netstandard2.0</TargetFramework>', '<TargetFrameworks>netstandard2.0;net462;net8.0;net9.0;net10.0</TargetFrameworks>') } elseif ($workflowScenario -like 'net462-*') { $workflowProjectContent.Replace('netstandard2.0', 'net462') } else { $workflowProjectContent }
        [System.IO.File]::WriteAllText($workflowProjectPath, $scenarioProject, [System.Text.UTF8Encoding]::new($false))
        $resolvedVersion = if ($workflowScenario -like '*above-cap') { '11.0.0' } else { '10.0.5' }
        [System.IO.File]::WriteAllText($resolvedVersionPath, $resolvedVersion, [System.Text.UTF8Encoding]::new($false))
        $failRestorePath = Join-Path $workflowTestRoot 'fail-restore'
        if ($workflowScenario -like '*incompatible-assets') { [System.IO.File]::WriteAllText($failRestorePath, '') }
        elseif (Test-Path -LiteralPath $failRestorePath) { Remove-Item -LiteralPath $failRestorePath }
        $workflowOutput = & $testPowerShellPath -NoProfile -ExecutionPolicy Bypass -File (Join-Path $workflowTestRoot 'Invoke-NuGetSafeUpgrade.ps1') -Mode Analyze -RepoRoot $workflowTestRoot -PackageId 'Example.Package' -ReportPath $workflowReportPath 2>&1
        Assert-NuGetUpgradeTest -Condition ($LASTEXITCODE -eq 0) -Message ("Workflow scenario $workflowScenario failed: " + ($workflowOutput -join [Environment]::NewLine))
        $workflowReport = Read-NuGetUpgradeJsonFile -Path $workflowReportPath
        $scenarioAllowed = $workflowScenario -eq 'compatible' -or $workflowScenario -eq 'net462-compatible' -or $workflowScenario -eq 'framework-split'
        Assert-NuGetUpgradeTest -Condition (($workflowReport.successful.Count -eq 1) -eq $scenarioAllowed) -Message "Unexpected upgrade decision for $workflowScenario."
        Assert-NuGetUpgradeTest -Condition (($workflowReport.blocked.Count -eq 1) -eq (-not $scenarioAllowed)) -Message "Unexpected blocked decision for $workflowScenario."
        Assert-NuGetUpgradeTest -Condition ((Get-Content -LiteralPath $workflowProjectPath -Raw) -eq $scenarioProject) -Message "Analyze did not restore the original project for $workflowScenario."
        if ($workflowScenario -eq 'framework-split') {
            Assert-NuGetUpgradeTest -Condition (($workflowReport.successful[0].upgradeFrameworks -join ',') -eq 'netstandard2.0,net462,net10.0') -Message 'The framework split did not allow netstandard2.0, net462 and net10.0.'
            Assert-NuGetUpgradeTest -Condition (($workflowReport.successful[0].keepFrameworks -join ',') -eq 'net8.0,net9.0') -Message 'The framework split changed .NET 8 or 9 dependencies.'
        }
    }

    $commentTestRoot = Join-Path -Path $testRoot -ChildPath 'commented-item'
    [System.IO.Directory]::CreateDirectory($commentTestRoot) | Out-Null
    $commentTestPath = Join-Path -Path $commentTestRoot -ChildPath 'Directory.Packages.props'
    $commentTestContent = @'
<Project>
  <ItemGroup>
    <!-- <PackageVersion Include="Example.Package" Version="1.0.0" /> -->
    <PackageVersion Include="Example.Package" Version="1.0.0" />
  </ItemGroup>
</Project>
'@
    [System.IO.File]::WriteAllText($commentTestPath, $commentTestContent, [System.Text.UTF8Encoding]::new($false))

    $commentDefinition = Get-NuGetUpgradeVersionDefinitions -RepoRoot $commentTestRoot -ProjectReferences @() | Select-Object -First 1
    Set-NuGetUpgradeVersionInFile -FilePath $commentDefinition.FilePath -ItemName $commentDefinition.ItemName -PackageId $commentDefinition.PackageId -CurrentVersion $commentDefinition.CurrentVersion -NewVersion '2.0.0' -ItemIndex $commentDefinition.ItemIndex

    $commentTestResult = Get-Content -Path $commentTestPath -Raw
    Assert-NuGetUpgradeTest -Condition ($commentTestResult.Contains('<!-- <PackageVersion Include="Example.Package" Version="1.0.0" /> -->')) -Message 'The commented PackageVersion was modified.'
    Assert-NuGetUpgradeTest -Condition ($commentTestResult.Contains('<PackageVersion Include="Example.Package" Version="2.0.0" />')) -Message 'The live PackageVersion was not modified.'

    $precedenceTestRoot = Join-Path -Path $testRoot -ChildPath 'condition-precedence'
    [System.IO.Directory]::CreateDirectory($precedenceTestRoot) | Out-Null
    $precedenceTestPath = Join-Path -Path $precedenceTestRoot -ChildPath 'Directory.Packages.props'
    $precedenceTestContent = @'
<Project>
  <ItemGroup Condition="'$(TargetFramework)' == 'net8.0' Or '$(TargetFramework)' == 'net9.0'">
    <PackageVersion Include="Example.Package" Version="1.0.0" Condition="'$(MSBuildProjectName)' == 'Included.Project'" />
  </ItemGroup>
</Project>
'@
    [System.IO.File]::WriteAllText($precedenceTestPath, $precedenceTestContent, [System.Text.UTF8Encoding]::new($false))

    $projectReferences = @(
        [pscustomobject]@{
            ProjectPath = Join-Path -Path $precedenceTestRoot -ChildPath 'Included.Project.csproj'
            ProjectName = 'Included.Project'
            RelativeProjectPath = 'Included.Project.csproj'
            PackageId = 'Example.Package'
            HasVersion = $false
            ApplicableTargetFrameworks = @('net8.0', 'net9.0', 'net10.0')
        }
        [pscustomobject]@{
            ProjectPath = Join-Path -Path $precedenceTestRoot -ChildPath 'Excluded.Project.csproj'
            ProjectName = 'Excluded.Project'
            RelativeProjectPath = 'Excluded.Project.csproj'
            PackageId = 'Example.Package'
            HasVersion = $false
            ApplicableTargetFrameworks = @('net8.0', 'net9.0', 'net10.0')
        }
    )

    $precedenceDefinition = Get-NuGetUpgradeVersionDefinitions -RepoRoot $precedenceTestRoot -ProjectReferences $projectReferences | Select-Object -First 1
    $expectedCondition = "('`$(TargetFramework)' == 'net8.0' Or '`$(TargetFramework)' == 'net9.0') AND ('`$(MSBuildProjectName)' == 'Included.Project')"
    Assert-NuGetUpgradeTest -Condition ($precedenceDefinition.Condition -eq $expectedCondition) -Message "Combined condition did not preserve grouping: $($precedenceDefinition.Condition)"
    Assert-NuGetUpgradeTest -Condition ($precedenceDefinition.ValidationReferences.Count -eq 1) -Message 'The grouped condition included an excluded project.'
    Assert-NuGetUpgradeTest -Condition ($precedenceDefinition.ValidationReferences[0].ProjectName -eq 'Included.Project') -Message 'The grouped condition selected the wrong project.'
    Assert-NuGetUpgradeTest -Condition (($precedenceDefinition.ValidationReferences[0].TargetFrameworks -join ',') -eq 'net8.0,net9.0') -Message 'The grouped condition selected the wrong target frameworks.'

    $centralTestRoot = Join-Path -Path $testRoot -ChildPath 'central-references'
    [System.IO.Directory]::CreateDirectory($centralTestRoot) | Out-Null
    $centralTestContent = @'
<Project>
  <ItemGroup>
    <PackageVersion Include="Shared.Package" Version="1.0.0" />
    <PackageVersion Include="Coverage.Package" Version="8.0.0" Condition="'$(TargetFramework)' == 'net8.0' Or '$(TargetFramework)' == 'net9.0'" />
    <PackageVersion Include="Coverage.Package" Version="10.0.0" Condition="'$(TargetFramework)' == 'net10.0'" />
    <PackageReference Include="Shared.Package" />
  </ItemGroup>
  <ItemGroup Condition="'$(IsTestProject)' == 'true'">
    <PackageReference Include="Coverage.Package" Condition="'$(MSBuildProjectName)' == 'Included.Tests'" />
  </ItemGroup>
</Project>
'@
    [System.IO.File]::WriteAllText((Join-Path $centralTestRoot 'Directory.Packages.props'), $centralTestContent, [System.Text.UTF8Encoding]::new($false))
    foreach ($centralProjectName in @('Included.Tests', 'Other.Tests', 'Application')) {
        $centralTestFlag = if ($centralProjectName.EndsWith('.Tests')) { '<IsTestProject>true</IsTestProject>' } else { '<IsTestProject>false</IsTestProject>' }
        $centralProjectContent = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFrameworks>net8.0;net9.0;net10.0</TargetFrameworks>' + $centralTestFlag + '</PropertyGroup></Project>'
        [System.IO.File]::WriteAllText((Join-Path $centralTestRoot ($centralProjectName + '.csproj')), $centralProjectContent, [System.Text.UTF8Encoding]::new($false))
    }
    $centralInventory = Get-NuGetUpgradeInventory -RepoRoot $centralTestRoot
    $centralCoverageReferences = @($centralInventory.ProjectReferences | Where-Object PackageId -eq 'Coverage.Package')
    Assert-NuGetUpgradeTest -Condition ($centralCoverageReferences.Count -eq 1) -Message 'The centrally declared test reference included an excluded project or was not discovered.'
    Assert-NuGetUpgradeTest -Condition ($centralCoverageReferences[0].ProjectName -eq 'Included.Tests') -Message 'The central reference lost its test/project-name condition.'
    $centralCoverageDefinitions = @($centralInventory.VersionDefinitions | Where-Object PackageId -eq 'Coverage.Package')
    $centralOlderDefinition = $centralCoverageDefinitions | Where-Object CurrentVersion -eq '8.0.0' | Select-Object -First 1
    $centralNewerDefinition = $centralCoverageDefinitions | Where-Object CurrentVersion -eq '10.0.0' | Select-Object -First 1
    Assert-NuGetUpgradeTest -Condition ($centralOlderDefinition.ValidationReferences.Count -eq 1) -Message 'The older central version has no consumer validation.'
    Assert-NuGetUpgradeTest -Condition (($centralOlderDefinition.ValidationReferences[0].TargetFrameworks -join ',') -eq 'net8.0,net9.0') -Message 'The older central version selected the wrong frameworks.'
    Assert-NuGetUpgradeTest -Condition (($centralNewerDefinition.ValidationReferences[0].TargetFrameworks -join ',') -eq 'net10.0') -Message 'The newer central version selected the wrong frameworks.'
    $centralSharedDefinition = $centralInventory.VersionDefinitions | Where-Object PackageId -eq 'Shared.Package' | Select-Object -First 1
    Assert-NuGetUpgradeTest -Condition ($centralSharedDefinition.ValidationReferences.Count -eq 3) -Message 'The unconditional central reference did not include all projects.'

    # A closer central file replaces the parent import unless it explicitly imports it.
    $nestedTestRoot = Join-Path -Path $centralTestRoot -ChildPath 'nested'
    [System.IO.Directory]::CreateDirectory($nestedTestRoot) | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $nestedTestRoot 'Directory.Packages.props'), '<Project><ItemGroup><PackageVersion Include="Nested.Package" Version="1.0.0" /><PackageReference Include="Nested.Package" /></ItemGroup></Project>', [System.Text.UTF8Encoding]::new($false))
    [System.IO.File]::WriteAllText((Join-Path $nestedTestRoot 'Nested.csproj'), '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>', [System.Text.UTF8Encoding]::new($false))
    $nestedReferences = @(Get-NuGetUpgradeProjectReferences -RepoRoot $centralTestRoot | Where-Object ProjectName -eq 'Nested')
    Assert-NuGetUpgradeTest -Condition ($nestedReferences.Count -eq 1 -and $nestedReferences[0].PackageId -eq 'Nested.Package') -Message 'The nested central file incorrectly inherited parent references.'

    $inheritedTestRoot = Join-Path -Path $testRoot -ChildPath 'inherited-test-property'
    [System.IO.Directory]::CreateDirectory($inheritedTestRoot) | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $inheritedTestRoot 'Directory.Build.props'), '<Project><PropertyGroup><IsTestProject>true</IsTestProject><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>', [System.Text.UTF8Encoding]::new($false))
    [System.IO.File]::WriteAllText((Join-Path $inheritedTestRoot 'Directory.Packages.props'), '<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup><PackageVersion Include="Example.Package" Version="1.0.0" /></ItemGroup><ItemGroup Condition="''$(IsTestProject)'' == ''true''"><PackageReference Include="Example.Package" /></ItemGroup></Project>', [System.Text.UTF8Encoding]::new($false))
    $inheritedProjectPath = Join-Path $inheritedTestRoot 'Inherited.Tests.csproj'
    [System.IO.File]::WriteAllText($inheritedProjectPath, '<Project Sdk="Microsoft.NET.Sdk" />', [System.Text.UTF8Encoding]::new($false))
    $inheritedInventory = Get-NuGetUpgradeInventory -RepoRoot $inheritedTestRoot
    $inheritedReferences = @($inheritedInventory.ProjectReferences | Where-Object PackageId -eq 'Example.Package')
    Assert-NuGetUpgradeTest -Condition ($inheritedReferences.Count -eq 1) -Message 'An imported IsTestProject value caused the central reference to be omitted.'
    $inheritedDefinition = $inheritedInventory.VersionDefinitions | Where-Object PackageId -eq 'Example.Package' | Select-Object -First 1
    Assert-NuGetUpgradeTest -Condition ($inheritedDefinition.ValidationReferences.Count -eq 1) -Message 'The inherited test consumer was not scheduled for graph validation.'
    Assert-NuGetUpgradeTest -Condition (($inheritedDefinition.ValidationReferences[0].TargetFrameworks -join ',') -eq 'net8.0') -Message 'The inherited test consumer selected the wrong framework.'

    # The project inherits its target framework and test property from Directory.Build.props.
    $inheritedMsBuildOutput = & dotnet msbuild $inheritedProjectPath -getProperty:IsTestProject -getItem:PackageReference -nologo 2>&1
    Assert-NuGetUpgradeTest -Condition ($LASTEXITCODE -eq 0) -Message ('Inherited-property MSBuild evaluation failed: ' + ($inheritedMsBuildOutput -join [Environment]::NewLine))
    $inheritedEvaluation = ($inheritedMsBuildOutput -join [Environment]::NewLine) | ConvertFrom-Json
    Assert-NuGetUpgradeTest -Condition ($inheritedEvaluation.Properties.IsTestProject -eq 'true') -Message 'MSBuild did not import IsTestProject=true.'
    Assert-NuGetUpgradeTest -Condition (@($inheritedEvaluation.Items.PackageReference | Where-Object Identity -eq 'Example.Package').Count -eq 1) -Message 'MSBuild did not include the central package reference.'

    $nonTestRoot = Join-Path -Path $testRoot -ChildPath 'explicit-non-test-property'
    [System.IO.Directory]::CreateDirectory($nonTestRoot) | Out-Null
    Copy-Item -LiteralPath (Join-Path $inheritedTestRoot 'Directory.Build.props') -Destination $nonTestRoot
    Copy-Item -LiteralPath (Join-Path $inheritedTestRoot 'Directory.Packages.props') -Destination $nonTestRoot
    [System.IO.File]::WriteAllText((Join-Path $nonTestRoot 'Application.csproj'), '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework><IsTestProject>false</IsTestProject></PropertyGroup></Project>', [System.Text.UTF8Encoding]::new($false))
    $nonTestInventory = Get-NuGetUpgradeInventory -RepoRoot $nonTestRoot
    Assert-NuGetUpgradeTest -Condition ($nonTestInventory.ProjectReferences.Count -eq 0) -Message 'An explicit IsTestProject=false did not exclude the conditional reference.'
    Assert-NuGetUpgradeTest -Condition ($nonTestInventory.VersionDefinitions[0].ValidationReferences.Count -eq 0) -Message 'An unused central definition retained a null or excluded validation consumer.'

    # Nested worktrees, nested repositories and tool folders must never be scanned or
    # rewritten; folders whose names merely contain an excluded name still are.
    $scanTestRoot = Join-Path -Path $testRoot -ChildPath 'scan-exclusions'
    $scanProject = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include="Example.Package" /></ItemGroup></Project>'
    $scanProps = '<Project><ItemGroup><PackageVersion Include="Example.Package" Version="1.0.0" /></ItemGroup></Project>'
    $scanFixtures = [ordered]@{
        'src\App' = $true
        'src\objects\Lookalike.Tools' = $true
        'src\App\bin\Debug' = $false
        'src\App\obj' = $false
        'session-worktree' = $false
        'vendor\nested-repo' = $false
        '.claude\worktrees\x' = $false
        '.agents\tools' = $false
        'node_modules\some-package' = $false
    }
    foreach ($fixtureDirectory in $scanFixtures.Keys) {
        $fixturePath = Join-Path $scanTestRoot ($fixtureDirectory -replace '\\', [System.IO.Path]::DirectorySeparatorChar)
        [System.IO.Directory]::CreateDirectory($fixturePath) | Out-Null
        $fixtureProjectName = (Split-Path -Path $fixturePath -Leaf) + '.csproj'
        [System.IO.File]::WriteAllText((Join-Path $fixturePath $fixtureProjectName), $scanProject, [System.Text.UTF8Encoding]::new($false))
        if (-not $scanFixtures[$fixtureDirectory]) {
            [System.IO.File]::WriteAllText((Join-Path $fixturePath 'Directory.Packages.props'), $scanProps, [System.Text.UTF8Encoding]::new($false))
        }
    }
    # The root is itself a worktree checkout; a '.git' file only excludes directories below it.
    [System.IO.File]::WriteAllText((Join-Path $scanTestRoot '.git'), 'gitdir: ../main/.git/worktrees/scan', [System.Text.UTF8Encoding]::new($false))
    [System.IO.File]::WriteAllText((Join-Path $scanTestRoot 'Directory.Packages.props'), $scanProps, [System.Text.UTF8Encoding]::new($false))
    $scanSeparator = [System.IO.Path]::DirectorySeparatorChar
    # A linked worktree has a '.git' file; a nested repository has a '.git' folder. The
    # '.claude', '.agents' and 'node_modules' fixtures have neither, so their names alone exclude them.
    [System.IO.File]::WriteAllText((Join-Path $scanTestRoot ('session-worktree' + $scanSeparator + '.git')), 'gitdir: ../.git/worktrees/session-worktree', [System.Text.UTF8Encoding]::new($false))
    [System.IO.Directory]::CreateDirectory((Join-Path $scanTestRoot ('vendor' + $scanSeparator + 'nested-repo' + $scanSeparator + '.git'))) | Out-Null
    $expectedScanProjects = @(
        (Join-Path $scanTestRoot ('src' + $scanSeparator + 'App' + $scanSeparator + 'App.csproj'))
        (Join-Path $scanTestRoot ('src' + $scanSeparator + 'objects' + $scanSeparator + 'Lookalike.Tools' + $scanSeparator + 'Lookalike.Tools.csproj'))
    ) | Sort-Object
    $scannedProjects = @(Get-NuGetUpgradeRepositoryFiles -RepoRoot $scanTestRoot -Filter '*.csproj' | ForEach-Object FullName)
    Assert-NuGetUpgradeTest -Condition (($scannedProjects -join '|') -eq ($expectedScanProjects -join '|')) -Message ('The project scan entered an excluded folder or missed a normal project: ' + ($scannedProjects -join ', '))
    $scannedProps = @(Get-NuGetUpgradeRepositoryFiles -RepoRoot $scanTestRoot -Filter 'Directory.Packages.props' | ForEach-Object FullName)
    Assert-NuGetUpgradeTest -Condition ($scannedProps.Count -eq 1 -and $scannedProps[0] -eq (Join-Path $scanTestRoot 'Directory.Packages.props')) -Message ('The props scan entered an excluded folder: ' + ($scannedProps -join ', '))

    $scanInventory = Get-NuGetUpgradeInventory -RepoRoot $scanTestRoot
    $scanInventoryProjects = @($scanInventory.ProjectReferences | ForEach-Object ProjectPath | Sort-Object -Unique)
    Assert-NuGetUpgradeTest -Condition (($scanInventoryProjects -join '|') -eq ($expectedScanProjects -join '|')) -Message ('The inventory included a project from an excluded folder: ' + ($scanInventoryProjects -join ', '))
    $scanInventoryFiles = @($scanInventory.VersionDefinitions | ForEach-Object FilePath | Sort-Object -Unique)
    Assert-NuGetUpgradeTest -Condition ($scanInventoryFiles.Count -eq 1 -and $scanInventoryFiles[0] -eq (Join-Path $scanTestRoot 'Directory.Packages.props')) -Message ('The inventory would rewrite a file in an excluded folder: ' + ($scanInventoryFiles -join ', '))

    # Versions the script cannot parse (MSBuild properties, ranges, floating versions) are
    # skipped with a reason before parsing, so the rest of the run still goes ahead.
    foreach ($plainVersion in @('1', '1.0', '1.0.0', '10.0.5.1', '3.0.0-preview.1')) {
        Assert-NuGetUpgradeTest -Condition ($null -eq (Get-NuGetUpgradeUnsupportedVersionReason -Version $plainVersion)) -Message "The plain version $plainVersion was treated as unsupported."
    }
    $propertyTestRoot = Join-Path -Path $testRoot -ChildPath 'property-versions'
    $propertySeparator = [System.IO.Path]::DirectorySeparatorChar
    foreach ($propertyDirectory in @('build', ('src' + $propertySeparator + 'Property'), ('src' + $propertySeparator + 'Literal'))) {
        [System.IO.Directory]::CreateDirectory((Join-Path $propertyTestRoot $propertyDirectory)) | Out-Null
    }
    Copy-Item -LiteralPath (Join-Path $workflowTestRoot 'Invoke-NuGetSafeUpgrade.ps1') -Destination $propertyTestRoot
    Copy-Item -LiteralPath (Join-Path $workflowTestRoot 'NuGetSafeUpgrade.Common.ps1') -Destination $propertyTestRoot
    [System.IO.File]::WriteAllText((Join-Path $propertyTestRoot 'Property.sln'), '', [System.Text.UTF8Encoding]::new($false))
    [System.IO.File]::WriteAllText((Join-Path $propertyTestRoot 'nuget-upgrade-exclusions.json'), '{"packages":[{"id":"IndyRecords.Cms.Excluded","reason":"Pinned with the CMS."}],"patterns":[],"frameworkCoupledFamilies":["Unrelated."],"options":{"allowPrerelease":false}}', [System.Text.UTF8Encoding]::new($false))
    [System.IO.File]::WriteAllText((Join-Path $propertyTestRoot ('build' + $propertySeparator + 'DependencyVersions.props')), '<Project><PropertyGroup><CmsCoreVersionCommon>12.0.0</CmsCoreVersionCommon><CmsUiVersionCommon>12.0.0</CmsUiVersionCommon><CmsMajor>12</CmsMajor></PropertyGroup></Project>', [System.Text.UTF8Encoding]::new($false))
    [System.IO.File]::WriteAllText((Join-Path $propertyTestRoot 'Directory.Build.props'), '<Project><Import Project="$(MSBuildThisFileDirectory)build/DependencyVersions.props" /></Project>', [System.Text.UTF8Encoding]::new($false))
    [System.IO.File]::WriteAllText((Join-Path $propertyTestRoot 'Directory.Packages.props'), '<Project><ItemGroup><PackageVersion Include="IndyRecords.Cms.Ui" Version="$(CmsUiVersionCommon)" /></ItemGroup></Project>', [System.Text.UTF8Encoding]::new($false))
    $propertyProjectPath = Join-Path $propertyTestRoot ('src' + $propertySeparator + 'Property' + $propertySeparator + 'Property.csproj')
    $propertyProjectContent = @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
  <ItemGroup>
    <PackageReference Include="IndyRecords.Cms.Core" Version="$(CmsCoreVersionCommon)" />
    <PackageReference Include="IndyRecords.Cms.Composite" Version="$(CmsMajor).$(CmsMinor).0" />
    <PackageReference Include="IndyRecords.Cms.Excluded" Version="$(CmsUiVersionCommon)" />
    <PackageReference Include="IndyRecords.Ranged" Version="[1.0,2.0)" />
    <PackageReference Include="IndyRecords.Floating" Version="1.*" />
  </ItemGroup>
</Project>
'@
    [System.IO.File]::WriteAllText($propertyProjectPath, $propertyProjectContent, [System.Text.UTF8Encoding]::new($false))
    $literalProjectDirectory = Join-Path $propertyTestRoot ('src' + $propertySeparator + 'Literal')
    $literalProjectPath = Join-Path $literalProjectDirectory 'Literal.csproj'
    $literalProjectContent = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include="Example.Literal" Version="1.0.0" /></ItemGroup></Project>'
    [System.IO.File]::WriteAllText($literalProjectPath, $literalProjectContent, [System.Text.UTF8Encoding]::new($false))
    [System.IO.File]::WriteAllText((Join-Path $literalProjectDirectory 'resolved-version.txt'), '10.0.5', [System.Text.UTF8Encoding]::new($false))

    $propertyInventory = Get-NuGetUpgradeInventory -RepoRoot $propertyTestRoot
    $literalDefinition = @($propertyInventory.VersionDefinitions | Where-Object PackageId -eq 'Example.Literal')
    Assert-NuGetUpgradeTest -Condition ($literalDefinition.Count -eq 1 -and $literalDefinition[0].CurrentVersion -eq '1.0.0' -and $literalDefinition[0].ValidationReferences[0].ProjectName -eq 'Literal') -Message 'The literal version next to property versions was not inventoried.'

    $propertyReportPath = Join-Path $propertyTestRoot 'report.json'
    $propertyOutput = & $testPowerShellPath -NoProfile -ExecutionPolicy Bypass -File (Join-Path $propertyTestRoot 'Invoke-NuGetSafeUpgrade.ps1') -Mode Analyze -RepoRoot $propertyTestRoot -ReportPath $propertyReportPath 2>&1
    Assert-NuGetUpgradeTest -Condition ($LASTEXITCODE -eq 0) -Message ('A property version aborted the run: ' + ($propertyOutput -join [Environment]::NewLine))
    $propertyReport = Read-NuGetUpgradeJsonFile -Path $propertyReportPath
    $expectedSkips = [ordered]@{
        'IndyRecords.Cms.Core' = 'Version is set by the MSBuild property $(CmsCoreVersionCommon); update that property by hand.'
        'IndyRecords.Cms.Ui' = 'Version is set by the MSBuild property $(CmsUiVersionCommon); update that property by hand.'
        'IndyRecords.Cms.Composite' = "Version '`$(CmsMajor).`$(CmsMinor).0' is set by the MSBuild properties `$(CmsMajor), `$(CmsMinor); update those properties by hand."
        'IndyRecords.Cms.Excluded' = "Excluded by 'IndyRecords.Cms.Excluded': Pinned with the CMS."
        'IndyRecords.Ranged' = "Version '[1.0,2.0)' is a version range; update it by hand."
        'IndyRecords.Floating' = "Version '1.*' is a floating version that restore resolves; update it by hand."
    }
    Assert-NuGetUpgradeTest -Condition (@($propertyReport.skipped).Count -eq $expectedSkips.Count) -Message ('Unexpected skipped packages: ' + (@($propertyReport.skipped | ForEach-Object packageId) -join ', '))
    foreach ($skippedPackageId in $expectedSkips.Keys) {
        $skippedItem = @($propertyReport.skipped | Where-Object packageId -eq $skippedPackageId)
        Assert-NuGetUpgradeTest -Condition ($skippedItem.Count -eq 1 -and $skippedItem[0].reason -eq $expectedSkips[$skippedPackageId]) -Message "Unexpected skip reason for ${skippedPackageId}: $(@($skippedItem | ForEach-Object reason) -join ' | ')"
    }
    $propertyCoreSkip = $propertyReport.skipped | Where-Object packageId -eq 'IndyRecords.Cms.Core'
    Assert-NuGetUpgradeTest -Condition ($propertyCoreSkip.currentVersion -eq '$(CmsCoreVersionCommon)' -and $propertyCoreSkip.file -eq ('src' + $propertySeparator + 'Property' + $propertySeparator + 'Property.csproj')) -Message 'The property skip lost its version or file.'
    Assert-NuGetUpgradeTest -Condition (@($propertyReport.blocked).Count -eq 0) -Message 'A package was blocked in the property-version run.'
    Assert-NuGetUpgradeTest -Condition (@($propertyReport.successful).Count -eq 1 -and $propertyReport.successful[0].packageId -eq 'Example.Literal' -and $propertyReport.successful[0].newVersion -eq '2.0.0') -Message 'The literal version was not analyzed alongside the skipped property versions.'
    Assert-NuGetUpgradeTest -Condition ((Get-Content -LiteralPath $propertyProjectPath -Raw) -eq $propertyProjectContent -and (Get-Content -LiteralPath $literalProjectPath -Raw) -eq $literalProjectContent) -Message 'Analyze changed a project in the property-version run.'

    # With central transitive pinning, a PackageVersion that nothing references directly still
    # sets the version wherever the package is a transitive dependency. Those projects and
    # frameworks are validated, taken from each project's project.assets.json; a project that
    # has not been restored is validated on all its frameworks; a nested central file and
    # repositories without pinning keep their own scope.
    $pinningTestRoot = Join-Path -Path $testRoot -ChildPath 'transitive-pinning'
    $pinningSeparator = [System.IO.Path]::DirectorySeparatorChar
    $pinningProps = @'
<Project>
  <PropertyGroup>
    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
    <CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>
  </PropertyGroup>
  <ItemGroup>
    <PackageVersion Include="Example.Transitive" Version="1.0.0" />
    <PackageVersion Include="Example.Direct" Version="1.0.0" />
    <PackageVersion Include="Example.TestOnly" Version="1.0.0" Condition="'$(IsTestProject)' == 'true'" />
  </ItemGroup>
</Project>
'@
    $pinningProjects = [ordered]@{
        'Multi' = @{ Frameworks = 'net8.0;net10.0'; Assets = @{ 'net8.0' = @('Example.Direct'); 'net10.0' = @('Example.Transitive', 'Example.Direct', 'Example.TestOnly') }; Body = '' }
        'Direct' = @{ Frameworks = 'net10.0'; Assets = @{ 'net10.0' = @('Example.Direct') }; Body = '<ItemGroup><PackageReference Include="Example.Direct" /></ItemGroup>' }
        'Unrelated' = @{ Frameworks = 'net10.0'; Assets = @{ 'net10.0' = @('Other.Package', 'Example.TestOnly') }; Body = '<PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup>' }
        'Unrestored' = @{ Frameworks = 'net8.0;net10.0'; Assets = $null; Body = '' }
        'Legacy.Tests' = @{ Frameworks = 'netstandard2.0;net462'; Assets = @{ '.NETStandard,Version=v2.0' = @('Example.Transitive', 'Example.TestOnly'); '.NETFramework,Version=v4.6.2' = @() }; Body = '<PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup>' }
        ('nested' + $pinningSeparator + 'Nested') = @{ Frameworks = 'net10.0'; Assets = @{ 'net10.0' = @('Example.Transitive') }; Body = '' }
    }
    foreach ($pinningProjectKey in $pinningProjects.Keys) {
        $pinningProject = $pinningProjects[$pinningProjectKey]
        $pinningProjectDirectory = Join-Path $pinningTestRoot $pinningProjectKey
        [System.IO.Directory]::CreateDirectory($pinningProjectDirectory) | Out-Null
        $pinningProjectName = Split-Path -Path $pinningProjectKey -Leaf
        $pinningProjectContent = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFrameworks>' + $pinningProject.Frameworks + '</TargetFrameworks></PropertyGroup>' + $pinningProject.Body + '</Project>'
        [System.IO.File]::WriteAllText((Join-Path $pinningProjectDirectory ($pinningProjectName + '.csproj')), $pinningProjectContent, [System.Text.UTF8Encoding]::new($false))
        if ($null -ne $pinningProject.Assets) {
            $pinningTargets = [ordered]@{}
            $pinningLibraries = [ordered]@{}
            foreach ($pinningTargetName in $pinningProject.Assets.Keys) {
                $pinningTarget = [ordered]@{ 'Sibling.Project/1.0.0' = @{ type = 'project' } }
                foreach ($pinningPackageId in $pinningProject.Assets[$pinningTargetName]) {
                    $pinningTarget["$pinningPackageId/1.0.0"] = @{ type = 'package' }
                    $pinningLibraries["$pinningPackageId/1.0.0"] = @{ type = 'package' }
                }
                $pinningTargets[$pinningTargetName] = $pinningTarget
            }
            [System.IO.Directory]::CreateDirectory((Join-Path $pinningProjectDirectory 'obj')) | Out-Null
            $pinningAssets = [ordered]@{ version = 3; targets = $pinningTargets; libraries = $pinningLibraries } | ConvertTo-Json -Depth 10
            [System.IO.File]::WriteAllText((Join-Path $pinningProjectDirectory ('obj' + $pinningSeparator + 'project.assets.json')), $pinningAssets, [System.Text.UTF8Encoding]::new($false))
        }
    }
    [System.IO.File]::WriteAllText((Join-Path $pinningTestRoot 'Directory.Packages.props'), $pinningProps, [System.Text.UTF8Encoding]::new($false))
    [System.IO.File]::WriteAllText((Join-Path $pinningTestRoot ('nested' + $pinningSeparator + 'Directory.Packages.props')), '<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup></Project>', [System.Text.UTF8Encoding]::new($false))

    $pinningInventory = Get-NuGetUpgradeInventory -RepoRoot $pinningTestRoot
    function Get-PinningValidation {
        param([string]$PackageId)
        $definition = @($pinningInventory.VersionDefinitions | Where-Object PackageId -eq $PackageId)
        Assert-NuGetUpgradeTest -Condition ($definition.Count -eq 1) -Message "Expected one definition for $PackageId."
        return (@($definition[0].ValidationReferences | Sort-Object ProjectName | ForEach-Object { $_.ProjectName + '=' + ((@($_.TargetFrameworks) | Sort-Object) -join '+') }) -join ',')
    }
    $transitiveValidation = Get-PinningValidation -PackageId 'Example.Transitive'
    Assert-NuGetUpgradeTest -Condition ($transitiveValidation -eq 'Legacy.Tests=netstandard2.0,Multi=net10.0,Unrestored=net10.0+net8.0') -Message "The transitive-only pin was validated against the wrong projects: $transitiveValidation"
    $directValidation = Get-PinningValidation -PackageId 'Example.Direct'
    Assert-NuGetUpgradeTest -Condition ($directValidation -eq 'Direct=net10.0,Multi=net10.0+net8.0,Unrestored=net10.0+net8.0') -Message "The direct pin lost its transitive consumers: $directValidation"
    $testOnlyValidation = Get-PinningValidation -PackageId 'Example.TestOnly'
    Assert-NuGetUpgradeTest -Condition ($testOnlyValidation -eq 'Legacy.Tests=netstandard2.0,Multi=net10.0,Unrestored=net10.0+net8.0') -Message "The conditional pin ignored the evaluated IsTestProject value: $testOnlyValidation"

    # The cap now applies through the transitive consumer's framework.
    $transitiveDefinition = $pinningInventory.VersionDefinitions | Where-Object PackageId -eq 'Example.Transitive' | Select-Object -First 1
    $transitiveViolations = @(Test-NuGetUpgradeCandidateAgainstGuardrails -Definition $transitiveDefinition -CandidateVersion '9.0.0' -FrameworkCoupledFamilies @('Example.') -FrameworkMajorOverrides @{ 'netstandard2.0' = 10 })
    Assert-NuGetUpgradeTest -Condition ((@($transitiveViolations | ForEach-Object TargetFramework | Sort-Object) -join ',') -eq 'net8.0') -Message 'The framework cap was not applied to the transitive consumer frameworks.'

    $noPinningRoot = Join-Path -Path $testRoot -ChildPath 'transitive-pinning-disabled'
    [System.IO.Directory]::CreateDirectory((Join-Path $noPinningRoot 'Multi')) | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $noPinningRoot 'Directory.Packages.props'), ($pinningProps -replace '<CentralPackageTransitivePinningEnabled>true', '<CentralPackageTransitivePinningEnabled>false'), [System.Text.UTF8Encoding]::new($false))
    [System.IO.File]::WriteAllText((Join-Path $noPinningRoot ('Multi' + $pinningSeparator + 'Multi.csproj')), '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>', [System.Text.UTF8Encoding]::new($false))
    $noPinningInventory = Get-NuGetUpgradeInventory -RepoRoot $noPinningRoot
    Assert-NuGetUpgradeTest -Condition (@($noPinningInventory.VersionDefinitions | Where-Object { @($_.ValidationReferences).Count -gt 0 }).Count -eq 0) -Message 'A repository without transitive pinning validated an unreferenced PackageVersion.'

    Write-Host 'NuGet safe-upgrade regression tests passed.'
}
finally {
    if (Test-Path -LiteralPath $testRoot) {
        $resolvedTestRoot = [System.IO.Path]::GetFullPath($testRoot)
        $tempRootPrefix = [System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath()).TrimEnd([System.IO.Path]::DirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar
        if (-not $resolvedTestRoot.StartsWith($tempRootPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw 'Refusing to remove a regression-test directory outside the temporary directory.'
        }
        Remove-Item -LiteralPath $testRoot -Recurse -Force
    }
}
