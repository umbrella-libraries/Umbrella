using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace Umbrella.Testing.Security.Test;

public sealed class ZapSiteRelayTests
{
	[Fact]
	public async Task RequestsAndResponsesArePassedOn()
	{
		using var site = new Site(async stream =>
		{
			byte[] request = new byte[4];
			await stream.ReadExactlyAsync(request, TestContext.Current.CancellationToken);
			await stream.WriteAsync(Encoding.UTF8.GetBytes($"{Encoding.UTF8.GetString(request)} pong"), TestContext.Current.CancellationToken);
			_ = await stream.ReadAsync(request, TestContext.Current.CancellationToken);
		});
		await using var relay = new ZapSiteRelay(IPAddress.Loopback, "host-gateway", site.Address);
		using TcpClient client = await ConnectAsync(relay);

		await client.GetStream().WriteAsync("ping"u8.ToArray(), TestContext.Current.CancellationToken);
		byte[] response = new byte[9];
		await client.GetStream().ReadExactlyAsync(response, TestContext.Current.CancellationToken);

		Assert.Equal("ping pong", Encoding.UTF8.GetString(response));
	}

	[Fact]
	public async Task WholeResponseArrivesWhenTheSiteClosesFirst()
	{
		using var site = new Site(async stream => await stream.WriteAsync(new byte[5_000_000], TestContext.Current.CancellationToken));
		await using var relay = new ZapSiteRelay(IPAddress.Loopback, "host-gateway", site.Address);
		using TcpClient client = await ConnectAsync(relay);

		using var response = new MemoryStream();
		await client.GetStream().CopyToAsync(response, TestContext.Current.CancellationToken);

		Assert.Equal(5_000_000, response.Length);
	}

	// A closed connection normally holds its port for a minute or more, and Windows runs out during an active scan.
	[Fact]
	public async Task ClosedConnectionsFreeTheirPortsAtOnce()
	{
		using var site = new Site(async stream =>
		{
			await stream.WriteAsync("ok"u8.ToArray(), TestContext.Current.CancellationToken);
			_ = await stream.ReadAsync(new byte[1], TestContext.Current.CancellationToken);
		});
		await using (var relay = new ZapSiteRelay(IPAddress.Loopback, "host-gateway", site.Address))
		{
			for (int i = 0; i < 50; i++)
			{
				using TcpClient client = await ConnectAsync(relay);
				await client.GetStream().ReadExactlyAsync(new byte[2], TestContext.Current.CancellationToken);
			}
		}

		Assert.Equal(50, site.Connections);
		Assert.DoesNotContain(IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections(), x => x.State is TcpState.TimeWait && (x.LocalEndPoint.Port == site.Address.Port || x.RemoteEndPoint.Port == site.Address.Port));
	}

	[Fact]
	public async Task ConnectionIsResetWhenTheSiteHasStopped()
	{
		var site = new Site(_ => Task.CompletedTask);
		await using var relay = new ZapSiteRelay(IPAddress.Loopback, "host-gateway", site.Address);
		site.Dispose();
		using TcpClient client = await ConnectAsync(relay);

		_ = await Assert.ThrowsAsync<IOException>(async () => await client.GetStream().ReadExactlyAsync(new byte[1], TestContext.Current.CancellationToken));
	}

	private static async Task<TcpClient> ConnectAsync(ZapSiteRelay relay)
	{
		var client = new TcpClient();
		await client.ConnectAsync(IPAddress.Loopback, relay.Port, TestContext.Current.CancellationToken);

		return client;
	}

	private sealed class Site : IDisposable
	{
		private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
		private readonly Func<NetworkStream, Task> _answer;
		private int _connections;

		public Site(Func<NetworkStream, Task> answer)
		{
			_answer = answer;
			_listener.Start();
			Address = new Uri($"http://{_listener.LocalEndpoint}/");
			_ = AcceptAsync();
		}

		public Uri Address { get; }

		public int Connections => _connections;

		public void Dispose() => _listener.Dispose();

		private async Task AcceptAsync()
		{
			while (true)
				_ = AnswerAsync(await _listener.AcceptTcpClientAsync(TestContext.Current.CancellationToken));
		}

		private async Task AnswerAsync(TcpClient client)
		{
			using TcpClient connection = client;
			_ = Interlocked.Increment(ref _connections);
			await _answer(connection.GetStream());
		}
	}
}