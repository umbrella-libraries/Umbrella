---
name: umbrella-dotnet-setup-hangfire
description: 'Set up Hangfire in an Umbrella ASP.NET Core server using shared SQL Server storage, in-process workers, an authorized dashboard, and isolated tests. Use for installing or wiring the scheduler.'
---

# Set Up Hangfire

## Purpose

Host Hangfire in the existing ASP.NET Core server process with SQL Server storage shared by its worker replicas. Use [Scaffold a Hangfire Job](../umbrella-dotnet-scaffold-hangfire-job/SKILL.md) for individual job adapters and schedules.

## Discovery

Locate the server project, central package file, application connection options, service and endpoint setup, existing scheduler configuration, and test factories. Identify which database identity runs the app and which installs schema objects. Use the consuming solution's connection names, policies, and hosting conventions.

## Step 1 -- Register packages and storage

- Add compatible `Hangfire.AspNetCore` and `Hangfire.SqlServer` references to the server. Pin their versions in `Directory.Packages.props` when the repo uses central package management. Verify the resolved SQL client and transitive dependencies against the project's package and security requirements.
- In the existing server registration path before `builder.Build()`, call `AddHangfire` and configure SQL storage with the app's existing connection configuration. Reuse the application database when appropriate. Use the provider's default `HangFire` schema and default queue for a standard setup. All replicas for a workload need the same storage and queue configuration. Keep unrelated environments isolated.
- For new Hangfire 1.8 storage, use `SetDataCompatibilityLevel(CompatibilityLevel.Version_180)`, `UseSimpleAssemblyNameTypeSerializer()`, and `UseRecommendedSerializerSettings()`. When integrating with existing storage, check the installed version's upgrade guidance before changing serialization or compatibility settings. Account for mixed versions during a rolling deployment.
- Choose who prepares the schema per environment. With automatic preparation, the app's runtime identity needs permission to create and upgrade Hangfire objects. A least-privilege hosted setup can instead apply the restored Hangfire.SqlServer package's matching `tools/install.sql` through the existing deployment before startup, set `PrepareSchemaIfNecessary = false` there, and grant runtime access to the installed job data. A common arrangement uses automatic preparation locally and deployment-owned preparation for hosted SQL. Keep Hangfire schema installation separate from EF migrations.

See the official [ASP.NET Core setup](https://docs.hangfire.io/en/latest/getting-started/aspnet-core-applications.html) and [SQL Server storage guide](https://docs.hangfire.io/en/latest/configuration/using-sql-server.html).

## Step 2 -- Wire workers and the dashboard

- Bind and validate typed options at startup. Expose an enable switch and a positive worker count. Two workers per replica is an example starting point for a small maintenance workload. Add `AddHangfireServer` once in each enabled worker replica and wire the existing recurring registrar if present. In an in-process setup, the disabled path skips scheduler registration, processing, and dashboard mapping on that replica. Set disablement consistently across replicas when pausing scheduling.
- If a dashboard is part of the setup, use endpoint routing and `MapHangfireDashboardWithAuthorizationPolicy`, or the installed version's equivalent. Use the application's existing operational administrator policy and verify authorization for every dashboard request, including assets and mutation endpoints. Keep Hangfire's antiforgery protection. Hide the storage connection string and retain trigger/retry controls for authorized operators when requested.
- If the app has a Blazor admin menu, put the dashboard link in the same policy's navigation block. Use full-page navigation to the server endpoint.

## Verification

1. Read `.ai-shared\bundles\umbrella\analyzer-compatibility.md`, then restore and build the affected projects with installed analyzers.
2. Disable Hangfire in ordinary test hosts. If a WebApplicationFactory applies its configuration after the startup registration decision, verify the resulting service collection and suppress only the Hangfire worker and recurring registrar in that fixture. Preserve other startup services.
3. Explicitly enable the scheduler against disposable SQL Server for scheduler tests. Verify storage preparation with the chosen identity and that the enabled host starts workers, while the disabled host neither starts workers nor exposes the dashboard. If enabled, verify dashboard pages, assets, and operations for authorized and denied users, and exercise a mutation with and without a valid antiforgery token.
4. Document connection and schema ownership, the worker count, the dashboard route if any, and the need for a running Hangfire server. When jobs replace hosted loops, verify a deployment sequence that avoids concurrent legacy and replacement execution.
