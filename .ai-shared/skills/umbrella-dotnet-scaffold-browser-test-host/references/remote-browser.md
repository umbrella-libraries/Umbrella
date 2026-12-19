# Remote browser in Playwright's container image

Put this in the browser test project's shared folder, for example `Shared\RemoteBrowser.cs`, and connect the `PageTest` base to it (SKILL.md Step 3). The tests keep running on the host; only the browser runs in the container, so screenshots are rendered by the same browser build, fonts and font rendering on every machine, and a baseline approved from one machine matches on every other.

```csharp
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Playwright;

/// <summary>
/// Runs the tests' browser in Playwright's Linux container image, on every machine, so pages render the same wherever
/// the tests run.
/// </summary>
/// <remarks>
/// <para>
/// A screenshot depends on the browser build, the fonts and the font rendering libraries of the machine the browser runs
/// on. The tests run on the host and connect to a Playwright browser server in the pinned image below, so the visual
/// baselines are rendered by that image wherever the tests run, and can be reviewed and approved locally.
/// </para>
/// <para>
/// The connection exposes the host's loopback network to the browser (<c>exposeNetwork: &lt;loopback&gt;</c>), so the
/// browser reaches the Kestrel-hosted site on <c>127.0.0.1</c> (and any <c>*.localhost</c> host name) through the
/// connection, at the same addresses a local browser would use.
/// </para>
/// <para>
/// The server's Playwright version must match the client's. When Microsoft.Playwright is upgraded, update
/// <see cref="PlaywrightVersion"/> and <see cref="Image"/> (tag and digest) with it, run the browser tests and review
/// every visual baseline that changes.
/// </para>
/// </remarks>
internal static class RemoteBrowser
{
	/// <summary>The version of Microsoft.Playwright the tests are built with, and so of the browser server.</summary>
	internal const string PlaywrightVersion = "1.64.1";

	/// <summary>Playwright's Ubuntu image for <see cref="PlaywrightVersion"/>, pinned by digest.</summary>
	internal const string Image = "mcr.microsoft.com/playwright:v1.64.1-noble@sha256:<digest>";

	private const ushort ServerPort = 3000;

	private static readonly Lock _lock = new();
	private static Task<IContainer>? _server;

	/// <summary>Gets the WebSocket address of the browser server, starting its container on first use.</summary>
	public static async Task<string> GetEndpointAsync()
	{
		Task<IContainer> starting;

		lock (_lock)
			starting = _server ??= StartAsync();

		IContainer server = await starting;

		return $"ws://{server.Hostname}:{server.GetMappedPublicPort(ServerPort)}/";
	}

	private static async Task<IContainer> StartAsync()
	{
		string? clientVersion = typeof(IPlaywright).Assembly.GetName().Version?.ToString(3);

		if (clientVersion != PlaywrightVersion)
			throw new InvalidOperationException($"The tests use Microsoft.Playwright {clientVersion}, but the browser server is Playwright {PlaywrightVersion}. Update RemoteBrowser.PlaywrightVersion and RemoteBrowser.Image to match the package.");

		IContainer server = new ContainerBuilder(Image)
			.WithName($"browser-test-{Guid.NewGuid():N}")
			.WithCreateParameterModifier(parameters => parameters.User = "pwuser")
			.WithWorkingDirectory("/home/pwuser")
			.WithPortBinding(ServerPort, assignRandomHostPort: true)
			.WithCommand("/bin/sh", "-c", $"npx -y playwright-core@{PlaywrightVersion} run-server --port {ServerPort} --host 0.0.0.0")
			.WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Listening on"))
			.Build();

		await server.StartAsync();

		return server;
	}
}
```

And in the `PageTest` base:

```csharp
/// <summary>Connects to the browser in Playwright's Linux container rather than launching one on the host.</summary>
public override async Task<(string, BrowserTypeConnectOptions?)?> ConnectOptionsAsync()
	=> (await RemoteBrowser.GetEndpointAsync(), new BrowserTypeConnectOptions { ExposeNetwork = "<loopback>" });
```

Notes:

- Pin the image by digest as well as tag. Find the digest after pulling the tag: `docker image inspect --format '{{index .RepoDigests 0}}' mcr.microsoft.com/playwright:v<version>-noble`. A tag can be rebuilt with different system packages, which would change every screenshot without any change in the repo.
- Use the image whose version matches the `Microsoft.Playwright` package the tests resolve (`Microsoft.Playwright.Xunit.v3` brings it in). The client refuses a server of another version, and the start-up check above says so before any test runs.
- Reference `Testcontainers` directly in the browser test project; the integration test packages usually bring it in only transitively.
- The container starts on first use and is removed by Testcontainers' resource reaper when the test process ends, so no assembly fixture or constructor parameter is needed. It needs Docker with Linux containers, which the host's database containers need already.
- The image is large (several GB, with every Playwright browser). The first run pulls it; later runs reuse it. `npx` fetches `playwright-core` from the npm registry when the container starts, so the machine needs to reach it (or a mirror configured for npm).
- `exposeNetwork: <loopback>` sends the browser's requests for `localhost`, `*.localhost`, `127.0.0.1` and `[::1]` to the host through the connection. Keep Kestrel on `127.0.0.1`; don't bind it to every interface or open the port to the container. Routes in the `PageTest` base still run in the test process, so aborted off-host requests never leave the host, and fulfilled ones are served from it.
- Uploads (`SetInputFilesAsync`), downloads (`SaveAsAsync`), traces and screenshots all work over the connection; files are copied between the host and the container.
- Remove the host browser install (`playwright.ps1 install chromium`) from the test README: nothing launches a browser on the host.
- The image has Chromium, WebKit and Firefox, and the server serves whichever the client asks for, so `BROWSER=webkit` or `BROWSER=firefox` needs no other change.
