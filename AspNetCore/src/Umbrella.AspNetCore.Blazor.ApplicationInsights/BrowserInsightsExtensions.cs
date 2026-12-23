using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Umbrella.AspNetCore.Blazor.ApplicationInsights;

/// <summary>Blazor integration for the packaged browser SDK.</summary>
public static class BrowserInsightsExtensions
{
	/// <summary>Register on both hosts. Pass an opaque ID selector to opt into authentication state tracking.</summary>
	public static IServiceCollection AddUmbrellaBrowserInsights(this IServiceCollection services,
		Func<ClaimsPrincipal, string?>? userId = null, LogLevel minimumLevel = LogLevel.Warning)
	{
		ArgumentNullException.ThrowIfNull(services);
		services.TryAddSingleton(new BrowserSettings(userId, minimumLevel));
		services.TryAddScoped<BrowserSession>();
		return services;
	}
}

internal sealed record BrowserSettings(Func<ClaimsPrincipal, string?>? UserId, LogLevel MinimumLevel);
