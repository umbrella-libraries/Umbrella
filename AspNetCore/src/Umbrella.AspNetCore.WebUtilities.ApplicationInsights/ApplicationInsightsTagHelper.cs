using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Razor.TagHelpers;
using Umbrella.ApplicationInsights.Browser;

namespace Umbrella.AspNetCore.WebUtilities.ApplicationInsights;

/// <summary>Renders early capture and the application-relative SDK script in an MVC or Razor Pages layout.</summary>
[HtmlTargetElement("umbrella-application-insights")]
public sealed class ApplicationInsightsTagHelper : TagHelper
{
	/// <summary>The host view.</summary>
	[ViewContext, HtmlAttributeNotBound]
	public ViewContext ViewContext { get; set; } = null!;

	/// <summary>An optional custom route or absolute HTTPS relay URL.</summary>
	public string? RelayUrl { get; set; }

	/// <inheritdoc />
	public override void Process(TagHelperContext context, TagHelperOutput output)
	{
		ArgumentNullException.ThrowIfNull(output);
		string root = ViewContext.HttpContext.Request.PathBase + "/";
		var early = new TagBuilder("script");
		if (output.Attributes.TryGetAttribute("nonce", out TagHelperAttribute? nonce))
			early.Attributes["nonce"] = nonce.Value?.ToString();
		_ = early.InnerHtml.AppendHtml(BrowserAssets.EarlyScript);
		_ = output.PreElement.AppendHtml(early);

		output.TagName = "script";
		output.TagMode = TagMode.StartTagAndEndTag;
		output.Attributes.SetAttribute("src", root + BrowserAssets.Script);
		output.Attributes.SetAttribute("async", "async");
		output.Attributes.SetAttribute("data-relay", RelayUrl ?? root + BrowserAssets.RelayPath);
	}
}
