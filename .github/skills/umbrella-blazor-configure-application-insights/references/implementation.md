# Browser telemetry implementation and verification

## Packages and deployment

Use matching versions of `Umbrella.AspNetCore.WebUtilities.ApplicationInsights` on the ASP.NET Core backend and `Umbrella.AspNetCore.Blazor.ApplicationInsights` in the Blazor project that renders its components. Both reference `Umbrella.ApplicationInsights.Browser`, which ships Microsoft's pinned SDK, bridge and license notices as Razor static assets. A JS-only frontend can reference the browser package directly. Keep Azure dependencies on the backend. The separate server logging package has a different purpose.

In consumers, serve the package’s static web assets. Verify both URLs from a published build and invalidate caches on upgrade. Consumers need no TypeScript compiler, Webpack setup or application-specific SDK dependency.

### Maintaining the browser package in Umbrella

- Edit `AspNetCore/src/Umbrella.ApplicationInsights.Browser/src/`. Keep the bounded chronological buffer for navigation, JavaScript errors and queued Blazor logs in `early.ts`, SDK startup and live navigation in `insights.ts`, sanitization and relay transport in `privacy.ts`, and the typed Blazor interop contract in `bridge.ts`. The bridge must load independently of the SDK. Use type-only imports for shared contracts and validate untrusted JSON before use.
- From the Umbrella root run `npm ci`, then `npm run build --workspace umbrella.applicationinsights.browser` for development. Both build modes run the TypeScript 7 strict no-emit check and shared ESLint rules before Webpack transpiles. Align compiler versions and browser settings with Umbrella.AspNetCore.Blazor. Keep MSBuild TypeScript compilation disabled.
- Run `npm test --workspace umbrella.applicationinsights.browser` before packing. Its pretest builds the release assets. Use `npm run build:insights` to rebuild release assets separately. Verify the NuGet contains `staticwebassets/dist/early.js` and the matching embedded startup script, the classic async script `staticwebassets/dist/insights.js`, the independent ES module `staticwebassets/bridge.js` exporting `attach`, `identify` and `log`, and license notices. Check that release assets contain no TypeScript sources or source maps. Keep both paths stable and leave generated files untouched.

## ASP.NET Core relay

Import `Umbrella.AspNetCore.WebUtilities.ApplicationInsights`. Reuse the host's singleton `Azure.Core.TokenCredential` (managed identity when deployed). Ensure that identity has Monitoring Metrics Publisher at the target resource. Use the host's actual test and design-time guards.

```csharp
if (!builder.Environment.IsDevelopment() && !testHost && !designTime)
{
    string connection = BrowserRelayOptions.ResolveConnectionString(builder.Configuration);
    builder.Services.AddUmbrellaApplicationInsightsRelay(connection);
}
// After builder.Build(), with trusted forwarding configured first
if (app.Services.GetService<BrowserRelayOptions>() is not null)
    app.MapUmbrellaApplicationInsightsRelay();
```

Resolve `ApplicationInsights:ConnectionString` then `APPLICATIONINSIGHTS_CONNECTION_STRING` for a blank section. Require a nonempty GUID key and an explicit regional HTTPS ingestion root under `.in.applicationinsights.azure.com`. Never expose the Azure connection string, access token or real key to the browser. The relay replaces the placeholder key and sends to regional `/v2.1/track` with the Monitor scope. Keep browser identity untrusted, even when it matches a claim. Preserve correlation, HTTP 206 response bodies and Retry-After. The browser retries transient failures up to twice, using only the failed transient indexes on partial acceptance. It skips retries during unload and when the requested wait exceeds 60 seconds. Keep remote redirects disabled and exclude request bodies from server and gateway logs.

Defaults are 128 KiB, 100 envelopes, 120 requests per remote IP per minute and eight seconds including token acquisition. Configure `MaxBytes`, `MaxEvents`, `RequestsPerMinute` and `Timeout` on registration if necessary. Trust forwarded addresses only from known proxies. Verify client IP, scheme, host and Fetch Metadata reach the endpoint. Rate limiting is per process. Check edge limits and shared NAT traffic.

## Browser hosts

The Blazor component and MVC helper inline the compiled startup buffer under the supplied CSP nonce before loading the SDK asynchronously. Keep this order. The buffer makes no requests, expires after 60 seconds and retains up to ten JavaScript errors, fifty Blazor logs and thirty page entries with sanitized paths. If early capture has expired or is unavailable, drop logs until the SDK is ready. Keep the current user identity for live events. The SDK replays these events once with their original page context. Keep trace headers enabled for same-origin API calls. Exclude the relay and other origins.

Set `Referrer-Policy: no-referrer` on sensitive HTML responses before subresources load. Keep the form and browser URL intact. Permit self-hosted scripts under the existing nonce policy and the relay in connect-src. Remove old monitor CDN allowances only after checking other emitters. The browser uses the packaged SDK, redacts before the first page view and again before upload, and tracks subsequent route changes automatically. Umbrella names views by pathname and records them synchronously. Leave SDK auto-route tracking disabled to avoid a second delayed view with the wrong identity. Never send raw secrets in messages or custom fields. Verify the approved field set with representative errors.

### Blazor Web App

Import `Umbrella.AspNetCore.Blazor.ApplicationInsights`. Register `services.AddUmbrellaBrowserInsights()` on each interactive host and for prerendering. User attribution is opt-in. The SDK ignores pre-existing ai_authUser cookies. Failed identity resolution clears the previous ID. A failed interop update gets one delayed retry and remains eligible on subsequent notifications. Pass a selector such as `user => user.FindFirst(ClaimTypes.NameIdentifier)?.Value` only if the claim is an approved opaque ID. Never select email or display name. Ensure authentication state carries the claim into WASM.

In the document head after the base element, when the relay is registered, render `<BrowserInsightsScript Nonce="@nonce" />`. Set `RelayUrl="/telemetry/v2/track"` for a root-relative release probe, or retain the base-relative default under a prefix. Pass the enabled state as a serializable Boolean to interactive routes and render `<BrowserInsights />` inside their interactive boundary. For per-page modes, place it inside the interactive root. Static SSR only needs the head script. Server circuits use scoped interop and retain host .NET logging. Interactive WASM adds one Warning-and-above logger after render. Auto must work on both visits.

### Standalone WebAssembly

Register the Blazor services and interactive component as above. In the enabled deployment's index.html after base, include

```html
<script src="_content/Umbrella.ApplicationInsights.Browser/dist/early.js"></script>
<script async src="_content/Umbrella.ApplicationInsights.Browser/dist/insights.js"></script>
```

The small first script installs the buffer synchronously. To avoid a separate parser-blocking request in a static host, inline the published early.js verbatim at build time with a matching CSP hash or nonce. Keep the full SDK asynchronous.

Forward the base-relative `telemetry/v2/track` path to the separately hosted ASP.NET Core relay, preserving origin and avoiding redirects or SPA fallback. Prefer this same-origin deployment. For direct cross-origin delivery set `data-relay="https://relay.example.net/telemetry/v2/track"` on the script and register `options => options.AllowedOrigins.Add("https://portal.example.org")` on the backend. Require exact HTTPS origins without trailing slashes. Add just the relay origin to connect-src. Keep CORS scoped to this endpoint and avoid competing global policies. Preserve POST, OPTIONS, Content-Type and Retry-After. Never attach cookies or bearer credentials.

### MVC and Razor Pages

Add `@addTagHelper *, Umbrella.AspNetCore.WebUtilities.ApplicationInsights` in the applicable _ViewImports.cshtml. In the enabled shared head render `<umbrella-application-insights nonce="@nonce" />`. The helper respects PathBase and accepts `relay-url` for an override. No Blazor service registration is required.

## Verification and release

- Keep ordinary application factories offline. In a dedicated fixture use a synthetic valid regional configuration, a fake TokenCredential and `ConfigurePrimaryHttpMessageHandler` on the returned client builder to capture ingestion without outbound access. Bypass any default 204 telemetry interception for this test only. Verify key replacement, scope, bearer header, operation ID, status, timeout, throttling, streamed byte and item limits and invalid payloads.
- Visit a static password reset with a synthetic code before WASM. Inspect both headers and bodies of page views, performance data, dependencies, exceptions and nested referrers. Require no code or Referer leak, no direct Azure or remote config requests, no CSP violations and no recursive uploads.
- Seed an old ai_authUser cookie and verify the static page is anonymous. Force an interop failure during logout and a selector failure during a user switch. Verify that a stale callback cannot restore the old identity. Navigate twice within 500 ms and issue a same-URL replaceState. Expect each destination once. Return a mixed 206 followed by throttling and verify only transient items are retried after Retry-After.
- Hold the SDK response, raise a synthetic error, then navigate using an application link. Release the SDK and verify one view for each path, a redacted exception on the original operation and a same-origin API traceparent matching the destination. Check the relay and third-party requests carry no SDK correlation headers.
- Delay, block and abort the bundled script. Failed loads must produce zero uploads. Check usable login, navigation, authorized dialogs, no visible Blazor error or stale queue calls, and exactly one page view per navigation. Push two routes in quick succession with different users and log on each. Verify each view has its destination pathname and matches its log's authenticated user, operation name and operation ID, including when logout follows immediately. A same-URL history change must preserve the operation ID without emitting a view.
- Before releasing a delayed SDK, record a Blazor warning and exception, navigate, change users and log again. Match each log exactly once to its originating page operation and the identity at log time. Evict old pages with their queued events. Test reordered relay delivery by holding the initial view until the destination arrives when sent separately. Wait with a timeout for all expected views and exceptions before asserting counts.
- Delay fetch and XHR across sign-in and account switches. Open an XHR before navigation, send it afterward and confirm its operation ID, name and user match a log at send time, even if logout precedes completion. Verify dependencies retain the initiating user and operation, and document performance retains the initial view's context. Register a normal popstate handler before loading the bundle and verify its immediate logs and requests use the destination operation on Back and Forward.
- Exercise multiple roots, reconnect, cold and warm Auto, identity changes, logout, failed interop and Warning versus Information. Test allowed and denied origins, preflight, ordinary POSTs, throttling and credential-free unload.
- For an authorized release, publish Umbrella first, restore from the normal feed, update the pinned Umbrella.AI.Tools and run `umbrella-ai update`. Smoke-test nonproduction before promotion. Check page views, warnings, exceptions, user IDs, ingestion failures and new push errors in a post-release window. Retain the previous deployment and matching configuration for rollback.
