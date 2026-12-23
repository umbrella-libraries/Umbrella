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
const logs: { identity: string | null; args: LogArguments }[] = [];

function deliver()
{
	const sdk = window.umbrellaInsights;
	if (!sdk)
	{
		window.umbrellaInsightsEarly?.identify(identity);
		return;
	}
	try
	{
		for (const entry of logs.splice(0))
		{
			sdk.identify(entry.identity);
			sdk.log(...entry.args);
		}
	}
	finally
	{
		sdk.identify(identity);
	}
}

window.addEventListener("umbrella-insights-ready", () =>
{
	try
	{
		deliver();
	}
	catch
	{ /* Never propagate a failed SDK call into window.onerror. */ }
}, { once: true });

export function attach(owner: string): void
{
	current = owner;
	identity = null;
	deliver();
}

export function identify(owner: string, id: string | null): void
{
	if (owner !== current) return;
	identity = id;
	deliver();
}

export function log(...args: LogArguments): void
{
	if (logs.length < 50) logs.push({ identity, args });
	deliver();
}
