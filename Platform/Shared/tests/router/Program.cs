using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WonOS.Shared.Routing;

// Checks of the front door (Shared.Router.*.cs) against fake instances: small servers on loopback that answer with what they
// were sent, one of them a real HttpListener like the GUI's link. Nothing leaves this computer; nothing here touches %AppData%
// (the registry gets a folder of its own under the system's temp folder).
//   dotnet run --project Platform\Shared\tests\router\Router.Tests.csproj     (build a COPY of the tree, never in place)

var failed = 0;
void Check(bool ok, string what) {
	Console.WriteLine((ok ? "  ok   " : "  FAIL ") + what);

	if (!ok) {
		failed++;
	}
}

var folder = Path.Combine(Path.GetTempPath(), "wonos-router-test-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(folder);

try {
	await RunAsync();
}
finally {
	try {
		Directory.Delete(folder, true);
	}
	catch (IOException) {
	}
}

Console.WriteLine(failed == 0 ? "ALL OK" : $"{failed} FAILED");
return failed == 0 ? 0 : 1;

async Task RunAsync() {
	// ---------------------------------------------------------------------------------------------------------------
	Console.WriteLine("== names and the registry ==");
	Check(RouterNames.IsValid("main") && RouterNames.IsValid("work-2") && RouterNames.IsValid("a.b_c"), "usual names are valid");
	Check(!RouterNames.IsValid("") && !RouterNames.IsValid("-x") && !RouterNames.IsValid("a b") && !RouterNames.IsValid("a/b") && !RouterNames.IsValid(new string('x', 41)) && !RouterNames.IsValid("a\r\nb"), "empty, leading dash, spaces, slashes, 41 letters, line breaks are not");

	// A process table of our own, so liveness is under test control.
	var alive = new Dictionary<int, DateTime> { [Environment.ProcessId] = DateTime.UtcNow.AddHours(-1) };
	var registry = new InstanceRegistry(Path.Combine(folder, "reg"), id => alive.TryGetValue(id, out var started) ? started : null);

	using (var first = registry.Claim("main")) {
		Check(first.Name == "main", "the first claim gets the wanted name");

		// Another process wants the same name: it must get a suffix. (Faked: the file is written for pid 4242.)
		alive[4242] = DateTime.UtcNow.AddHours(-1);
		var other = new InstanceEntry("main", "gui", 0, 4242, DateTime.UtcNow);
		File.WriteAllText(Path.Combine(registry.Folder, "main.gui.json"), JsonSerializer.Serialize(other, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
		using var second = registry.Claim("main");
		Check(second.Name == "main-2", $"a name held by a running process gets a suffix (got {second.Name})");

		alive.Remove(4242);
		using var third = registry.Claim("main");
		Check(third.Name == "main", "a name whose process is gone is free again");
	}

	Check(registry.Live("gui").Count == 0, "disposing the leases frees the names");

	using (var held = registry.TryRegister("work", "page", 5001)) {
		alive[4343] = DateTime.UtcNow.AddHours(-1);
		File.WriteAllText(Path.Combine(registry.Folder, "work.page.json"), JsonSerializer.Serialize(new InstanceEntry("work", "page", 5002, 4343, DateTime.UtcNow), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
		Check(registry.TryRegister("work", "page", 5003) is null, "an exclusive registration is refused while another process holds the name");
		Check(registry.Live("page").Single().Port == 5002, "the holder's entry is the one kept");
		alive.Remove(4343);
		Check(registry.Live("page").Count == 0 && !File.Exists(Path.Combine(registry.Folder, "work.page.json")), "an entry whose process is gone is dropped and its file deleted");
		_ = held;
	}

	// A pid the system reused: the process started after the entry was written.
	alive[4444] = DateTime.UtcNow.AddMinutes(5);
	File.WriteAllText(Path.Combine(registry.Folder, "old.page.json"), JsonSerializer.Serialize(new InstanceEntry("old", "page", 5009, 4444, DateTime.UtcNow), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
	Check(registry.Live("page").Count == 0, "an id the system gave to a newer process does not count as running");

	// ---------------------------------------------------------------------------------------------------------------
	Console.WriteLine("== routing ==");
	var live = new InstanceRegistry(Path.Combine(folder, "live"));
	await using var alpha = new FakeInstance("alpha");
	await using var beta = new FakeInstance("beta");

	var options = new RouteOptions { Service = "link", AllowedHosts = ["127.0.0.1:47610", "localhost:47610"], HeadTimeout = TimeSpan.FromMilliseconds(600), IdleTimeout = TimeSpan.FromSeconds(30) };
	using var proxy = new ReverseProxy(live, options);
	Check(proxy.Start(0, out var problem), $"the proxy listens on a free port ({problem})");

	Check((await Send(proxy.Port, "GET /v1/ping HTTP/1.1\r\nHost: 127.0.0.1:47610\r\n\r\n")).Status == 503, "no instance at all: 503");

	using var leaseAlpha = live.TryRegister("alpha", "link", alpha.Port)!;
	var single = await Send(proxy.Port, "GET /v1/ping HTTP/1.1\r\nHost: 127.0.0.1:47610\r\n\r\n");
	Check(single.Status == 200 && single.Header("x-upstream") == "alpha", "one instance and no header: that one answers");

	using var leaseBeta = live.TryRegister("beta", "link", beta.Port)!;
	var none = await Send(proxy.Port, "GET /v1/ping HTTP/1.1\r\nHost: 127.0.0.1:47610\r\n\r\n");
	Check(none.Status == 409 && none.Body.Contains("alpha") && none.Body.Contains("beta"), "two instances and no header: 409 that names them");

	var toBeta = await Send(proxy.Port, "GET /v1/ping?x=1 HTTP/1.1\r\nHost: 127.0.0.1:47610\r\nX-WonOS-Instance: beta\r\nAuthorization: Bearer abc\r\nX-Other: kept\r\n\r\n");
	Check(toBeta.Status == 200 && toBeta.Header("x-upstream") == "beta", "the header picks beta");
	Check(toBeta.Body.Contains("GET /v1/ping?x=1 HTTP/1.1"), "the request line goes through unchanged");
	Check(toBeta.Body.Contains($"Host: 127.0.0.1:{beta.Port}"), "Host is rewritten to the instance's own address");
	Check(!toBeta.Body.Contains("X-WonOS-Instance", StringComparison.OrdinalIgnoreCase), "the instance header is not passed on");
	Check(toBeta.Body.Contains("Authorization: Bearer abc") && toBeta.Body.Contains("X-Other: kept"), "the other headers are passed on");
	Check(toBeta.Body.Contains("Connection: close"), "the request goes on with Connection: close");

	var upper = await Send(proxy.Port, "GET / HTTP/1.1\r\nhost: localhost:47610\r\nx-wonos-instance: ALPHA\r\n\r\n");
	Check(upper.Status == 200 && upper.Header("x-upstream") == "alpha", "header name and instance name are matched without regard to case, and localhost is allowed");

	var missing = await Send(proxy.Port, "GET / HTTP/1.1\r\nHost: 127.0.0.1:47610\r\nX-WonOS-Instance: gamma\r\n\r\n");
	Check(missing.Status == 404 && missing.Body.Contains("alpha"), "an unknown instance: 404 with the names that exist");

	var badHost = await Send(proxy.Port, "GET / HTTP/1.1\r\nHost: evil.example:47610\r\nX-WonOS-Instance: alpha\r\n\r\n");
	Check(badHost.Status == 403, "a Host that is not the front's address: 403");
	Check((await Send(proxy.Port, "GET / HTTP/1.0\r\n\r\n")).Status == 403, "no Host at all: 403");

	Check((await Send(proxy.Port, "GET / HTTP/1.1\r\nHost: 127.0.0.1:47610\r\nX-WonOS-Instance: alpha\r\nX-WonOS-Instance: beta\r\n\r\n")).Status == 400, "two instance headers: 400");
	Check((await Send(proxy.Port, "GET / HTTP/1.1\r\nHost: 127.0.0.1:47610\r\nX-WonOS-Instance: a b\r\n\r\n")).Status == 400, "a bad instance name: 400");
	Check((await Send(proxy.Port, "GET / HTTP/1.1\r\nHost: 127.0.0.1:47610\r\nHost: 127.0.0.1:47610\r\n\r\n")).Status == 400, "two Host headers: 400");
	Check((await Send(proxy.Port, "POST / HTTP/1.1\r\nHost: 127.0.0.1:47610\r\nContent-Length: 3\r\nTransfer-Encoding: chunked\r\n\r\nabc")).Status == 400, "Transfer-Encoding with Content-Length: 400");
	Check((await Send(proxy.Port, "GET / HTTP/1.1\r\nHost: 127.0.0.1:47610\r\n folded: yes\r\n\r\n")).Status == 400, "a folded header: 400");
	Check((await Send(proxy.Port, "GET / HTTP/1.1\r\nHost: 127.0.0.1:47610\nX-A: b\r\n\r\n")).Status == 400, "a bare line feed: 400");
	Check((await Send(proxy.Port, "nonsense\r\n\r\n")).Status == 400, "not a request line: 400");
	Check((await Send(proxy.Port, "GET / HTTP/1.1\r\nHost: 127.0.0.1:47610\r\nX-Big: " + new string('x', 20000) + "\r\n\r\n")).Status == 431, "a head over 16 KB: 431");
	Check((await Send(proxy.Port, "GET / HTTP/1.1\r\nHost: 127.0.0.1:47610\r\n", waitForReply: true)).Status == 408, "a head that never ends: 408");

	// A body, byte for byte, both ways.
	var payload = RandomNumberGenerator.GetBytes(300 * 1024);
	var posted = await Send(proxy.Port, "POST /echo HTTP/1.1\r\nHost: 127.0.0.1:47610\r\nX-WonOS-Instance: alpha\r\nContent-Length: " + payload.Length + "\r\n\r\n", body: payload);
	Check(posted.Status == 200 && posted.Header("x-body-sha") == Convert.ToHexString(SHA256.HashData(payload)), "a 300 KB body arrives unchanged");
	Check(posted.BodyBytes.Length == 4096 || posted.BodyBytes.Length > 0, "and the answer comes back");

	// A big answer, streamed back.
	var big = await Send(proxy.Port, "GET /big HTTP/1.1\r\nHost: 127.0.0.1:47610\r\nX-WonOS-Instance: beta\r\n\r\n");
	Check(big.Status == 200 && big.BodyBytes.Length == 2_000_000 && Convert.ToHexString(SHA256.HashData(big.BodyBytes)) == big.Header("x-body-sha"), "a 2 MB answer comes back unchanged");

	// An instance that is registered but not listening.
	using (var dead = live.TryRegister("ghost", "link", FreePort())) {
		var ghost = await Send(proxy.Port, "GET / HTTP/1.1\r\nHost: 127.0.0.1:47610\r\nX-WonOS-Instance: ghost\r\n\r\n");
		Check(ghost.Status == 502 && ghost.Body.Contains("ghost"), "an instance that does not answer: 502");
		_ = dead;
	}

	// Several at the same time.
	var many = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Send(proxy.Port, $"GET /n{i} HTTP/1.1\r\nHost: 127.0.0.1:47610\r\nX-WonOS-Instance: {(i % 2 == 0 ? "alpha" : "beta")}\r\n\r\n")));
	Check(many.Select((reply, i) => reply.Header("x-upstream") == (i % 2 == 0 ? "alpha" : "beta")).All(ok => ok), "40 requests at once, each to the instance it named");
	Check(proxy.Forwarded >= 40, $"the proxy counts what it passed on ({proxy.Forwarded})");

	// Upgrade: the connection stays as it is and is piped both ways.
	using (var tcp = new TcpClient()) {
		await tcp.ConnectAsync(IPAddress.Loopback, proxy.Port);
		var stream = tcp.GetStream();
		await stream.WriteAsync(Encoding.ASCII.GetBytes("GET /ws HTTP/1.1\r\nHost: 127.0.0.1:47610\r\nX-WonOS-Instance: alpha\r\nConnection: Upgrade\r\nUpgrade: echo\r\n\r\n"));
		var seen = await ReadUntilAsync(stream, "\r\n\r\n");
		Check(seen.StartsWith("HTTP/1.1 101"), "an Upgrade request is answered by the instance (101)");
		await stream.WriteAsync(Encoding.ASCII.GetBytes("ping"));
		var echoed = new byte[4];
		var got = 0;

		while (got < 4) {
			var read = await stream.ReadAsync(echoed.AsMemory(got));

			if (read == 0) {
				break;
			}

			got += read;
		}

		Check(Encoding.ASCII.GetString(echoed, 0, got) == "ping", "and bytes then go both ways on the same connection");
	}

	// ---------------------------------------------------------------------------------------------------------------
	Console.WriteLine("== a real HttpListener behind it (like the GUI's link) ==");
	var linkPort = FreePort();
	using var linkListener = new HttpListener();
	linkListener.Prefixes.Add($"http://127.0.0.1:{linkPort}/");
	linkListener.Start();

	_ = Task.Run(async () => {
		while (linkListener.IsListening) {
			try {
				var context = await linkListener.GetContextAsync();
				var ok = context.Request.Headers["Host"] == $"127.0.0.1:{linkPort}" && context.Request.Headers["Origin"] is null && context.Request.Headers["X-WonOS-Instance"] is null;
				var bytes = Encoding.UTF8.GetBytes(ok ? "{\"app\":\"WonOS\"}" : "{\"error\":\"refused\"}");
				context.Response.StatusCode = ok ? 200 : 403;
				context.Response.ContentLength64 = bytes.Length;
				await context.Response.OutputStream.WriteAsync(bytes);
				context.Response.Close();
			}
			catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException) {
				return;
			}
		}
	});

	using var leaseLink = live.TryRegister("real", "link", linkPort)!;
	var viaProxy = await Send(proxy.Port, "GET /v1/ping HTTP/1.1\r\nHost: 127.0.0.1:47610\r\nX-WonOS-Instance: real\r\nAuthorization: Bearer k\r\n\r\n");
	Check(viaProxy.Status == 200 && viaProxy.Body.Contains("WonOS"), $"an HttpListener server accepts the forwarded request and its rewritten Host (status {viaProxy.Status})");
	linkListener.Stop();

	// ---------------------------------------------------------------------------------------------------------------
	Console.WriteLine("== the front door changes hands ==");
	var doorPort = FreePort();
	var doorOptions = new RouteOptions { Service = "link", AllowedHosts = [$"127.0.0.1:{doorPort}"] };
	var doorRegistry = new InstanceRegistry(Path.Combine(folder, "door"));
	using var leaseDoor = doorRegistry.TryRegister("alpha", "link", alpha.Port)!;
	var doorA = new FrontDoor(doorRegistry, doorOptions, doorPort, TimeSpan.FromMilliseconds(100));
	var doorB = new FrontDoor(doorRegistry, doorOptions, doorPort, TimeSpan.FromMilliseconds(100));
	doorA.Start();
	doorB.Start();
	Check(doorA.Holding && !doorB.Holding, "the first door holds the port, the second does not");
	Check(doorB.LastProblem is not null, $"and the second says why ({doorB.LastProblem})");
	Check((await Send(doorPort, $"GET / HTTP/1.1\r\nHost: 127.0.0.1:{doorPort}\r\n\r\n")).Header("x-upstream") == "alpha", "requests are forwarded by whoever holds it");
	doorA.Dispose();

	for (var wait = 0; wait < 40 && !doorB.Holding; wait++) {
		await Task.Delay(100);
	}

	Check(doorB.Holding, "when the holder is gone the other takes the port over");
	Check((await Send(doorPort, $"GET / HTTP/1.1\r\nHost: 127.0.0.1:{doorPort}\r\n\r\n")).Header("x-upstream") == "alpha", "and forwards as before");
	doorB.Dispose();
}

// ---------------------------------------------------------------------------------------------------------------------
// helpers

static int FreePort() {
	var probe = new TcpListener(IPAddress.Loopback, 0);
	probe.Start();
	var port = ((IPEndPoint)probe.LocalEndpoint).Port;
	probe.Stop();
	return port;
}

static async Task<string> ReadUntilAsync(NetworkStream stream, string marker) {
	var all = new StringBuilder();
	var buffer = new byte[4096];
	using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));

	while (!all.ToString().Contains(marker)) {
		var read = await stream.ReadAsync(buffer, limit.Token);

		if (read == 0) {
			break;
		}

		all.Append(Encoding.Latin1.GetString(buffer, 0, read));
	}

	return all.ToString();
}

// One request, one reply (the proxy closes after it).
static async Task<Reply> Send(int port, string head, byte[]? body = null, bool waitForReply = false) {
	using var tcp = new TcpClient();
	await tcp.ConnectAsync(IPAddress.Loopback, port);
	var stream = tcp.GetStream();
	await stream.WriteAsync(Encoding.Latin1.GetBytes(head));

	if (body is not null) {
		await stream.WriteAsync(body);
	}

	using var all = new MemoryStream();
	var buffer = new byte[64 * 1024];
	using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));

	try {
		while (true) {
			var read = await stream.ReadAsync(buffer, limit.Token);

			if (read == 0) {
				break;
			}

			all.Write(buffer, 0, read);
		}
	}
	catch (Exception exception) when (exception is IOException or OperationCanceledException) {
	}

	return Reply.From(all.ToArray());
}

sealed record Reply(int Status, Dictionary<string, string> Headers, byte[] BodyBytes) {
	public string Body => Encoding.UTF8.GetString(BodyBytes);

	public string? Header(string name) => Headers.TryGetValue(name.ToLowerInvariant(), out var value) ? value : null;

	public static Reply From(byte[] raw) {
		var end = raw.AsSpan().IndexOf("\r\n\r\n"u8);

		if (end < 0) {
			return new Reply(0, [], raw);
		}

		var lines = Encoding.Latin1.GetString(raw, 0, end).Split("\r\n");
		var status = int.Parse(lines[0].Split(' ')[1]);
		var headers = lines.Skip(1).Select(line => line.Split(':', 2)).Where(parts => parts.Length == 2).GroupBy(parts => parts[0].ToLowerInvariant()).ToDictionary(group => group.Key, group => group.First()[1].Trim());
		return new Reply(status, headers, raw[(end + 4)..]);
	}
}

// A fake instance: a TcpListener that reads one request head (and its body by Content-Length) and answers with the head it saw.
sealed class FakeInstance : IAsyncDisposable {
	private readonly TcpListener listener = new(IPAddress.Loopback, 0);
	private readonly string name;
	private readonly CancellationTokenSource stop = new();

	public FakeInstance(string name) {
		this.name = name;
		listener.Start();
		Port = ((IPEndPoint)listener.LocalEndpoint).Port;
		_ = Task.Run(AcceptAsync);
	}

	public int Port { get; }

	public ValueTask DisposeAsync() {
		stop.Cancel();
		listener.Stop();
		return ValueTask.CompletedTask;
	}

	private async Task AcceptAsync() {
		while (!stop.IsCancellationRequested) {
			TcpClient client;

			try {
				client = await listener.AcceptTcpClientAsync(stop.Token);
			}
			catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException) {
				return;
			}

			_ = Task.Run(() => ServeAsync(client));
		}
	}

	private async Task ServeAsync(TcpClient client) {
		using (client) {
			try {
				var stream = client.GetStream();
				var data = new List<byte>();
				var buffer = new byte[64 * 1024];
				int end;

				while (true) {
					var read = await stream.ReadAsync(buffer);

					if (read == 0) {
						return;
					}

					data.AddRange(buffer.AsSpan(0, read).ToArray());
					end = data.ToArray().AsSpan().IndexOf("\r\n\r\n"u8);

					if (end >= 0) {
						break;
					}
				}

				var head = Encoding.Latin1.GetString(data.ToArray(), 0, end);
				var length = head.Split("\r\n").Select(line => line.Split(':', 2)).Where(parts => parts.Length == 2 && parts[0].Equals("Content-Length", StringComparison.OrdinalIgnoreCase)).Select(parts => int.Parse(parts[1].Trim())).FirstOrDefault();
				var body = data.Skip(end + 4).ToList();

				while (body.Count < length) {
					var read = await stream.ReadAsync(buffer);

					if (read == 0) {
						break;
					}

					body.AddRange(buffer.AsSpan(0, read).ToArray());
				}

				if (head.Contains("Upgrade: echo", StringComparison.OrdinalIgnoreCase)) {
					await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: echo\r\n\r\n"));

					while (true) {
						var read = await stream.ReadAsync(buffer);

						if (read == 0) {
							return;
						}

						await stream.WriteAsync(buffer.AsMemory(0, read));
					}
				}

				byte[] answer;
				var extra = "";

				if (head.StartsWith("GET /big ", StringComparison.Ordinal)) {
					answer = RandomNumberGenerator.GetBytes(2_000_000);
					extra = $"X-Body-Sha: {Convert.ToHexString(SHA256.HashData(answer))}\r\n";
				}
				else {
					answer = Encoding.UTF8.GetBytes(head);
					extra = $"X-Body-Sha: {Convert.ToHexString(SHA256.HashData(body.ToArray()))}\r\n";
				}

				await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nX-Upstream: {name}\r\n{extra}Content-Length: {answer.Length}\r\nConnection: close\r\n\r\n"));
				await stream.WriteAsync(answer);
			}
			catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException) {
			}
		}
	}
}
