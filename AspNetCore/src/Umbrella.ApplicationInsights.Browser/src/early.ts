import type { BrowserInsights } from "./bridge.ts";
import { sanitize } from "./privacy.ts";

export type EarlyEvent =
	| { path: string; user: string | null }
	| { args: Parameters<BrowserInsights["log"]>; user: string | null }
	| { message: string; stack?: string; user: string | null };

declare global
{
	interface Window {
		umbrellaInsightsEarly?: {
			log: BrowserInsights["log"];
			identify(id: string | null): void;
			drain(): EarlyEvent[];
		};
	}
}

// Runs in the document head. No SDK, storage, network traffic or application dependencies.
function capture(): void
{
	if (window.umbrellaInsights || window.umbrellaInsightsEarly) return;

	let user: string | null = null;
	let previous = location.href;
	const events: EarlyEvent[] = [{ path: location.pathname, user }];
	const controller = new AbortController();
	const options = { capture: true, signal: controller.signal };
	let errors = 0;
	let logs = 0;
	let pages = 1;

	function navigate()
	{
		if (controller.signal.aborted || previous === location.href) return;
		previous = location.href;
		// Always keep the initial page and a recent window of navigation.
		if (pages >= 30)
		{
			// Evict a whole page so its logs can never inherit another operation.
			const oldest = events.findIndex((event, index) => index > 0 && "path" in event);
			const next = events.findIndex((event, index) => index > oldest && "path" in event);
			events.splice(oldest, next - oldest);
		}
		else pages++;
		events.push({ path: location.pathname, user });
	}

	function record(reason: unknown, fallback: string)
	{
		if (errors >= 10) return;
		try
		{
			const error = reason instanceof Error ? reason : undefined;
			const message = error?.message || (typeof reason === "string" ? reason : fallback);
			const event = { message: message.slice(0, 1024), stack: error?.stack?.slice(0, 4096), user };
			if (sanitize(event) && event.message)
			{
				events.push(event);
				errors++;
			}
		}
		catch
		{ /* Ignore inaccessible error details. */ }
	}

	const timer = setTimeout(() => window.umbrellaInsightsEarly?.drain(), 60000);
	window.umbrellaInsightsEarly = {
		log(...args)
		{
			if (logs >= 50 || !sanitize(args)) return;
			events.push({ args, user });
			logs++;
		},
		identify(id)
		{
			user = id;
		},
		drain()
		{
			clearTimeout(timer);
			controller.abort();
			delete window.umbrellaInsightsEarly;
			return events.splice(0);
		}
	};

	window.addEventListener("error", e =>
	{
		if (e instanceof ErrorEvent) record(e.error, e.message);
	}, options);
	window.addEventListener("unhandledrejection", e => record(e.reason, "Unhandled rejection"), options);
	window.addEventListener("popstate", navigate, options);
	window.addEventListener("hashchange", navigate, options);
	window.navigation?.addEventListener("currententrychange", navigate, options);
	for (const key of ["pushState", "replaceState"] as const)
	{
		// Preserve the original receiver with apply and restore the exact method on handoff.
		// eslint-disable-next-line @typescript-eslint/unbound-method
		const original = history[key];
		const wrapped: History[typeof key] = function(this: History, ...args)
		{
			original.apply(this, args);
			navigate();
		};
		history[key] = wrapped;
		controller.signal.addEventListener("abort", () =>
		{
			if (history[key] === wrapped) history[key] = original;
		});
	}
}

try
{
	capture();
}
catch
{ /* Startup must continue even if early capture is unavailable. */ }
