Set-StrictMode -Version Latest
$script:NuGetUpgradeAvailableVersionsCache = @{}
$script:NuGetUpgradeSourceMappingCache = @{}

function Find-NuGetUpgradeSolution {
    param([string]$Directory)

    foreach ($extension in '.sln', '.slnx') {
        $solution = Get-ChildItem -LiteralPath $Directory -Filter "*$extension" -File -ErrorAction SilentlyContinue |
            Where-Object Extension -eq $extension |
            Select-Object -First 1
        if ($null -ne $solution) {
            return $solution
        }
    }
}

function Resolve-NuGetUpgradeRepoRoot {
    param(
        [string]$StartPath = (Get-Location).Path
    )

    $current = (Resolve-Path -LiteralPath $StartPath).Path

    while ($true) {
        if (Test-Path -Path (Join-Path -Path $current -ChildPath ".git")) {
            return $current
        }

        if ($null -ne (Find-NuGetUpgradeSolution -Directory $current)) {
            return $current
        }

        $parent = Split-Path -Path $current -Parent
        if ([string]::IsNullOrWhiteSpace($parent) -or $parent -eq $current) {
            break
        }

        $current = $parent
    }

    throw "Unable to determine the repository root from '$StartPath'."
}

function Resolve-NuGetUpgradeRelativePath {
    param(
        [string]$RepoRoot,
        [string]$Path
    )

    $rootUri = [System.Uri]((Resolve-Path -Path $RepoRoot).Path + [System.IO.Path]::DirectorySeparatorChar)
    $pathUri = [System.Uri]((Resolve-Path -Path $Path).Path)
    return [System.Uri]::UnescapeDataString($rootUri.MakeRelativeUri($pathUri).ToString()).Replace('/', '\')
}

# Directory names never scanned for package files. Matched against whole path
# segments, so a folder such as 'robin' or 'objects' is still scanned.
$script:NuGetUpgradeExcludedDirectoryNames = @('.git', '.claude', '.agents', 'node_modules', 'bin', 'obj')

function Test-NuGetUpgradeDirectoryExcluded {
    param(
        [System.IO.DirectoryInfo]$Directory
    )

    if ($script:NuGetUpgradeExcludedDirectoryNames -contains $Directory.Name) {
        return $true
    }

    # Symbolic links and junctions can point outside the repository or loop back into it.
    if (($Directory.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
        return $true
    }

    # A '.git' file (worktree or submodule) or folder (nested repository) marks a separate
    # checkout, such as another session's worktree, which this run must never touch.
    return (Test-Path -LiteralPath (Join-Path -Path $Directory.FullName -ChildPath '.git'))
}

function Get-NuGetUpgradeRepositoryFiles {
    param(
        [string]$RepoRoot,
        [string]$Filter
    )

    # Walk the tree directory by directory so excluded folders are pruned, not
    # enumerated and filtered afterwards. Names are compared per segment, so the
    # walk behaves the same with Windows and Unix path separators.
    $files = New-Object System.Collections.Generic.List[System.IO.FileInfo]
    $pending = New-Object System.Collections.Generic.Stack[System.IO.DirectoryInfo]
    $pending.Push((Get-Item -LiteralPath $RepoRoot))

    while ($pending.Count -gt 0) {
        $directory = $pending.Pop()
        foreach ($file in @(Get-ChildItem -LiteralPath $directory.FullName -Filter $Filter -File -ErrorAction SilentlyContinue)) {
            $files.Add($file)
        }
        foreach ($child in @(Get-ChildItem -LiteralPath $directory.FullName -Directory -ErrorAction SilentlyContinue)) {
            if (-not (Test-NuGetUpgradeDirectoryExcluded -Directory $child)) {
                $pending.Push($child)
            }
        }
    }

    return @($files | Sort-Object -Property FullName)
}

function Get-NuGetUpgradeSolutionPath {
    param(
        [string]$RepoRoot,
        [string]$SolutionPath
    )

    if (-not [string]::IsNullOrWhiteSpace($SolutionPath)) {
        $candidate = if ([System.IO.Path]::IsPathRooted($SolutionPath)) {
            $SolutionPath
        }
        else {
            Join-Path -Path $RepoRoot -ChildPath $SolutionPath
        }

        if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) {
            throw "Solution '$candidate' does not exist."
        }

        return (Resolve-Path -LiteralPath $candidate).Path
    }

    $solution = Find-NuGetUpgradeSolution -Directory $RepoRoot
    if ($null -eq $solution) {
        throw "No solution file was found under '$RepoRoot'."
    }

    return $solution.FullName
}

function Read-NuGetUpgradeJsonFile {
    param(
        [string]$Path
    )

    $raw = Get-Content -Path $Path -Raw -ErrorAction Stop
    if ([string]::IsNullOrWhiteSpace($raw)) {
        throw "JSON file '$Path' is empty."
    }

    return $raw | ConvertFrom-Json
}

function Get-NuGetUpgradeXmlAttributeValue {
    param(
        [System.Xml.XmlNode]$Node,
        [string]$Name
    )

    if ($null -eq $Node -or $null -eq $Node.Attributes) {
        return ''
    }

    $attribute = $Node.Attributes[$Name]
    if ($null -eq $attribute) {
        return ''
    }

    return [string]$attribute.Value
}

function Join-NuGetUpgradeConditions {
    param(
        [string[]]$Conditions
    )

    $conditionParts = @(
        $Conditions |
            Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
            ForEach-Object { '({0})' -f $_.Trim() }
    )

    return [string]::Join(' AND ', $conditionParts)
}

function Get-NuGetUpgradeConfig {
    param(
        [string]$RepoRoot,
        [string]$ConfigPath = 'nuget-upgrade-exclusions.json'
    )

    $path = if ([System.IO.Path]::IsPathRooted($ConfigPath)) {
        $ConfigPath
    }
    else {
        Join-Path -Path $RepoRoot -ChildPath $ConfigPath
    }

    if (-not (Test-Path -Path $path -PathType Leaf)) {
        return [pscustomobject]@{
            Path = $path
            Packages = @()
            Patterns = @()
            FrameworkCoupledFamilies = @(
                'Microsoft.Extensions.'
                'Microsoft.AspNetCore.'
                'Microsoft.EntityFrameworkCore'
            )
            FrameworkMajorOverrides = @{}
            Options = [pscustomobject]@{
                AllowPrerelease = $false
            }
        }
    }

    $data = Read-NuGetUpgradeJsonFile -Path $path

    $frameworkMajorOverrides = @{}
    $overridesProperty = $data.PSObject.Properties['frameworkMajorOverrides']
    if ($null -ne $overridesProperty) {
        if ($overridesProperty.Value -isnot [pscustomobject]) {
            throw 'frameworkMajorOverrides must be an object of legacy target frameworks and integer major versions.'
        }
        foreach ($property in $overridesProperty.Value.PSObject.Properties) {
            if ($property.Name -notmatch '^net(?:standard\d+\.\d+|4\d+(?:\.\d+)?)$' -or
                ($property.Value -isnot [int] -and $property.Value -isnot [long]) -or
                $property.Value -lt 5 -or $property.Value -gt [int]::MaxValue) {
                throw "Invalid frameworkMajorOverrides entry '$($property.Name)': use a legacy target framework and an integer major version of at least 5."
            }
            $frameworkMajorOverrides[$property.Name] = [int]$property.Value
        }
    }

    return [pscustomobject]@{
        Path = $path
        Packages = @($data.packages)
        Patterns = @($data.patterns)
        FrameworkMajorOverrides = $frameworkMajorOverrides
        FrameworkCoupledFamilies = @(
            if ($null -ne $data.frameworkCoupledFamilies -and $data.frameworkCoupledFamilies.Count -gt 0) {
                $data.frameworkCoupledFamilies
            }
            else {
                'Microsoft.Extensions.'
                'Microsoft.AspNetCore.'
                'Microsoft.EntityFrameworkCore'
            }
        )
        Options = [pscustomobject]@{
            AllowPrerelease = [bool]($data.options.allowPrerelease)
        }
    }
}

function Test-NuGetUpgradePackageExcluded {
    param(
        [string]$PackageId,
        [pscustomobject]$Config
    )

    foreach ($package in @($Config.Packages)) {
        if ($null -ne $package -and $PackageId.Equals([string]$package.id, [System.StringComparison]::OrdinalIgnoreCase)) {
            return [pscustomobject]@{
                IsExcluded = $true
                Reason = [string]$package.reason
                Rule = [string]$package.id
            }
        }
    }

    foreach ($pattern in @($Config.Patterns)) {
        if ($null -eq $pattern) {
            continue
        }

        $wildcard = New-Object System.Management.Automation.WildcardPattern([string]$pattern.pattern, [System.Management.Automation.WildcardOptions]::IgnoreCase)
        if ($wildcard.IsMatch($PackageId)) {
            return [pscustomobject]@{
                IsExcluded = $true
                Reason = [string]$pattern.reason
                Rule = [string]$pattern.pattern
            }
        }
    }

    return [pscustomobject]@{
        IsExcluded = $false
        Reason = $null
        Rule = $null
    }
}

$script:NuGetUpgradeProjectEvaluations = @{}

# Evaluates the project once and caches the properties the inventory needs: its target
# frameworks, whether central transitive pinning applies to it, its evaluated test flag and
# the assets file restore writes.
function Get-NuGetUpgradeProjectEvaluation {
    param(
        [string]$ProjectPath
    )

    $cacheKey = [System.IO.Path]::GetFullPath($ProjectPath)
    if ($script:NuGetUpgradeProjectEvaluations.ContainsKey($cacheKey)) {
        return $script:NuGetUpgradeProjectEvaluations[$cacheKey]
    }

    Push-Location -LiteralPath (Split-Path -Path $ProjectPath -Parent)
    try {
        $output = & dotnet msbuild $ProjectPath -nologo '-getProperty:TargetFramework,TargetFrameworks,ManagePackageVersionsCentrally,CentralPackageTransitivePinningEnabled,IsTestProject,ProjectAssetsFile,MSBuildProjectExtensionsPath' 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to evaluate target frameworks for '$ProjectPath': $($output -join [Environment]::NewLine)"
        }
    }
    finally {
        Pop-Location
    }

    try {
        $evaluation = (($output | Where-Object { $_ -is [string] }) -join [Environment]::NewLine) | ConvertFrom-Json -ErrorAction Stop
        $properties = $evaluation.Properties
        $frameworks = $properties.TargetFrameworks
        if ([string]::IsNullOrWhiteSpace($frameworks)) {
            $frameworks = $properties.TargetFramework
        }
    }
    catch {
        throw "MSBuild did not return target framework properties for '$ProjectPath': $($_.Exception.Message)"
    }

    # A multi-targeted project leaves ProjectAssetsFile unset in its outer evaluation; restore
    # still writes one assets file for all its frameworks to the project extensions path.
    $projectAssetsFile = [string]$properties.ProjectAssetsFile
    if ([string]::IsNullOrWhiteSpace($projectAssetsFile) -and -not [string]::IsNullOrWhiteSpace([string]$properties.MSBuildProjectExtensionsPath)) {
        $projectAssetsFile = Join-Path -Path ([string]$properties.MSBuildProjectExtensionsPath) -ChildPath 'project.assets.json'
    }

    $result = [pscustomobject]@{
        TargetFrameworks = @(($frameworks -split ';') | ForEach-Object { $_.Trim() } | Where-Object { $_ } | Select-Object -Unique)
        TransitivePinningEnabled = ([string]$properties.ManagePackageVersionsCentrally -eq 'true') -and ([string]$properties.CentralPackageTransitivePinningEnabled -eq 'true')
        IsTestProject = [string]$properties.IsTestProject
        ProjectAssetsFile = $projectAssetsFile
    }
    $script:NuGetUpgradeProjectEvaluations[$cacheKey] = $result
    return $result
}

function Get-NuGetUpgradeProjectTargetFrameworks {
    param(
        [string]$ProjectPath
    )

    return (Get-NuGetUpgradeProjectEvaluation -ProjectPath $ProjectPath).TargetFrameworks
}

# Returns the Directory.Packages.props that NuGet imports for a project: the nearest one at
# or above the project's folder, without going above the repository root.
function Get-NuGetUpgradeNearestCentralPropsPath {
    param(
        [string]$ProjectPath,
        [string]$RepoRoot
    )

    $resolvedRoot = (Resolve-Path -LiteralPath $RepoRoot).Path.TrimEnd([System.IO.Path]::DirectorySeparatorChar)
    $directory = [System.IO.DirectoryInfo]::new((Split-Path -Path ([System.IO.Path]::GetFullPath($ProjectPath)) -Parent))
    while ($null -ne $directory) {
        $candidate = Join-Path -Path $directory.FullName -ChildPath 'Directory.Packages.props'
        if (Test-Path -LiteralPath $candidate) {
            return $candidate
        }
        if ($directory.FullName.TrimEnd([System.IO.Path]::DirectorySeparatorChar).Equals($resolvedRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
            break
        }
        $directory = $directory.Parent
    }

    return $null
}

# Maps a target framework alias to the keys restore can use for it in project.assets.json:
# the alias itself for net5+ and the long framework name for older frameworks.
function Get-NuGetUpgradeAssetsTargetNames {
    param(
        [string]$TargetFramework
    )

    $names = New-Object System.Collections.Generic.List[string]
    $names.Add($TargetFramework)
    if ($TargetFramework -match '^netstandard(?<version>\d+\.\d+)$') {
        $names.Add(".NETStandard,Version=v$($Matches.version)")
    }
    elseif ($TargetFramework -match '^netcoreapp(?<version>\d+\.\d+)$') {
        $names.Add(".NETCoreApp,Version=v$($Matches.version)")
    }
    elseif ($TargetFramework -match '^net(?<digits>4\d+)$') {
        $names.Add(".NETFramework,Version=v$(($Matches.digits.ToCharArray()) -join '.')")
    }

    return $names.ToArray()
}

# Reads the packages each target framework of a project resolved at its last restore.
# Returns $null when the project has not been restored, so callers can stay conservative.
function Get-NuGetUpgradeAssetsResolvedPackageIds {
    param(
        [string]$ProjectAssetsFile,
        [string[]]$TargetFrameworks
    )

    if ([string]::IsNullOrWhiteSpace($ProjectAssetsFile) -or -not (Test-Path -LiteralPath $ProjectAssetsFile -PathType Leaf)) {
        return $null
    }

    try {
        $assets = Get-Content -LiteralPath $ProjectAssetsFile -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
    }
    catch {
        return $null
    }

    $allPackageIds = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    $librariesProperty = $assets.PSObject.Properties['libraries']
    if ($null -ne $librariesProperty -and $null -ne $librariesProperty.Value) {
        foreach ($library in $librariesProperty.Value.PSObject.Properties) {
            if ([string]$library.Value.type -eq 'package') {
                [void]$allPackageIds.Add(($library.Name -split '/')[0])
            }
        }
    }

    $targets = @()
    $targetsProperty = $assets.PSObject.Properties['targets']
    if ($null -ne $targetsProperty -and $null -ne $targetsProperty.Value) {
        $targets = @($targetsProperty.Value.PSObject.Properties)
    }

    $byFramework = @{}
    foreach ($framework in $TargetFrameworks) {
        $targetNames = @(Get-NuGetUpgradeAssetsTargetNames -TargetFramework $framework)
        $matchingTargets = @($targets | Where-Object {
            $targetName = ($_.Name -split '/')[0]
            $targetNames | Where-Object { $targetName.Equals($_, [System.StringComparison]::OrdinalIgnoreCase) }
        })

        # A framework whose key cannot be matched (a platform suffix, say) falls back to every
        # package the project resolved, so it is validated rather than missed.
        if ($matchingTargets.Count -eq 0) {
            $byFramework[$framework] = $allPackageIds
            continue
        }

        $frameworkPackageIds = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
        foreach ($target in $matchingTargets) {
            foreach ($library in $target.Value.PSObject.Properties) {
                if ([string]$library.Value.type -eq 'package') {
                    [void]$frameworkPackageIds.Add(($library.Name -split '/')[0])
                }
            }
        }
        $byFramework[$framework] = $frameworkPackageIds
    }

    return $byFramework
}

# Lists every project in the repository with what transitive-pin validation needs: the
# central props file it imports, whether transitive pinning applies to it, and the packages
# each of its target frameworks resolved at its last restore.
function Get-NuGetUpgradeProjectPinningScopes {
    param(
        [string]$RepoRoot
    )

    $scopes = New-Object System.Collections.Generic.List[object]
    foreach ($project in Get-NuGetUpgradeRepositoryFiles -RepoRoot $RepoRoot -Filter '*.csproj') {
        $evaluation = Get-NuGetUpgradeProjectEvaluation -ProjectPath $project.FullName
        if (-not $evaluation.TransitivePinningEnabled) {
            continue
        }

        $projectProperties = @{}
        if ($evaluation.IsTestProject -match '^(?i:true|false)$') {
            $projectProperties.IsTestProject = $evaluation.IsTestProject
        }

        $scopes.Add([pscustomobject]@{
            ProjectPath = $project.FullName
            ProjectName = [System.IO.Path]::GetFileNameWithoutExtension($project.Name)
            RelativeProjectPath = Resolve-NuGetUpgradeRelativePath -RepoRoot $RepoRoot -Path $project.FullName
            CentralPropsPath = Get-NuGetUpgradeNearestCentralPropsPath -ProjectPath $project.FullName -RepoRoot $RepoRoot
            TargetFrameworks = @($evaluation.TargetFrameworks)
            ProjectProperties = $projectProperties
            ResolvedPackageIds = Get-NuGetUpgradeAssetsResolvedPackageIds -ProjectAssetsFile $evaluation.ProjectAssetsFile -TargetFrameworks @($evaluation.TargetFrameworks)
        })
    }

    return $scopes.ToArray()
}

function Get-NuGetUpgradeApplicableFrameworks {
    param(
        [string]$Condition,
        [string[]]$ProjectTargetFrameworks,
        [string]$ProjectName = '',
        [hashtable]$ProjectProperties = @{}
    )

    if ($null -eq $ProjectTargetFrameworks -or $ProjectTargetFrameworks.Count -eq 0) {
        return @()
    }

    $applicable = New-Object System.Collections.Generic.List[string]

    foreach ($framework in $ProjectTargetFrameworks) {
        if (Test-NuGetUpgradeConditionApplies -Condition $Condition -TargetFramework $framework -ProjectName $ProjectName -ProjectProperties $ProjectProperties) {
            $applicable.Add($framework)
        }
    }

    return $applicable.ToArray()
}

function Test-NuGetUpgradeConditionApplies {
    param(
        [string]$Condition,
        [string]$TargetFramework,
        [string]$ProjectName,
        [hashtable]$ProjectProperties = @{}
    )

    if ([string]::IsNullOrWhiteSpace($Condition)) {
        return $true
    }

    $properties = @{
        TargetFramework = $TargetFramework
        MSBuildProjectName = $ProjectName
    }
    foreach ($propertyName in $ProjectProperties.Keys) {
        if (-not $properties.ContainsKey($propertyName)) {
            $properties[$propertyName] = $ProjectProperties[$propertyName]
        }
    }
    $propertyPattern = '\$\((?<name>[^)]+)\)'
    # Check before entering the regex delegate: assignments inside that script block
    # do not update a scalar in the caller's scope. Unknown properties may come from imports.
    foreach ($propertyMatch in [regex]::Matches($Condition, $propertyPattern)) {
        if (-not $properties.ContainsKey($propertyMatch.Groups['name'].Value)) {
            return $true
        }
    }
    $expanded = [regex]::Replace(
        $Condition,
        $propertyPattern,
        [System.Text.RegularExpressions.MatchEvaluator]{
            param($match)

            $name = $match.Groups['name'].Value
            return [string]$properties[$name]
        }
    )

    $evaluated = [regex]::Replace(
        $expanded,
        '(?<left>''[^'']*''|"[^"]*")\s*(?<operator>==|!=)\s*(?<right>''[^'']*''|"[^"]*")',
        [System.Text.RegularExpressions.MatchEvaluator]{
            param($match)

            $leftToken = $match.Groups['left'].Value
            $rightToken = $match.Groups['right'].Value
            $left = $leftToken.Substring(1, $leftToken.Length - 2)
            $right = $rightToken.Substring(1, $rightToken.Length - 2)
            $equal = $left.Equals($right, [System.StringComparison]::OrdinalIgnoreCase)
            $result = if ($match.Groups['operator'].Value -eq '==') { $equal } else { -not $equal }
            return $result.ToString()
        }
    )

    $unsupported = [regex]::Replace($evaluated, '(?i)\b(?:True|False|And|Or)\b|[\s()]', '')
    if (-not [string]::IsNullOrWhiteSpace($unsupported)) {
        return $true
    }

    try {
        $table = [System.Data.DataTable]::new()
        return [bool]$table.Compute($evaluated, '')
    }
    catch {
        return $true
    }
}

function Get-NuGetUpgradeProjectReferences {
    param(
        [string]$RepoRoot
    )

    $projects = Get-NuGetUpgradeRepositoryFiles -RepoRoot $RepoRoot -Filter '*.csproj'

    $results = New-Object System.Collections.Generic.List[object]
    $centralPropsCache = @{}
    $resolvedRoot = (Resolve-Path -LiteralPath $RepoRoot).Path.TrimEnd([System.IO.Path]::DirectorySeparatorChar)

    foreach ($project in $projects) {
        [xml]$xml = Get-Content -Path $project.FullName -Raw -ErrorAction Stop
        $projectTargetFrameworks = @(Get-NuGetUpgradeProjectTargetFrameworks -ProjectPath $project.FullName)
        $packageNodes = $xml.SelectNodes("//*[local-name()='PackageReference']")
        $projectProperties = @{}
        $testProjectNodes = @($xml.SelectNodes("//*[local-name()='IsTestProject']"))
        # An absent value may be established by Directory.Build.props or another
        # import. Keep it unknown so conditional references are validated conservatively.
        if ($testProjectNodes.Count -eq 1) {
            $testProjectNode = $testProjectNodes[0]
            $testProjectCondition = Join-NuGetUpgradeConditions -Conditions @(
                (Get-NuGetUpgradeXmlAttributeValue -Node $testProjectNode.ParentNode -Name 'Condition')
                (Get-NuGetUpgradeXmlAttributeValue -Node $testProjectNode -Name 'Condition')
            )
            if ([string]::IsNullOrWhiteSpace($testProjectCondition) -and $testProjectNode.InnerText -match '^(?i:true|false)$') {
                $projectProperties.IsTestProject = $testProjectNode.InnerText
            }
        }

        for ($itemIndex = 0; $itemIndex -lt $packageNodes.Count; $itemIndex++) {
            $node = $packageNodes[$itemIndex]
            $include = Get-NuGetUpgradeXmlAttributeValue -Node $node -Name 'Include'
            $update = Get-NuGetUpgradeXmlAttributeValue -Node $node -Name 'Update'
            $version = Get-NuGetUpgradeXmlAttributeValue -Node $node -Name 'Version'
            $packageId = if (-not [string]::IsNullOrWhiteSpace($include)) { $include } else { $update }
            if ([string]::IsNullOrWhiteSpace($packageId)) {
                continue
            }

            $combinedCondition = Join-NuGetUpgradeConditions -Conditions @(
                (Get-NuGetUpgradeXmlAttributeValue -Node $node.ParentNode -Name 'Condition')
                (Get-NuGetUpgradeXmlAttributeValue -Node $node -Name 'Condition')
            )

            $results.Add([pscustomobject]@{
                ProjectPath = $project.FullName
                ProjectName = [System.IO.Path]::GetFileNameWithoutExtension($project.Name)
                RelativeProjectPath = Resolve-NuGetUpgradeRelativePath -RepoRoot $RepoRoot -Path $project.FullName
                PackageId = $packageId
                HasVersion = -not [string]::IsNullOrWhiteSpace($version)
                CurrentVersion = $version
                Condition = $combinedCondition
                ItemIndex = $itemIndex
                ApplicableTargetFrameworks = @(Get-NuGetUpgradeApplicableFrameworks -Condition $combinedCondition -ProjectTargetFrameworks $projectTargetFrameworks -ProjectName ([System.IO.Path]::GetFileNameWithoutExtension($project.Name)) -ProjectProperties $projectProperties)
                ProjectTargetFrameworks = @($projectTargetFrameworks)
            })
        }

        # PackageReference items in the nearest Directory.Packages.props are imported
        # into every consuming project too (including shared test-tooling references).
        $centralDirectory = $project.Directory
        while ($null -ne $centralDirectory) {
            $centralPropsPath = Join-Path -Path $centralDirectory.FullName -ChildPath 'Directory.Packages.props'
            if (Test-Path -LiteralPath $centralPropsPath) {
                if (-not $centralPropsCache.ContainsKey($centralPropsPath)) {
                    $centralPropsCache[$centralPropsPath] = [xml](Get-Content -LiteralPath $centralPropsPath -Raw -ErrorAction Stop)
                }
                $centralPackageNodes = $centralPropsCache[$centralPropsPath].SelectNodes("//*[local-name()='PackageReference']")
                foreach ($centralNode in $centralPackageNodes) {
                    $packageId = Get-NuGetUpgradeXmlAttributeValue -Node $centralNode -Name 'Include'
                    $version = Get-NuGetUpgradeXmlAttributeValue -Node $centralNode -Name 'Version'
                    # Update items do not introduce a reference. Explicit versions are not
                    # centrally managed; this pass discovers consumers of PackageVersion.
                    if ([string]::IsNullOrWhiteSpace($packageId) -or -not [string]::IsNullOrWhiteSpace($version)) {
                        continue
                    }
                    $combinedCondition = Join-NuGetUpgradeConditions -Conditions @(
                        (Get-NuGetUpgradeXmlAttributeValue -Node $centralNode.ParentNode -Name 'Condition')
                        (Get-NuGetUpgradeXmlAttributeValue -Node $centralNode -Name 'Condition')
                    )
                    $applicableFrameworks = @(Get-NuGetUpgradeApplicableFrameworks -Condition $combinedCondition -ProjectTargetFrameworks $projectTargetFrameworks -ProjectName ([System.IO.Path]::GetFileNameWithoutExtension($project.Name)) -ProjectProperties $projectProperties)
                    if ($applicableFrameworks.Count -eq 0) {
                        continue
                    }
                    $results.Add([pscustomobject]@{
                        ProjectPath = $project.FullName
                        ProjectName = [System.IO.Path]::GetFileNameWithoutExtension($project.Name)
                        RelativeProjectPath = Resolve-NuGetUpgradeRelativePath -RepoRoot $RepoRoot -Path $project.FullName
                        PackageId = $packageId
                        HasVersion = $false
                        CurrentVersion = ''
                        Condition = $combinedCondition
                        ItemIndex = -1
                        ApplicableTargetFrameworks = $applicableFrameworks
                        ProjectTargetFrameworks = @($projectTargetFrameworks)
                    })
                }
                break
            }
            if ($centralDirectory.FullName.Equals($resolvedRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
                break
            }
            $centralDirectory = $centralDirectory.Parent
        }
    }

    return $results.ToArray()
}

function Get-NuGetUpgradeVersionDefinitions {
    param(
        [string]$RepoRoot,
        [object[]]$ProjectReferences,
        [object[]]$PinningScopes = @()
    )

    $definitions = New-Object System.Collections.Generic.List[object]

    foreach ($reference in $ProjectReferences | Where-Object { $_.HasVersion }) {
        $definitions.Add([pscustomobject]@{
            FilePath = $reference.ProjectPath
            PackageId = $reference.PackageId
            CurrentVersion = $reference.CurrentVersion
            ItemName = 'PackageReference'
            Condition = $reference.Condition
            ItemIndex = $reference.ItemIndex
            RelativePath = $reference.RelativeProjectPath
            ValidationReferences = @(
                [pscustomobject]@{
                    ProjectPath = $reference.ProjectPath
                    ProjectName = $reference.ProjectName
                    RelativeProjectPath = $reference.RelativeProjectPath
                    TargetFrameworks = @($reference.ApplicableTargetFrameworks)
                }
            )
        })
    }

    $propsFiles = Get-NuGetUpgradeRepositoryFiles -RepoRoot $RepoRoot -Filter 'Directory.Packages.props'

    foreach ($propsFile in $propsFiles) {
        [xml]$propsXml = Get-Content -Path $propsFile.FullName -Raw -ErrorAction Stop
        $packageNodes = $propsXml.SelectNodes("//*[local-name()='PackageVersion']")

        for ($itemIndex = 0; $itemIndex -lt $packageNodes.Count; $itemIndex++) {
            $node = $packageNodes[$itemIndex]
            $include = Get-NuGetUpgradeXmlAttributeValue -Node $node -Name 'Include'
            $update = Get-NuGetUpgradeXmlAttributeValue -Node $node -Name 'Update'
            $packageId = if (-not [string]::IsNullOrWhiteSpace($include)) { $include } else { $update }
            $currentVersion = Get-NuGetUpgradeXmlAttributeValue -Node $node -Name 'Version'

            if ([string]::IsNullOrWhiteSpace($packageId) -or [string]::IsNullOrWhiteSpace($currentVersion)) {
                continue
            }

            $combinedCondition = Join-NuGetUpgradeConditions -Conditions @(
                (Get-NuGetUpgradeXmlAttributeValue -Node $node.ParentNode -Name 'Condition')
                (Get-NuGetUpgradeXmlAttributeValue -Node $node -Name 'Condition')
            )

            $referencingProjects = $ProjectReferences | Where-Object {
                $_.PackageId.Equals($packageId, [System.StringComparison]::OrdinalIgnoreCase)
            }

            $validationReferences = @($referencingProjects |
                Group-Object -Property ProjectPath |
                ForEach-Object {
                    $firstReference = $_.Group | Select-Object -First 1
                    $targetFrameworks = @(
                        $_.Group |
                            ForEach-Object { $_.ApplicableTargetFrameworks } |
                            Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
                            Sort-Object -Unique |
                            Where-Object {
                                Test-NuGetUpgradeConditionApplies -Condition $combinedCondition -TargetFramework $_ -ProjectName $firstReference.ProjectName
                            }
                    )

                    if ($targetFrameworks.Count -gt 0) {
                        [pscustomobject]@{
                            ProjectPath = $_.Name
                            ProjectName = $firstReference.ProjectName
                            RelativeProjectPath = $firstReference.RelativeProjectPath
                            TargetFrameworks = $targetFrameworks
                        }
                    }
                })

            # With central transitive pinning, this PackageVersion also sets the version of the
            # package wherever it is only a transitive dependency, so those projects and
            # frameworks get the same cap, restore and resolved-graph checks. A project that has
            # not been restored yet is validated on every framework the condition allows.
            $propsFullPath = [System.IO.Path]::GetFullPath($propsFile.FullName)
            foreach ($scope in @($PinningScopes | Where-Object {
                $null -ne $_.CentralPropsPath -and [System.IO.Path]::GetFullPath($_.CentralPropsPath).Equals($propsFullPath, [System.StringComparison]::OrdinalIgnoreCase)
            })) {
                $transitiveFrameworks = @($scope.TargetFrameworks | Where-Object {
                    $framework = $_
                    (Test-NuGetUpgradeConditionApplies -Condition $combinedCondition -TargetFramework $framework -ProjectName $scope.ProjectName -ProjectProperties $scope.ProjectProperties) -and
                    ($null -eq $scope.ResolvedPackageIds -or
                        ($scope.ResolvedPackageIds.ContainsKey($framework) -and $scope.ResolvedPackageIds[$framework].Contains($packageId)))
                })
                if ($transitiveFrameworks.Count -eq 0) {
                    continue
                }

                $existing = $validationReferences | Where-Object {
                    $_.ProjectPath.Equals($scope.ProjectPath, [System.StringComparison]::OrdinalIgnoreCase)
                } | Select-Object -First 1
                if ($null -ne $existing) {
                    $existing.TargetFrameworks = @(@($existing.TargetFrameworks) + $transitiveFrameworks | Sort-Object -Unique)
                    continue
                }

                $validationReferences += [pscustomobject]@{
                    ProjectPath = $scope.ProjectPath
                    ProjectName = $scope.ProjectName
                    RelativeProjectPath = $scope.RelativeProjectPath
                    TargetFrameworks = @($transitiveFrameworks | Sort-Object -Unique)
                }
            }

            $definitions.Add([pscustomobject]@{
                FilePath = $propsFile.FullName
                PackageId = $packageId
                CurrentVersion = $currentVersion
                ItemName = 'PackageVersion'
                Condition = $combinedCondition
                ItemIndex = $itemIndex
                RelativePath = Resolve-NuGetUpgradeRelativePath -RepoRoot $RepoRoot -Path $propsFile.FullName
                ValidationReferences = @($validationReferences)
            })
        }
    }

    return @(
        $definitions |
            Group-Object -Property {
                '{0}|{1}|{2}|{3}|{4}' -f $_.FilePath, $_.PackageId.ToLowerInvariant(), $_.CurrentVersion, $_.ItemName, $_.Condition
            } |
            ForEach-Object { $_.Group | Select-Object -First 1 }
    )
}

function Get-NuGetUpgradeInventory {
    param(
        [string]$RepoRoot
    )

    $projectReferences = @(Get-NuGetUpgradeProjectReferences -RepoRoot $RepoRoot)
    $pinningScopes = @(Get-NuGetUpgradeProjectPinningScopes -RepoRoot $RepoRoot)
    $versionDefinitions = Get-NuGetUpgradeVersionDefinitions -RepoRoot $RepoRoot -ProjectReferences $projectReferences -PinningScopes $pinningScopes

    return [pscustomobject]@{
        ProjectReferences = @($projectReferences)
        VersionDefinitions = @($versionDefinitions)
    }
}

$script:NuGetUpgradeVersionPattern = '^(?<major>\d+)(?:\.(?<minor>\d+))?(?:\.(?<patch>\d+))?(?:\.(?<revision>\d+))?(?<suffix>-.+)?$'

# Returns why a declared version cannot be upgraded automatically, or $null when it is a
# plain version the script can parse, compare and rewrite. Checked before parsing, so one
# unsupported declaration is skipped instead of aborting the whole run.
function Get-NuGetUpgradeUnsupportedVersionReason {
    param(
        [string]$Version
    )

    if ([regex]::IsMatch($Version, $script:NuGetUpgradeVersionPattern)) {
        return $null
    }

    $properties = @([regex]::Matches($Version, '\$\([^)]*\)') | ForEach-Object { $_.Value } | Select-Object -Unique)
    if ($properties.Count -eq 1) {
        return "Version is set by the MSBuild property $($properties[0]); update that property by hand."
    }
    if ($properties.Count -gt 1) {
        return "Version '$Version' is set by the MSBuild properties $($properties -join ', '); update those properties by hand."
    }
    if ($Version -match '^\s*[\[\(]') {
        return "Version '$Version' is a version range; update it by hand."
    }
    if ($Version.Contains('*')) {
        return "Version '$Version' is a floating version that restore resolves; update it by hand."
    }

    return "Version '$Version' is not in a supported format; update it by hand."
}

function ConvertTo-NuGetUpgradeVersionInfo {
    param(
        [string]$Version
    )

    $match = [regex]::Match($Version, $script:NuGetUpgradeVersionPattern)
    if (-not $match.Success) {
        throw "Version '$Version' is not in a supported format."
    }

    return [pscustomobject]@{
        Original = $Version
        Major = [int]$match.Groups['major'].Value
        Minor = if ($match.Groups['minor'].Success) { [int]$match.Groups['minor'].Value } else { 0 }
        Patch = if ($match.Groups['patch'].Success) { [int]$match.Groups['patch'].Value } else { 0 }
        Revision = if ($match.Groups['revision'].Success) { [int]$match.Groups['revision'].Value } else { 0 }
        Suffix = if ($match.Groups['suffix'].Success) { $match.Groups['suffix'].Value } else { '' }
        IsPrerelease = $match.Groups['suffix'].Success
    }
}

function Compare-NuGetUpgradeVersionInfo {
    param(
        [pscustomobject]$Left,
        [pscustomobject]$Right
    )

    foreach ($property in 'Major', 'Minor', 'Patch', 'Revision') {
        if ($Left.$property -gt $Right.$property) {
            return 1
        }

        if ($Left.$property -lt $Right.$property) {
            return -1
        }
    }

    if ($Left.IsPrerelease -and -not $Right.IsPrerelease) {
        return -1
    }

    if (-not $Left.IsPrerelease -and $Right.IsPrerelease) {
        return 1
    }

    if ($Left.Suffix -gt $Right.Suffix) {
        return 1
    }

    if ($Left.Suffix -lt $Right.Suffix) {
        return -1
    }

    return 0
}

function Get-NuGetUpgradeSourceMapping {
    param([string]$RepoRoot)

    if ($script:NuGetUpgradeSourceMappingCache.ContainsKey($RepoRoot)) {
        return $script:NuGetUpgradeSourceMappingCache[$RepoRoot]
    }

    $configPaths = @(& dotnet nuget config paths --working-directory $RepoRoot --force-english-output 2>&1)
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to find NuGet configuration for '$RepoRoot' (exit code $LASTEXITCODE)."
    }

    # NuGet lists the closest configuration first. Apply the most specific settings last.
    [array]::Reverse($configPaths)
    $patterns = @{}
    $disabledSources = @{}
    foreach ($configPath in $configPaths) {
        $config = [System.Xml.XmlDocument]::new()
        $config.XmlResolver = $null
        $config.Load($configPath)
        foreach ($entry in $config.SelectNodes('/configuration/packageSourceMapping/*')) {
            switch ($entry.LocalName) {
                'clear' { $patterns.Clear() }
                'packageSource' {
                    $patterns[$entry.GetAttribute('key')] = @(
                        $entry.SelectNodes('package') | ForEach-Object { $_.GetAttribute('pattern') }
                    )
                }
            }
        }
        foreach ($entry in $config.SelectNodes('/configuration/disabledPackageSources/*')) {
            switch ($entry.LocalName) {
                'clear' { $disabledSources.Clear() }
                'add' { $disabledSources[$entry.GetAttribute('key')] = $entry.GetAttribute('value') -eq 'true' }
            }
        }
    }

    $mapping = [pscustomobject]@{ Patterns = $patterns; DisabledSources = $disabledSources }
    $script:NuGetUpgradeSourceMappingCache[$RepoRoot] = $mapping
    return $mapping
}

function Get-NuGetUpgradeMappedSources {
    param(
        [string]$PackageId,
        [pscustomobject]$Mapping
    )

    if ($Mapping.Patterns.Count -eq 0) {
        return
    }

    $bestMatch = -1
    $sources = @(
        foreach ($source in $Mapping.Patterns.GetEnumerator()) {
            foreach ($pattern in $source.Value) {
                $match = if ($pattern -eq $PackageId) {
                    [int]::MaxValue
                }
                elseif ($pattern.EndsWith('*') -and $PackageId.StartsWith($pattern.Substring(0, $pattern.Length - 1), [StringComparison]::OrdinalIgnoreCase)) {
                    $pattern.Length
                }
                else {
                    continue
                }

                $bestMatch = [Math]::Max($bestMatch, $match)
                [pscustomobject]@{ Name = $source.Key; Match = $match }
            }
        }
    )
    $enabledMatches = @(
        $sources | Where-Object { $_.Match -eq $bestMatch -and -not $Mapping.DisabledSources[$_.Name] } |
            Select-Object -ExpandProperty Name -Unique
    )
    if ($enabledMatches.Count -eq 0) {
        throw "No enabled NuGet source mapping matches '$PackageId'."
    }
    return $enabledMatches
}

function Get-NuGetUpgradeAvailableVersions {
    param(
        [string]$PackageId,
        [string]$RepoRoot
    )

    $cacheKey = "$RepoRoot|$PackageId"
    if ($script:NuGetUpgradeAvailableVersionsCache.ContainsKey($cacheKey)) {
        return $script:NuGetUpgradeAvailableVersionsCache[$cacheKey]
    }

    Push-Location -LiteralPath $RepoRoot
    try {
        $mapping = Get-NuGetUpgradeSourceMapping -RepoRoot $RepoRoot
        $sourceArguments = @(Get-NuGetUpgradeMappedSources -PackageId $PackageId -Mapping $mapping | ForEach-Object { '--source'; $_ })
        $output = & dotnet package search $PackageId --exact-match --prerelease --format json @sourceArguments 2>&1
        $exitCode = $LASTEXITCODE
    }
    finally {
        Pop-Location
    }

    try {
        $response = (($output | Where-Object { $_ -is [string] }) -join [Environment]::NewLine) | ConvertFrom-Json -ErrorAction Stop
        $results = @($response.searchResult)
    }
    catch {
        throw "NuGet package search failed for '$PackageId' (exit code $exitCode, no valid JSON response)."
    }

    # A source can fail independently while the search command returns a zero exit code.
    foreach ($result in @($response) + $results) {
        $problems = $result.PSObject.Properties['problems']
        if ($null -ne $problems -and $problems.Value.Count -gt 0) {
            $source = $result.PSObject.Properties['sourceName']
            $context = if ($null -ne $source) { " on NuGet source '$($source.Value)'" } else { '' }
            $detail = ($problems.Value | ForEach-Object { $_.text }) -join ' '
            $detail = $detail -replace '(?i)(https?://)[^\s/@]+@', '$1[redacted]@' -replace '(?i)(https?://[^\s?]+)\?[^\s]+', '$1?[redacted]'
            throw "NuGet package search failed for '$PackageId'$($context): $detail"
        }
    }
    if ($exitCode -ne 0 -or $results.Count -eq 0) {
        throw "NuGet package search failed for '$PackageId' (exit code $exitCode, no successful source results)."
    }

    $versions = @(
        foreach ($result in $results) {
            $packages = $result.PSObject.Properties['packages']
            if ($null -ne $packages) {
                $packages.Value | Where-Object id -eq $PackageId | Select-Object -ExpandProperty version
            }
        }
    )
    $versions = @($versions | Select-Object -Unique)
    $script:NuGetUpgradeAvailableVersionsCache[$cacheKey] = $versions
    return $versions
}

function Get-NuGetUpgradeFrameworkMajor {
    param(
        [string]$TargetFramework,
        [hashtable]$FrameworkMajorOverrides = @{}
    )

    if ($FrameworkMajorOverrides.ContainsKey($TargetFramework)) {
        return $FrameworkMajorOverrides[$TargetFramework]
    }

    if ($TargetFramework -match '^net4') {
        return $null
    }

    $match = [regex]::Match($TargetFramework, '^net(?<major>\d+)(?:\.\d+)?$')
    if (-not $match.Success) {
        return $null
    }

    $major = [int]$match.Groups['major'].Value
    if ($major -lt 5) {
        return $null
    }

    return $major
}

function Get-TfmSortKey {
    param([string]$Tfm)
    if ($Tfm -match '^netstandard(\d+)\.(\d+)') {
        return [pscustomobject]@{ Tier = 0; Major = [int]$Matches[1]; Minor = [int]$Matches[2] }
    }
    if ($Tfm -match '^net4') {
        $ver = $Tfm -replace '^net', ''
        if    ($ver -match '^(\d)\.(\d+)') { $maj = [int]$Matches[1]; $min = [int]$Matches[2] }
        elseif ($ver -match '^(\d)(\d+)')  { $maj = [int]$Matches[1]; $min = [int]$Matches[2] }
        elseif ($ver -match '^(\d+)')       { $maj = [int]$Matches[1]; $min = 0 }
        else                               { $maj = 4; $min = 0 }
        return [pscustomobject]@{ Tier = 1; Major = $maj; Minor = $min }
    }
    if ($Tfm -match '^net(\d+)\.(\d+)') {
        return [pscustomobject]@{ Tier = 2; Major = [int]$Matches[1]; Minor = [int]$Matches[2] }
    }
    return [pscustomobject]@{ Tier = 3; Major = 0; Minor = 0 }
}

function Sort-NuGetUpgradeTargetFrameworks {
    param([string[]]$Frameworks)
    $Frameworks | Sort-Object `
        @{ Expression = { (Get-TfmSortKey -Tfm $_).Tier  } }, `
        @{ Expression = { (Get-TfmSortKey -Tfm $_).Major } }, `
        @{ Expression = { (Get-TfmSortKey -Tfm $_).Minor } }
}

function Get-NuGetUpgradeGuardrail {
    param(
        [string]$PackageId,
        [string]$TargetFramework,
        [string]$CurrentVersion,
        [string[]]$FrameworkCoupledFamilies,
        [hashtable]$FrameworkMajorOverrides = @{}
    )

    $family = $FrameworkCoupledFamilies | Where-Object {
        $PackageId.StartsWith($_, [System.StringComparison]::OrdinalIgnoreCase)
    } | Select-Object -First 1

    if ($null -eq $family) {
        return $null
    }

    $tfmMajor = Get-NuGetUpgradeFrameworkMajor -TargetFramework $TargetFramework -FrameworkMajorOverrides $FrameworkMajorOverrides
    if ($null -ne $tfmMajor) {
        return $tfmMajor
    }

    return (ConvertTo-NuGetUpgradeVersionInfo -Version $CurrentVersion).Major
}

function Test-NuGetUpgradeCandidateAgainstGuardrails {
    param(
        [pscustomobject]$Definition,
        [string]$CandidateVersion,
        [string[]]$FrameworkCoupledFamilies,
        [hashtable]$FrameworkMajorOverrides = @{}
    )

    $candidateInfo = ConvertTo-NuGetUpgradeVersionInfo -Version $CandidateVersion
    $violations = New-Object System.Collections.Generic.List[object]

    foreach ($validation in @($Definition.ValidationReferences)) {
        foreach ($framework in @($validation.TargetFrameworks)) {
            $maxMajor = Get-NuGetUpgradeGuardrail -PackageId $Definition.PackageId -TargetFramework $framework -CurrentVersion $Definition.CurrentVersion -FrameworkCoupledFamilies $FrameworkCoupledFamilies -FrameworkMajorOverrides $FrameworkMajorOverrides
            if ($null -ne $maxMajor -and $candidateInfo.Major -gt $maxMajor) {
                $violations.Add([pscustomobject]@{
                    Project = $validation.RelativeProjectPath
                    TargetFramework = $framework
                    MaxAllowedMajor = $maxMajor
                    CandidateVersion = $CandidateVersion
                })
            }
        }
    }

    return $violations.ToArray()
}

function Get-NuGetUpgradeFileEncoding {
    param(
        [string]$Path
    )

    $bytes = [System.IO.File]::ReadAllBytes($Path)
    if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) {
        return [System.Text.UTF8Encoding]::new($true)
    }

    return [System.Text.UTF8Encoding]::new($false)
}

function Write-NuGetUpgradeFileContent {
    param(
        [string]$Path,
        [string]$Content,
        [System.Text.Encoding]$Encoding
    )

    for ($attempt = 0; ; $attempt++) {
        try {
            [System.IO.File]::WriteAllText($Path, $Content, $Encoding)
            return
        }
        catch {
            $exception = $_.Exception.GetBaseException()
            $errorCode = $exception.HResult -band 0xFFFF
            if ($exception -isnot [System.IO.IOException] -or $errorCode -notin @(32, 33) -or $attempt -ge 39) {
                throw
            }

            # MSBuild or a file watcher can briefly hold a Windows sharing lock.
            # Retry candidate writes and rollback alike, but bound the wait to ten seconds.
            Start-Sleep -Milliseconds 250
        }
    }
}

function Set-NuGetUpgradeVersionInFile {
    param(
        [string]$FilePath,
        [string]$ItemName,
        [string]$PackageId,
        [string]$CurrentVersion,
        [string]$NewVersion,
        [int]$ItemIndex = -1
    )

    $content = Get-Content -Path $FilePath -Raw -ErrorAction Stop
    $packagePattern = [regex]::Escape($PackageId)
    $versionAttribute = 'Version="' + [regex]::Escape($CurrentVersion) + '"'
    $pattern = "<$ItemName\b(?=[^>]*\b(?:Include|Update)\s*=\s*`"$packagePattern`")[^>]*\b$versionAttribute"
    $regex = [regex]::new($pattern, [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
    $itemRegex = [regex]::new("<$ItemName\b[^>]*", [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
    $commentRegex = [regex]::new('<!--[\s\S]*?-->', [System.Text.RegularExpressions.RegexOptions]::None)
    $commentMatches = $commentRegex.Matches($content)
    $itemMatches = @(
        $itemRegex.Matches($content) | Where-Object {
            $candidateIndex = $_.Index
            $containingComments = @(
                $commentMatches | Where-Object {
                    $candidateIndex -ge $_.Index -and $candidateIndex -lt ($_.Index + $_.Length)
                }
            )

            $containingComments.Count -eq 0
        }
    )

    $match = if ($ItemIndex -ge 0) {
        if ($ItemIndex -ge $itemMatches.Count) {
            throw "Unable to find $ItemName item index $ItemIndex in '$FilePath'."
        }

        $candidate = $itemMatches[$ItemIndex]
        if (-not $regex.IsMatch($candidate.Value)) {
            throw "The $ItemName at item index $ItemIndex is not '$PackageId' with version '$CurrentVersion' in '$FilePath'."
        }

        $candidate
    }
    else {
        $itemMatches | Where-Object { $regex.IsMatch($_.Value) } | Select-Object -First 1
    }

    if ($null -eq $match -or -not $match.Success) {
        throw "Unable to find $ItemName '$PackageId' with version '$CurrentVersion' in '$FilePath'."
    }

    $replacement = $match.Value -replace ([regex]::Escape('Version="' + $CurrentVersion + '"')), ('Version="' + $NewVersion + '"')
    $updatedContent = $content.Remove($match.Index, $match.Length).Insert($match.Index, $replacement)
    $encoding = Get-NuGetUpgradeFileEncoding -Path $FilePath
    Write-NuGetUpgradeFileContent -Path $FilePath -Content $updatedContent -Encoding $encoding
}

function Invoke-NuGetUpgradeRestore {
    param(
        [string]$Path
    )

    $output = & dotnet restore $Path --verbosity minimal 2>&1
    return [pscustomobject]@{
        ExitCode = $LASTEXITCODE
        Output = ($output -join [Environment]::NewLine)
    }
}

function Get-NuGetUpgradeResolvedPackages {
    param(
        [string]$ProjectPath,
        [string]$TargetFramework
    )

    $output = & dotnet list $ProjectPath package --include-transitive --framework $TargetFramework --format json --no-restore 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to inspect resolved packages for '$ProjectPath' ($TargetFramework): $($output -join [Environment]::NewLine)"
    }

    $json = ($output -join [Environment]::NewLine) | ConvertFrom-Json
    $packages = New-Object System.Collections.Generic.List[object]

    foreach ($project in @($json.projects)) {
        foreach ($framework in @($project.frameworks)) {
            if ($framework.framework -ne $TargetFramework) {
                continue
            }

            foreach ($package in @($framework.topLevelPackages)) {
                $packages.Add([pscustomobject]@{
                    PackageId = [string]$package.id
                    Version = [string]$(if ($package.resolvedVersion) { $package.resolvedVersion } else { $package.requestedVersion })
                    Kind = 'TopLevel'
                })
            }

            foreach ($package in @($framework.transitivePackages)) {
                $packages.Add([pscustomobject]@{
                    PackageId = [string]$package.id
                    Version = [string]$package.resolvedVersion
                    Kind = 'Transitive'
                })
            }
        }
    }

    return $packages.ToArray()
}

function Test-NuGetUpgradeResolvedPackages {
    param(
        [object[]]$ResolvedPackages,
        [string]$TargetFramework,
        [string[]]$FrameworkCoupledFamilies,
        [hashtable]$FrameworkMajorOverrides = @{}
    )

    $violations = New-Object System.Collections.Generic.List[object]

    foreach ($package in $ResolvedPackages) {
        $family = $FrameworkCoupledFamilies | Where-Object {
            $package.PackageId.StartsWith($_, [System.StringComparison]::OrdinalIgnoreCase)
        } | Select-Object -First 1

        if ($null -eq $family) {
            continue
        }

        $maxMajor = Get-NuGetUpgradeFrameworkMajor -TargetFramework $TargetFramework -FrameworkMajorOverrides $FrameworkMajorOverrides
        if ($null -eq $maxMajor) {
            continue
        }

        $resolvedVersion = ConvertTo-NuGetUpgradeVersionInfo -Version $package.Version
        if ($resolvedVersion.Major -gt $maxMajor) {
            $violations.Add([pscustomobject]@{
                PackageId = $package.PackageId
                Version = $package.Version
                Kind = $package.Kind
                TargetFramework = $TargetFramework
                MaxAllowedMajor = $maxMajor
            })
        }
    }

    return $violations.ToArray()
}

function Build-NuGetUpgradeFrameworkCondition {
    param([string[]]$Frameworks)
    $parts = $Frameworks | ForEach-Object { "'`$(TargetFramework)' == '$_'" }
    return $parts -join ' Or '
}

function Remove-NuGetUpgradePackageReferenceLine {
    param(
        [string]$FilePath,
        [string]$ItemName,
        [string]$PackageId,
        [string]$Version
    )

    $content = Get-Content -Path $FilePath -Raw -ErrorAction Stop
    $packageEscaped = [regex]::Escape($PackageId)
    $versionEscaped = [regex]::Escape($Version)
    $pattern = '[^\S\r\n]*<' + [regex]::Escape($ItemName) + '\b(?=[^>]*\b(?:Include|Update)\s*=\s*"' + $packageEscaped + '")[^>]*\bVersion="' + $versionEscaped + '"[^>]*/>\r?\n?'
    $regex = [regex]::new($pattern, [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)

    if (-not $regex.IsMatch($content)) {
        throw "Unable to find $ItemName '$PackageId' Version '$Version' in '$FilePath'."
    }

    $updatedContent = $regex.Replace($content, '', 1)
    $encoding = Get-NuGetUpgradeFileEncoding -Path $FilePath
    Write-NuGetUpgradeFileContent -Path $FilePath -Content $updatedContent -Encoding $encoding
}

function Add-NuGetUpgradePackageReferenceBlock {
    param(
        [string]$FilePath,
        [string]$ItemName,
        [string]$PackageId,
        [string]$Version,
        [string]$Condition
    )

    $content = Get-Content -Path $FilePath -Raw -ErrorAction Stop
    $newline = if ($content -match '\r\n') { "`r`n" } else { "`n" }
    $conditionAttr = if (-not [string]::IsNullOrWhiteSpace($Condition)) { " Condition=`"$Condition`"" } else { '' }
    $block = "`t<ItemGroup${conditionAttr}>${newline}`t`t<${ItemName} Include=`"${PackageId}`" Version=`"${Version}`" />${newline}`t</ItemGroup>${newline}${newline}"

    $closeTagPattern = [regex]::new('[^\S\r\n]*</Project>', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
    $match = $closeTagPattern.Match($content)
    if (-not $match.Success) {
        throw "Unable to find </Project> closing tag in '$FilePath'."
    }

    $updatedContent = $content.Insert($match.Index, $block)
    $encoding = Get-NuGetUpgradeFileEncoding -Path $FilePath
    Write-NuGetUpgradeFileContent -Path $FilePath -Content $updatedContent -Encoding $encoding
}

function Split-NuGetUpgradePackageReference {
    param(
        [string]$FilePath,
        [string]$ItemName,
        [string]$PackageId,
        [string]$CurrentVersion,
        [string]$NewVersion,
        [string[]]$UpgradeFrameworks,
        [string[]]$KeepFrameworks
    )

    Remove-NuGetUpgradePackageReferenceLine -FilePath $FilePath -ItemName $ItemName -PackageId $PackageId -Version $CurrentVersion

    $sortedKeep    = @(Sort-NuGetUpgradeTargetFrameworks -Frameworks $KeepFrameworks)
    $sortedUpgrade = @(Sort-NuGetUpgradeTargetFrameworks -Frameworks $UpgradeFrameworks)

    $keepCondition    = Build-NuGetUpgradeFrameworkCondition -Frameworks $sortedKeep
    $upgradeCondition = Build-NuGetUpgradeFrameworkCondition -Frameworks $sortedUpgrade

    # Write the block whose lowest TFM sorts first (semantic order: netstandard* < net4* < net5+).
    $keepKey    = Get-TfmSortKey -Tfm $sortedKeep[0]
    $upgradeKey = Get-TfmSortKey -Tfm $sortedUpgrade[0]
    $writeKeepFirst = ($keepKey.Tier -lt $upgradeKey.Tier) -or
                      ($keepKey.Tier -eq $upgradeKey.Tier -and $keepKey.Major -lt $upgradeKey.Major) -or
                      ($keepKey.Tier -eq $upgradeKey.Tier -and $keepKey.Major -eq $upgradeKey.Major -and $keepKey.Minor -le $upgradeKey.Minor)

    if ($writeKeepFirst) {
        Add-NuGetUpgradePackageReferenceBlock -FilePath $FilePath -ItemName $ItemName -PackageId $PackageId -Version $CurrentVersion -Condition $keepCondition
        Add-NuGetUpgradePackageReferenceBlock -FilePath $FilePath -ItemName $ItemName -PackageId $PackageId -Version $NewVersion -Condition $upgradeCondition
    }
    else {
        Add-NuGetUpgradePackageReferenceBlock -FilePath $FilePath -ItemName $ItemName -PackageId $PackageId -Version $NewVersion -Condition $upgradeCondition
        Add-NuGetUpgradePackageReferenceBlock -FilePath $FilePath -ItemName $ItemName -PackageId $PackageId -Version $CurrentVersion -Condition $keepCondition
    }
}
