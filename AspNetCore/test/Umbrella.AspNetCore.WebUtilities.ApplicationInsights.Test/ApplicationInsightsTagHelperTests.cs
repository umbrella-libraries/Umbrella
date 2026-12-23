using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Razor.TagHelpers;
using Umbrella.ApplicationInsights.Browser;

namespace Umbrella.AspNetCore.WebUtilities.ApplicationInsights.Test;

public sealed class ApplicationInsightsTagHelperTests
{
	[Fact]
	public void RendersNonceProtectedCaptureBeforeTheAsyncSdk()
	{
		var http = new DefaultHttpContext();
		http.Request.PathBase = "/portal";
		var helper = new ApplicationInsightsTagHelper { ViewContext = new ViewContext { HttpContext = http } };
		var attributes = new TagHelperAttributeList { { "nonce", "test-nonce" } };
		var context = new TagHelperContext(attributes, new Dictionary<object, object>(), "test");
		var output = new TagHelperOutput("umbrella-application-insights", attributes,
			(_, _) => Task.FromResult<TagHelperContent>(new DefaultTagHelperContent()));

		helper.Process(context, output);

		string early = output.PreElement.GetContent();
		Assert.Contains("umbrellaInsightsEarly", BrowserAssets.EarlyScript, StringComparison.Ordinal);
		Assert.DoesNotContain("</script", BrowserAssets.EarlyScript, StringComparison.OrdinalIgnoreCase);
		Assert.Equal($"<script nonce=\"test-nonce\">{BrowserAssets.EarlyScript}</script>", early);
		Assert.Equal("test-nonce", output.Attributes["nonce"].Value);
		Assert.Equal("/portal/" + BrowserAssets.Script, output.Attributes["src"].Value);
		Assert.True(output.Attributes.ContainsName("async"));
	}
}
