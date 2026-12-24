using System.Diagnostics.CodeAnalysis;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Docker.DotNet;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Configurations;

namespace Umbrella.Testing.Security;

/// <summary>
/// Passes connections from ZAP's container to the site under test, which listens on this machine's loopback address, where
/// a container can't always reach it.
/// </summary>
/// <remarks>
/// <para>
/// ZAP reuses connections with some sites, and with others opens a new one for almost every request: over 14,000 in one
/// active scan. Testcontainers' port forwarding stalls or drops under that. A direct connection fails on Windows: a closed
/// connection holds on to its port for up to two minutes (<c>TIME_WAIT</c>) and there are only 16,384, so after about
/// 13,000 requests every new connection is refused, for other programs too. The relay resets both of its connections once
/// ZAP has closed its own, which frees the ports at once.
/// </para>
/// <para>
/// With Docker Engine on Linux the relay listens on the address of Docker's bridge network, which is the host's own and
/// which only containers and the host can reach. With Docker Desktop it listens on the loopback address, which Docker
/// Desktop's <c>host-gateway</c> leads to. Docker must therefore run on this machine, and its firewall must let Docker's
/// containers in. Rootless Docker and Podman usually can't reach the host this way.
/// </para>
/// </remarks>
internal sealed class ZapSiteRelay : IAsyncDisposable
{
	private readonly TcpListener _listener;
	private readonly Uri _siteAddress;
	private readonly CancellationTokenSource _stopping = new();
	private readonly Task _accepting;

	internal ZapSiteRelay(IPAddress listenAddress, string containerHostAddress, Uri siteAddress)
	{
		_siteAddress = siteAddress;
		ContainerHostAddress = containerHostAddress;

		// Port 0 takes any free port.
		_listener = new TcpListener(listenAddress, 0);
		_listener.Start();
		Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
		_accepting = AcceptAsync();
	}

	/// <summary>Gets the port the relay listens on.</summary>
	public int Port { get; }

	/// <summary>Gets what a container's host name for the site must resolve to: an address, or Docker's <c>host-gateway</c>.</summary>
	public string ContainerHostAddress { get; }

	/// <summary>Starts a relay to the site.</summary>
	/// <param name="siteAddress">The loopback address the site listens on.</param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <returns>The running relay.</returns>
	public static async Task<ZapSiteRelay> StartAsync(Uri siteAddress, CancellationToken cancellationToken)
	{
		// Only on Linux, because the same address on Windows or macOS would belong to something else.
		IPAddress? bridge = OperatingSystem.IsLinux() ? await GetBridgeAddressAsync(cancellationToken) : null;

		return bridge is null
			? new ZapSiteRelay(IPAddress.Loopback, "host-gateway", siteAddress)
			: new ZapSiteRelay(bridge, bridge.ToString(), siteAddress);
	}

	[SuppressMessage("Usage", "VSTHRD003:Avoid awaiting foreign Tasks", Justification = "The relay started the task, and cancels it before awaiting it.")]
	public async ValueTask DisposeAsync()
	{
		await _stopping.CancelAsync();
		_listener.Dispose();
		await _accepting;
		_stopping.Dispose();
	}

	// Null when the bridge isn't on this machine, as with Docker Desktop on Linux, which runs in a virtual machine.
	private static async Task<IPAddress?> GetBridgeAddressAsync(CancellationToken cancellationToken)
	{
		using DockerClient docker = TestcontainersSettings.OS.DockerEndpointAuthConfig.GetDockerClientBuilder(Guid.NewGuid()).Build();
		NetworkResponse network;

		try
		{
			network = await docker.Networks.InspectNetworkAsync("bridge", cancellationToken);
		}
		catch (DockerApiException)
		{
			// Not Docker Engine: Podman's default network has another name.
			return null;
		}

		IPAddress[] local = [.. NetworkInterface.GetAllNetworkInterfaces().SelectMany(x => x.GetIPProperties().UnicastAddresses).Select(x => x.Address)];

		return network.IPAM.Config
			.Select(x => IPAddress.TryParse(x.Gateway, out IPAddress? address) ? address : null)
			.FirstOrDefault(x => x is { AddressFamily: AddressFamily.InterNetwork } && local.Contains(x));
	}

	private async Task AcceptAsync()
	{
		var open = new HashSet<Task>();

		try
		{
			while (true)
			{
				try
				{
					Socket client = await _listener.AcceptSocketAsync(_stopping.Token);
					_ = open.RemoveWhere(x => x.IsCompleted);
					_ = open.Add(RelayAsync(client));
				}
				catch (SocketException)
				{
					// ZAP dropped the connection before it was accepted.
				}
			}
		}
		catch (OperationCanceledException)
		{
			// The relay is being disposed of.
		}

		await Task.WhenAll(open);
	}

	[SuppressMessage("Reliability", "CA2025:Do not pass IDisposable instances into unawaited tasks", Justification = "Both copies are cancelled and awaited before the sockets are disposed.")]
	private async Task RelayAsync(Socket accepted)
	{
		using Socket client = accepted;
		using var site = new Socket(SocketType.Stream, ProtocolType.Tcp);
		using var closing = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);

		try
		{
			client.NoDelay = true;
			site.NoDelay = true;

			// Closing with no linger time resets the connection. A shutdown still ends it normally.
			client.LingerState = new LingerOption(enable: true, seconds: 0);
			site.LingerState = new LingerOption(enable: true, seconds: 0);

			await site.ConnectAsync(_siteAddress.DnsSafeHost, _siteAddress.Port, closing.Token);

			Task requests = CopyAsync(client, site, closing.Token);
			Task responses = CopyAsync(site, client, closing.Token);
			_ = await Task.WhenAny(requests, responses);

			// When the site closes first, ZAP is told, and has the rest of the response before it closes its side.
			if (responses.IsCompletedSuccessfully && !requests.IsCompleted)
			{
				client.Shutdown(SocketShutdown.Send);
				_ = await Task.WhenAny(requests);
			}

			await closing.CancelAsync();
			await Task.WhenAll(requests, responses);
		}
		catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException)
		{
			// ZAP or the site dropped the connection. ZAP counts the request as failed if it was still waiting, and too many
			// of those fail the scan.
		}
	}

	private static async Task CopyAsync(Socket source, Socket destination, CancellationToken cancellationToken)
	{
		await using var from = new NetworkStream(source);
		await using var to = new NetworkStream(destination);
		await from.CopyToAsync(to, cancellationToken);
	}
}