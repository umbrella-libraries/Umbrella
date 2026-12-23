using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Umbrella.AspNetCore.WebUtilities.ApplicationInsights;

internal static partial class EnvelopeFilter
{
	[GeneratedRegex(@"[?#]|%(?:25)*(?:3f|23)|\b(?:code|token|password|access_token|id_token|refresh_token)=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	private static partial Regex SensitiveSuffix();

	internal static string? Filter(byte[] body, string key, int maxEvents)
	{
		if (JsonNode.Parse(body, documentOptions: new JsonDocumentOptions { MaxDepth = 24 }) is not JsonArray { Count: > 0 } events ||
			events.Count > maxEvents)
		{
			return null;
		}

		foreach (JsonNode? item in events)
		{
			if (item is not JsonObject envelope || envelope["data"] is not JsonObject data ||
				data["baseData"] is not JsonObject details || data["baseType"]?.GetValue<string>() is not string type ||
				envelope["time"]?.GetValue<DateTimeOffset>() is null)
			{
				return null;
			}

			string? kind = type switch
			{
				"PageviewData" when HasText(details["url"]) => "Pageview",
				"PageviewPerformanceData" when HasText(details["url"]) => "PageviewPerformance",
				"ExceptionData" when details["exceptions"] is JsonArray { Count: > 0 } errors &&
					errors.All(e => e is JsonObject error && HasText(error["message"])) => "Exception",
				"MessageData" when HasText(details["message"]) => "Message",
				"EventData" when HasText(details["name"]) => "Event",
				"RemoteDependencyData" when HasText(details["name"]) => "RemoteDependency",
				"MetricData" when details["metrics"] is JsonArray { Count: > 0 } => "Metric",
				_ => null
			};
			if (kind is null)
				return null;

			envelope["iKey"] = key;
			envelope["name"] = $"Microsoft.ApplicationInsights.{key.Replace("-", "", StringComparison.Ordinal)}.{kind}";
			if (!Clean(envelope, "envelope"))
				return null;
		}

		return events.ToJsonString();
	}

	private static bool HasText(JsonNode? value) => !string.IsNullOrWhiteSpace(value?.GetValue<string>());

	private static bool Clean(JsonObject obj, string scope)
	{
		foreach ((string field, JsonNode? value) in obj.ToArray())
		{
			bool allowed = scope switch
			{
				"envelope" => field is "name" or "time" or "iKey" or "ver" or "sampleRate" or "tags" or "data",
				"tags" => field is "ai.operation.id" or "ai.operation.parentId" or "ai.operation.name" or "ai.session.id"
					or "ai.user.authUserId" or "ai.user.id" or "ai.device.type" or "ai.device.id" or "ai.internal.sdkVersion",
				"data" => field is "baseType" or "baseData",
				"baseData" => field is "ver" or "id" or "name" or "url" or "duration" or "properties" or "measurements"
					or "message" or "severityLevel" or "exceptions" or "problemId" or "metrics" or "resultCode" or "success"
					or "type" or "target" or "data" or "perfTotal" or "networkConnect" or "sentRequest" or "receivedResponse" or "domProcessing",
				"properties" => field is "category" or "refUri" or "uri" or "url" or "typeName" or "errorSrc" or "duration",
				"measurements" => field is "duration" or "total" or "networkConnect" or "sentRequest" or "receivedResponse" or "domProcessing",
				"exceptions" => field is "id" or "outerId" or "typeName" or "message" or "hasFullStack" or "stack" or "parsedStack",
				"parsedStack" => field is "level" or "method" or "assembly" or "fileName" or "line",
				"metrics" => field is "name" or "kind" or "value" or "count" or "min" or "max" or "stdDev",
				_ => false
			};
			if (!allowed)
			{
				_ = obj.Remove(field);
				continue;
			}

			if (value is JsonObject child)
			{
				if (field is not ("tags" or "data" or "baseData" or "properties" or "measurements") || !Clean(child, field))
					return false;
			}
			else if (value is JsonArray array)
			{
				if (field is not ("exceptions" or "parsedStack" or "metrics") ||
					array.Any(entry => entry is not JsonObject element || !Clean(element, field)))
				{
					return false;
				}
			}
			else if (value is JsonValue scalar && scalar.TryGetValue(out string? text))
			{
				Match match = SensitiveSuffix().Match(text);
				if (match.Success)
					obj[field] = text[..match.Index];
			}
		}

		return true;
	}
}
