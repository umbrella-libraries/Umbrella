import type { SeverityLevel } from "@microsoft/applicationinsights-core-js";

export interface BrowserInsights {
	identify(id: string | null): void;
	log(level: SeverityLevel, category: string, message: string, exception?: string | null): void;
	flush(): void;
}

declare global
{
	interface Window {
		umbrellaInsights?: Readonly<BrowserInsights>;
	}
}

type LogArguments = Parameters<BrowserInsights["log"]>;

// Loaded independently after interactive render. Never wait for the SDK.
let current: string | undefined;
let identity: string | null = null;

function applyIdentity()
{
	const target = window.umbrellaInsights ?? window.umbrellaInsightsEarly;
	target?.identify(identity);
}

window.addEventListener("umbrella-insights-ready", () =>
{
	try
	{
		applyIdentity();
	}
	catch
	{ /* Never propagate a failed SDK call into window.onerror. */ }
}, { once: true });

export function attach(owner: string): void
{
	current = owner;
	identity = null;
	applyIdentity();
}

export function identify(owner: string, id: string | null): void
{
	if (owner !== current) return;
	identity = id;
	applyIdentity();
}

export function log(...args: LogArguments): void
{
	// Only early capture can assign buffered logs to the original navigation.
	// Once it expires, drop logs until the SDK can supply a live operation.
	const target = window.umbrellaInsights ?? window.umbrellaInsightsEarly;
	target?.log?.(...args);
}
