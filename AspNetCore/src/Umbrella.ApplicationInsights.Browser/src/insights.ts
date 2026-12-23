import { generateW3CId, InstrumentEvent, PageViewDataType, PageViewPerformanceDataType } from "@microsoft/applicationinsights-core-js";
import { ApplicationInsights, type ISenderConfig } from "@microsoft/applicationinsights-web";
import type { BrowserInsights } from "./bridge.ts";
import { sanitize, transport } from "./privacy.ts";

// The SDK's delayed auto-route callback can run under a later user and trace.
// Record each successful URL change synchronously, before the next application log.
function trackRoutes(sdk: ApplicationInsights): void
{
	let previous = location.href;
	function navigate()
	{
		const { href, pathname } = location;
		if (href === previous) return;
		const refUri = previous;
		previous = href;
		try
		{
			const context = sdk.core.getTraceCtx(true);
			if (!context) return;
			context.traceId = generateW3CId();
			context.pageName = pathname;
			sdk.core.setTraceCtx(context);
			sdk.trackPageView({ name: pathname, uri: href, refUri, properties: { duration: 0 } });
		}
		catch
		{ /* Telemetry must never interrupt navigation. */ }
	}

	InstrumentEvent(history, "pushState", { rsp: navigate }, true);
	InstrumentEvent(history, "replaceState", { rsp: navigate }, true);
	// Chromium can dispatch window popstate listeners in registration order even
	// with capture. The Navigation API reports the committed entry before popstate.
	window.navigation?.addEventListener("currententrychange", navigate);
	window.addEventListener("popstate", navigate, { capture: true });
	window.addEventListener("hashchange", navigate, { capture: true });
}

interface Attribution {
	traceID?: string;
	name?: string;
	authId?: string;
}

// The SDK types its extension bag as an open dictionary.
interface Extensions {
	trace?: { traceID?: string; name?: string };
	user?: { authId?: string };
}

// The properties plugin enriches events at completion. Carry the initiating context
// through the SDK's per-request hooks without serializing it as custom properties.
function configureTelemetry(sdk: ApplicationInsights): void
{
	const dependencies = new WeakMap<object, Attribution>();
	sdk.addDependencyListener(request =>
	{
		const operation = sdk.core.getTraceCtx();
		// The SDK starts an XHR span at open(). Align it with the active page at send().
		if (request.xhr && operation?.traceId && request.traceId !== operation.traceId)
			request.traceId = operation.traceId;

		// The SDK exposes a per-request context bag to both hooks.
		request.context = { ...request.context };
		dependencies.set(request.context, {
			traceID: request.traceId,
			name: operation?.pageName,
			authId: sdk.context.user.authenticatedId
		});
	});
	sdk.addDependencyInitializer(({ item, context }) =>
	{
		const source = context && dependencies.get(context);
		if (source) dependencies.set(item, source);
	});

	// The SDK emits one performance event for the document, after load timing is ready.
	let initial: Attribution | undefined;
	sdk.addTelemetryInitializer(item =>
	{
		try
		{
			const { baseType, baseData } = item;
			const ext: Extensions = item.ext ?? {};
			if (baseType === PageViewDataType && !initial)
			{
				initial = { traceID: ext.trace?.traceID, name: ext.trace?.name, authId: ext.user?.authId };
			}
			const source = baseType === PageViewPerformanceDataType ? initial : baseData && dependencies.get(baseData);
			if (source)
			{
				item.ext = ext;
				ext.trace ??= {};
				ext.trace.traceID = source.traceID;
				ext.trace.name = source.name;
				if (source.authId) (ext.user ??= {}).authId = source.authId;
				else if (ext.user) delete ext.user.authId;
			}
			return sanitize(item);
		}
		catch
		{
			return false;
		}
	});
}

function start(script: typeof document.currentScript): void
{
	if (!(script instanceof HTMLScriptElement) || window.umbrellaInsights) return;
	const endpoint = new URL(script.dataset.relay || "telemetry/v2/track", document.baseURI);
	if ((endpoint.origin !== location.origin && endpoint.protocol !== "https:") ||
		endpoint.username || endpoint.password || endpoint.search || endpoint.hash) return;

	const sender: Pick<ISenderConfig, "alwaysUseXhrOverride" | "httpXHROverride"> = {
		alwaysUseXhrOverride: true,
		httpXHROverride: transport(endpoint.href)
	};
	const sdk = new ApplicationInsights({ config: {
		// Routing and the real destination key belong exclusively to the relay.
		instrumentationKey: "00000000-0000-0000-0000-000000000000",
		endpointUrl: endpoint.href, userOverrideEndpointUrl: endpoint.href,
		// Authentication is opt-in through the bridge, including on the initial static page.
		cookieCfg: { ignoreCookies: ["ai_authUser"] },
		extensionConfig: {
			AppInsightsCfgSyncPlugin: { blkCdnCfg: true, cfgUrl: "", syncMode: 0 }
		},
		enableAutoRouteTracking: false, overridePageViewDuration: true, enableUnhandledPromiseRejectionTracking: true,
		excludeRequestFromAutoTrackingPatterns: [endpoint.href, "/_content/Umbrella.ApplicationInsights.Browser/"],
		disableCorrelationHeaders: true,
		enableSessionStorageBuffer: false, maxBatchSizeInBytes: 16000, maxBatchInterval: 5000,
		...sender,
		isBeaconApiDisabled: true, onunloadDisableBeacon: true, onunloadDisableFetch: true
	} });
	sdk.loadAppInsights();
	configureTelemetry(sdk);

	let user: string | null | undefined;
	window.umbrellaInsights = Object.freeze<BrowserInsights>({
		identify(id)
		{
			if (id === user) return;
			user = undefined;
			sdk.clearAuthenticatedUserContext();
			if (id) sdk.setAuthenticatedUserContext(id, undefined, false);
			user = id;
		},
		log(severityLevel, category, message, exception)
		{
			const properties = { category };
			if (exception)
			{
				const error = new Error(message);
				error.stack = exception;
				sdk.trackException({ exception: error, severityLevel, properties });
			}
			else sdk.trackTrace({ message, severityLevel, properties });
		},
		flush()
		{
			void sdk.flush();
		}
	});
	sdk.trackPageView({ name: location.pathname, uri: location.href });
	trackRoutes(sdk);
	window.dispatchEvent(new Event("umbrella-insights-ready"));
}

// An unavailable SDK must never interfere with application startup.
try
{
	start(document.currentScript);
}
catch
{ /* No fallback endpoint. */ }
