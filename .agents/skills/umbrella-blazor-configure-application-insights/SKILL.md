---
name: umbrella-blazor-configure-application-insights
description: "Configure or migrate Application Insights browser telemetry in Blazor Web Apps, standalone Blazor WebAssembly, MVC and Razor Pages with Umbrella’s packaged JavaScript SDK, privacy filters and managed identity relay."
---

# Configure browser Application Insights

Use this workflow for browser monitoring on .NET 10 and 11. Preserve existing server telemetry, unrelated analytics and authentication workflows. Read [implementation and verification](references/implementation.md) and `.ai-shared\bundles\umbrella\analyzer-compatibility.md` before editing.

1. Locate the document head or shared layout, application base path, render modes, consent boundary, interactive entry points, authentication provider, existing emitters, CSP and deployment checks. Identify the ASP.NET Core relay host and its trusted proxy configuration. Confirm which opaque user claim, if any, may be collected.
2. Select matching published versions of the Umbrella packages. Respect central package management. For a preview, use a separate checkout and a temporary NuGet source with exact ID mappings. Verify resolved package metadata and publish the consumer without building the SDK there. For changes to Umbrella’s own browser package, follow the strict TypeScript and Webpack checks in the implementation reference.
3. Configure the server relay and host once. Keep Development, isolated tests and EF design time offline by default. Validate the destination at startup whenever enabled. Use the same decision for the script, interactive component and mapped endpoint. Standalone sites need a separately deployed relay and environment-specific HTML.
4. Remove superseded CDN snippets, placeholders, proxies, duplicate route emitters, BlazorApplicationInsights initialization and custom browser logging, identity and relay code. Retain host CSP nonces, referrer protection, release probes and unrelated permissions.
5. Test the delivered script, HTTP headers, payloads, authentication transitions and upstream boundary with synthetic data. Run the installed analyzers, build and publish. Report exact package versions, tested hosts, gaps and outstanding release steps. Keep live ingestion, role changes and deployments separate unless authorized.
