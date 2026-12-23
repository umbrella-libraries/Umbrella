import type { IXHROverride } from "@microsoft/applicationinsights-core-js";

function isRecord(value: unknown): value is Record<string, unknown>
{
	return value !== null && typeof value === "object";
}

// The SDK enriches events between initialization and serialization. Scrub both stages.
export function sanitize(item: unknown, depth = 0): boolean
{
	if (depth > 24) return false;
	if (!isRecord(item)) return true;
	for (const key of Object.keys(item))
	{
		if (/[?#]|%(?:25)*(?:3f|23)|\b(?:code|token|password|access_token|id_token|refresh_token)=/i.test(key)) return false;
		const value = item[key];
		if (typeof value === "string")
		{
			item[key] = value.split(/[?#]|%(?:25)*(?:3f|23)|\b(?:code|token|password|access_token|id_token|refresh_token)=/i, 1)[0];
		}
		else if (!sanitize(value, depth + 1)) return false;
	}
	return true;
}

const transient = new Set([408, 429, 500, 502, 503, 504]);
const maxRetries = 2;
const maxWait = 60000;

function retryDelay(header: string | undefined, attempt: number): number
{
	const backoff = 1000 * 2 ** attempt;
	if (!header) return backoff;
	const delay = /^\d+$/.test(header) ? Number(header) * 1000 : Date.parse(header) - Date.now();
	return Number.isNaN(delay) ? backoff : Math.max(backoff, delay);
}

// The ingestion response indexes the submitted array, including on subsequent retries.
// Never replay accepted items or guess which ones failed on an invalid partial response.
function partialFailures(batch: unknown[], body: string): unknown[] | null
{
	try
	{
		const parsed: unknown = JSON.parse(body);
		if (!isRecord(parsed)) return null;
		const { itemsReceived, itemsAccepted, errors } = parsed;
		if (itemsReceived !== batch.length || !Array.isArray(errors) ||
			itemsAccepted !== batch.length - errors.length) return null;
		const failed = new Set<number>();
		const retry: unknown[] = [];
		for (const error of errors)
		{
			if (!isRecord(error)) return null;
			const { index, statusCode } = error;
			if (typeof index !== "number" || typeof statusCode !== "number" || !Number.isInteger(index) || index < 0 || index >= batch.length ||
				failed.has(index) || !Number.isInteger(statusCode)) return null;
			failed.add(index);
			if (transient.has(statusCode)) retry.push(batch[index]);
		}
		return retry;
	}
	catch
	{
		return null;
	}
}

interface RelayResponse {
	status: number;
	headers: Record<string, string>;
	body: string;
}

async function post(url: string, batch: unknown[], sync?: boolean): Promise<RelayResponse>
{
	const controller = new AbortController();
	const timeout = setTimeout(() => controller.abort(), 15000);
	try
	{
		const options: RequestInit & { Microsoft_ApplicationInsights_BypassAjaxInstrumentation: true } = {
			method: "POST", body: JSON.stringify(batch),
			headers: { "Content-Type": "application/json" },
			keepalive: !!sync, credentials: "omit", redirect: "error", referrerPolicy: "no-referrer",
			signal: controller.signal,
			Microsoft_ApplicationInsights_BypassAjaxInstrumentation: true
		};
		const response = await fetch(url, options);
		// An unreadable 206 may already have accepted events. Never replay that entire batch.
		const body = response.status === 206 ? await response.text().catch(() => "") : "";
		return { status: response.status, headers: Object.fromEntries(response.headers), body };
	}
	catch
	{
		return { status: 503, headers: {}, body: "" };
	}
	finally
	{
		clearTimeout(timeout);
	}
}

function parseBatch(data: string | Uint8Array): unknown[] | null
{
	if (typeof data !== "string") return null;
	try
	{
		const batch: unknown = JSON.parse(data);
		return Array.isArray(batch) && batch.length > 0 && batch.length <= 100 && sanitize(batch) ? batch : null;
	}
	catch
	{
		return null;
	}
}

export function transport(url: string): IXHROverride
{
	return {
		async sendPOST(payload, complete, sync)
		{
			let batch = parseBatch(payload.data);
			if (!batch)
			{
				complete(400, {}, "Invalid telemetry batch");
				return false;
			}

			// The SDK's custom sender only handles 200. Own retries here, then complete once.
			for (let attempt = 0; ; attempt++)
			{
				const { status, headers, body } = await post(url, batch, sync);
				if (status === 206)
				{
					batch = partialFailures(batch, body);
				}
				else if (status >= 200 && status < 300)
				{
					complete(200, headers, "");
					return true;
				}
				else if (!transient.has(status))
				{
					complete(status, headers, "Telemetry rejected");
					return false;
				}

				const wait = retryDelay(headers["retry-after"], attempt);
				// Unload cannot rely on timers. Never shorten a long server-requested delay.
				if (!batch?.length || sync || attempt >= maxRetries || wait > maxWait)
				{
					complete(status, headers, "Telemetry delivery incomplete");
					return false;
				}
				await new Promise(resolve => setTimeout(resolve, wait));
			}
		}
	};
}
