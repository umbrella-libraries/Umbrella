---
name: umbrella-nuget-safe-upgrade
description: 'Safely analyze and apply NuGet package upgrades in multi-targeted .NET repositories using exclusions, framework-aware version selection, restore checks, and transitive dependency graph validation. Also use to fix a vulnerable NuGet package, or to accept one that cannot be upgraded as a tracked exception.'
---

# NuGet Safe Upgrade

## Purpose

This skill safely analyzes and applies NuGet package upgrades while respecting exclusions, framework-coupling rules, and transitive dependency graph constraints.

## Assets

- `scripts\Invoke-NuGetSafeUpgrade.ps1`
- `scripts\NuGetSafeUpgrade.Common.ps1`
- `scripts\Test-NuGetSafeUpgrade.Common.ps1`
- `nuget-upgrade-exclusions.schema.json`

## Inputs

- optional package IDs to limit scope
- optional project paths to limit scope
- repository root or current working directory
- root-level `nuget-upgrade-exclusions.json`

The workflow discovers a root-level `.sln` or `.slnx` and accepts an explicit `-SolutionPath`. If both formats are present, discovery prefers `.sln`. Use a .NET SDK that supports the solution format, MSBuild property evaluation, `dotnet nuget config paths`, and `dotnet package search`.

MSBuild evaluates `TargetFramework` and `TargetFrameworks` for each project, including values inherited from `Directory.Build.props` and other imports. The evaluated frameworks drive both direct-version caps and resolved-graph checks.

Package discovery uses the repository's effective NuGet configuration and credential providers. When package source mappings are configured, the search uses the enabled sources for the most specific match. A failure from any queried source stops version discovery with its diagnostic.

## Workflow

1. Read `nuget-upgrade-exclusions.json`.
2. Run the wrapper script in `.claude\skills\umbrella-nuget-safe-upgrade\scripts\`.
3. Start in Analyze mode unless the user explicitly requested direct application.
4. Filter scope by package IDs or project paths if provided.
5. Let the shared implementation select the highest safe candidate version for each package.
6. Keep only changes that pass restore and transitive graph checks.
7. Return successful, skipped, and blocked packages with override guidance.
8. After each Apply pass, check the blocked list for lockstep family packages and run a second Apply pass if any are present.
9. After the final Apply pass, run `dotnet build <solutionPath>` and verify the solution builds cleanly. Report any build failures before declaring the upgrade complete.
10. Run the package audit (see [Vulnerable packages](#vulnerable-packages)). Remove the exceptions it reports as no longer needed, and report anything it fails on.

## Version forms

Only plain versions (`1.2.3`, `1.2.3.4`, `1.2.3-preview.1`) are upgraded. A `PackageReference` or `PackageVersion` whose `Version` uses an MSBuild property (such as `$(CmsCoreVersionCommon)` set in an imported `build\DependencyVersions.props`), a version range (`[1.0,2.0)`) or a floating version (`1.*`) goes to `skipped` with a reason, and the run continues with the other packages. Update those properties or versions by hand. Exclusions are checked first, so an excluded package still reports its exclusion reason.

## Vulnerable packages

The `Umbrella.CodingStandards.Tools` dotnet tool audits the repository's NuGet and npm packages, and fails on any known vulnerability of high or critical severity that the repository hasn't accepted. CI can run the same command as a gate.

```powershell
dotnet tool run umbrella-coding-standards audit-packages
```

`--fail-on` changes the severity, `--solution` chooses between several solutions, and `--no-restore` reads the audit from a restore that has just run. Every project needs `NuGetAuditMode` set to `all`, the default for .NET 10 and later, so set it in `Directory.Build.props` when a project targets an earlier framework. At least one source must provide vulnerability data, as nuget.org does: when none of the package sources does, add one that does to `auditSources` in `nuget.config`. Projects outside the solution aren't audited, only named as a warning. If the repository doesn't have the tool, or its version has no such command, use the NU1901 to NU1904 warnings from `dotnet restore --force` and say that the exceptions weren't checked.

For each vulnerability it fails on:

1. Upgrade the package, or the package that brings it in. If no parent has a fixed version, pin the fixed version with a `PackageVersion` (`CentralPackageTransitivePinningEnabled`) or a direct reference. Build and test what uses it.
2. Remove the package if nothing uses it.
3. Only when neither works, propose an exception to the user. Never add one without their agreement: accepting a risk is their decision.

Exceptions go in `vulnerabilityExceptions` in `nuget-upgrade-exclusions.json`:

```json
"vulnerabilityExceptions": [
  {
    "package": "Example.Transitive",
    "advisories": ["GHSA-xxxx-xxxx-xxxx"],
    "reason": "Fixed in 5.0.0, which Example.Parent 3.x can't load. Only parses files in this repository.",
    "reviewBy": "2027-03-31",
    "blockedBy": "Example.Parent"
  }
]
```

- **An exclusion accepts nothing by itself.** `packages` and `patterns` say what is held back from upgrades. A new advisory for a held-back package still fails the audit, so someone looks at it.
- **`blockedBy`** names the exclusion that prevents the fix, so its reason isn't repeated. When that exclusion is removed, the exception fails the audit until it is removed too.
- **`reason`** says why the fix can't be applied and why the risk is acceptable: what reaches the vulnerable code, and whether the package ships or is only used to build.
- **`reviewBy`** is the last day the exception is valid. The audit warns for 30 days before it and fails after it. Three to six months is usual; ask the user.
- Don't use `NuGetAuditSuppress`, or `NoWarn` with an NU190x code. The audit fails on both, because they hide a vulnerability without a review date.
- When the repository sets `TreatWarningsAsErrors`, an accepted vulnerability still fails every other restore and build. Add `NU1901;NU1902;NU1903;NU1904` to `WarningsNotAsErrors` in `Directory.Build.props`: they stay visible as warnings, and the audit decides what fails.

## Framework package baselines

Packages listed in `frameworkCoupledFamilies` (in `nuget-upgrade-exclusions.json`) are capped at the target framework's major version for net5+ TFMs. Both direct references and resolved transitive dependencies must respect that cap: .NET 8 stays on major 8 or lower, .NET 9 on major 9 or lower, and .NET 10 on major 10 or lower.

Legacy TFMs can use an explicit package baseline through `frameworkMajorOverrides`. The Umbrella repository and starter configuration set `"frameworkMajorOverrides": { "netstandard2.0": 10, "net462": 10 }`, allowing compatible framework-coupled packages and dependencies through major 10 on both targets, matching the .NET 10 cap. This permits upgrades such as `System.Text.Json` 6.x to 10.x and Redis 2.x to 3.x, provided restore and resolved-graph checks pass. Package major 10 does not itself imply a .NET 10 runtime requirement; the candidate must still supply assets compatible with the actual target framework.

Overrides apply only to legacy TFMs (`netstandard*`, `net4*`); they cannot raise the .NET 8 or 9 caps. Unconfigured legacy TFMs retain the current-major cap for direct framework-coupled packages and the package-major-upgrade guard. They do not have a numeric transitive cap; configure a baseline if one is required. Existing configurations without this optional property keep their previous behavior.

`System.Text.Json` and `System.Net.Http.Json` remain in `frameworkCoupledFamilies`, so their direct and transitive versions follow these baselines. Do not pin `netstandard2.0` or `net462` to an old package major solely because it is a legacy TFM.

`Microsoft.Extensions.Caching.Hybrid` is covered by the existing `Microsoft.Extensions.` family prefix. Keep its version framework-coupled: .NET 9 references stay on the 9.x line while .NET 10 references track the 10.x line.

`Microsoft.Maui.` packages follow the same contract and must also appear in `frameworkCoupledFamilies`. More generally, any SDK family whose major version must match the target framework's major (MAUI, ASP.NET Core, EF Core, etc.) belongs in this list. Check conditional references against the target framework's cap or configured legacy baseline. If a framework-coupled family is missing from `frameworkCoupledFamilies`, add it to `nuget-upgrade-exclusions.json` before re-running.

A cap that applies to only *some* of a project's TFMs does not block the upgrade outright: the capped TFMs keep the current version and the remaining TFMs are upgraded, via the framework split described below. An unconditional reference in a multi-targeted project therefore becomes per-TFM conditional blocks on first upgrade — each tracking its own major thereafter.

## Framework-split upgrades

When a package upgrade is blocked on some TFMs but would be safe on others, the script automatically splits the single unconditional `<PackageReference>` into per-framework conditional `<ItemGroup>` blocks:

- **Blocked TFMs** keep the current version (e.g., `net8.0`/`net9.0` when the new version pulls v10 framework-coupled dependencies).
- **Allowed TFMs** receive the upgraded version (e.g., `netstandard2.0` and `net462` with configured major-10 baselines, and `net10.0`).

Split candidates appear in the `successful` list with action `Analyzed (split candidate)` or `Applied (split by framework)` and include `upgradeFrameworks`/`keepFrameworks` fields.

Split only applies to unconditional `PackageReference` items directly in `.csproj` files. `PackageVersion` entries in `Directory.Packages.props` and already-conditional references are not split.

For Central Package Management, each `PackageVersion` condition is evaluated against the consuming project's `TargetFramework` and `MSBuildProjectName`. Only matching project/framework pairs are validated, and the exact centralized item is updated even when multiple conditional entries share a package ID and version.

Unversioned `PackageReference` items declared in the nearest `Directory.Packages.props` are included in the consumer inventory, including shared test tooling. Their item and group conditions are respected, with an unconditional project `IsTestProject` value used to distinguish test consumers. An absent or conditional value remains unknown because imports can set it; affected references are validated conservatively. These central references receive the same restore and resolved-graph checks as references declared in `.csproj` files.

With `CentralPackageTransitivePinningEnabled`, a `PackageVersion` also sets the version wherever the package is only a transitive dependency, including a security pin that nothing references directly. Each such `PackageVersion` is also validated against the projects that import the same `Directory.Packages.props`, have pinning enabled, and resolve the package. The script reads which target frameworks resolve it from each project's `project.assets.json`, and evaluates the `PackageVersion` condition with the project's evaluated `IsTestProject`. A project that has not been restored is validated on every framework the condition allows. Those frameworks get the framework-coupled cap, the restore and the resolved-graph checks. A pin that no project resolves is restored against the solution only, so check whether it is still needed.

**TFM ordering:** Condition strings and `<ItemGroup>` blocks are written in ascending semantic order: `netstandard*` (lowest) → `net4*` → `net5+` (ascending by major version). Lower TFMs always appear first in the file, matching conventional `.csproj` reading order.

**Legacy-TFM major-version guard:** For unconfigured `netstandard*` and `net4*` TFMs, a candidate that bumps the package's major version is automatically added to the blocked set. An explicit `frameworkMajorOverrides` entry replaces this blanket guard with the configured direct and transitive package cap plus restore validation. `-OverrideBlockedPackageId` remains available after manual review, but is not needed for compatible upgrades within a configured baseline.

## Lockstep package families

Some packages must be upgraded together — for example `System.Composition.AttributedModel`, `System.Composition.Runtime`, and `System.Composition.TypedParts` all share the same version number and each member pulls the others transitively.

The script processes packages independently, so when it tests a family member in isolation the siblings have already been reverted (Analyze) or not yet written (Apply). This produces a NU1605 blocked result:

```
Candidate X.Y.Z failed restore: Detected package downgrade: <SiblingPackage> from X.Y.Z to <OldVersion>
```

**How to identify:** a blocked package's NU1605 error references sibling packages that appear in the *successful* list of the same report, upgraded to the same candidate version.

**How to resolve:** in Apply mode no action is needed — siblings are written to disk before each subsequent package is tested, so the family resolves in a single Apply pass. In Analyze mode the blocked entry is expected; proceed directly to Apply.

## Command examples

Analyze:

```powershell
powershell -ExecutionPolicy Bypass -File .claude\skills\umbrella-nuget-safe-upgrade\scripts\Invoke-NuGetSafeUpgrade.ps1 -Mode Analyze
```

Apply:

```powershell
powershell -ExecutionPolicy Bypass -File .claude\skills\umbrella-nuget-safe-upgrade\scripts\Invoke-NuGetSafeUpgrade.ps1 -Mode Apply
```

Override a blocked package after review:

```powershell
powershell -ExecutionPolicy Bypass -File .claude\skills\umbrella-nuget-safe-upgrade\scripts\Invoke-NuGetSafeUpgrade.ps1 -Mode Apply -PackageId Microsoft.Extensions.Logging.Abstractions -OverrideBlockedPackageId Microsoft.Extensions.Logging.Abstractions
```

## Output expectations

- `successful`: packages safely upgraded or safe upgrade candidates in Analyze mode
- `skipped`: packages excluded, with no newer safe version, or whose version is an MSBuild property, range or floating version
- `blocked`: packages that failed compatibility or graph checks
- `options`: the requested package/project filters, prerelease setting, configured framework-major baselines, and explicit blocked-package overrides; each blocked item also contains safe follow-up commands
- `warnings`: problems that did not stop the run, such as a failed closing restore. Any run that restored a candidate ends with `dotnet restore` of the solution, so `obj` folders match the files left on disk and not a rejected candidate.

## Safety rules

- Never ignore `nuget-upgrade-exclusions.json`.
- Never add, extend or widen a vulnerability exception without the user's agreement.
- The scripts never scan, restore or rewrite files in nested git worktrees or repositories (any subdirectory with its own `.git` file or folder, such as other sessions' `.claude\worktrees\<name>`) or in `.git`, `.claude`, `.agents`, `node_modules`, `bin` and `obj` folders; upgrade each worktree by running from its own root.
- Never flatten framework-specific versions into a single package version.
- Never keep a candidate that fails restore.
- Review newly introduced NuGet audit warnings, including dependencies of fallback candidates. Keep a vulnerable fallback blocked unless a compatible patched dependency set has been validated.
- Never treat a NuGet source/query failure as evidence that no newer versions exist; stop and surface the failure.
- Never keep a candidate that resolves framework-coupled package families beyond the target framework major or its configured legacy baseline unless explicitly overridden.
- Always verify that already-conditional package references are upgraded to a version compatible with their condition's TFM. If a package family is TFM-version-coupled but absent from `frameworkCoupledFamilies`, add it before applying upgrades.
- Never declare an Apply pass complete without running `dotnet build` to confirm the solution compiles cleanly.
- Keep reusable logic in `.ai-shared\` and keep this folder as a thin wrapper.
