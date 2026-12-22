using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WonOS.Shared.Routing;

// What one front door needs to know about the service behind it.
public sealed class RouteOptions {
	// The service whose instances this forwards to (the name they registered under: "link", "page").
	public string Service { get; init; } = "";

	// The Host headers this front accepts (the address programs use for it, such as "127.0.0.1:47610"); null accepts any.
	// A request for another name - a web page that made its own name resolve to 127.0.0.1 - is refused here, before the
	// instance sees it, because the Host sent on is rewritten (RewriteHost) and the instance can no longer tell.
	public IReadOnlyCollection<string>? AllowedHosts { get; init; }

	// Send the request on with Host set to the instance's own address ("127.0.0.1:<its port>"), which is what a server that checks
	// its Host header expects. Off: the Host goes through as it came (a service behind a tunnel that needs its own name).
	public bool RewriteHost { get; init; } = true;

	public int MaxConnections { get; init; } = 64;

	// The whole request head must arrive within this.
	public TimeSpan HeadTimeout { get; init; } = TimeSpan.FromSeconds(10);

	public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(3);

	// A forwarded connection with nothing in either direction for this long is closed (a live event stream is quiet for a while).
	public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(15);
}

// A reverse proxy for HTTP on 127.0.0.1: reads each request's head, picks the instance from its X-WonOS-Instance header
// (InstanceRegistry.Resolve), connects to that instance's own port and passes the request - and then the bytes, both ways - through.
//   * One request per connection: the head sent on says "Connection: close", so every request is routed by its own header.
//     (An Upgrade request is the exception: its connection stays as it is, and is piped until either end closes.)
//   * The header is removed on the way (the instance never sees it); Host is rewritten when RewriteHost is on; everything else,
//     the body included, goes through byte for byte. Nothing is logged, nothing kept: no request ever lands in a file here.
//   * Strict, like the phone gateway's server: a head over 16 KB, a bare line feed, a folded header, a second Host / Content-Length /
//     instance header, or Transfer-Encoding together with Content-Length is a 4xx and the connection is closed.
//   * The answers it makes itself are JSON: 400 (bad request), 403 (Host not allowed), 404 (no such instance), 408 (head too slow),
//     409 (several instances, none named), 431 (head too big), 502 (the instance did not answer), 503 (no instance at all).
public sealed class ReverseProxy : IDisposable {
	public const int MaxHeadBytes = 16 * 1024;

	private static readonly Regex RequestLine = new(@"^[A-Z]{3,10} [^\s]+ HTTP/1\.[01]$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
	private static readonly Regex HeaderLine = new(@"^([!#$%&'*+\-.^_`|~0-9A-Za-z]+):[ \t]*(.*?)[ \t]*$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
	private static readonly byte[] HeadEnd = "\r\n\r\n"u8.ToArray();
	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

	private readonly InstanceRegistry registry;
	private readonly RouteOptions options;
	private readonly SemaphoreSlim slots;
	private readonly CancellationTokenSource stopping = new();
	private TcpListener? listener;
	private long forwarded;

	public ReverseProxy(InstanceRegistry registry, RouteOptions options) {
		this.registry = registry;
		this.options = options;
		slots = new SemaphoreSlim(options.MaxConnections, options.MaxConnections);
	}

	public int Port { get; private set; }

	public bool IsListening => Volatile.Read(ref listener) is not null;

	// How many requests have been passed on (for a status line).
	public long Forwarded => Interlocked.Read(ref forwarded);

	// Listens on 127.0.0.1:port (0 = any free port, for tests). False with the reason when it can't - the usual one being that
	// another WonOS holds the port and is already the front door.
	public bool Start(int port, out string? problem) {
		problem = null;

		if (IsListening) {
			return true;
		}

		var trying = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };

		try {
			trying.Start(backlog: 64);
		}
		catch (SocketException exception) {
			problem = $"port {port} on 127.0.0.1 can't be opened ({exception.SocketErrorCode})";
			return false;
		}

		Port = ((IPEndPoint)trying.LocalEndpoint).Port;
		Volatile.Write(ref listener, trying);
		_ = AcceptLoopAsync(trying);
		return true;
	}

	public void Dispose() {
		stopping.Cancel();

		try {
			Interlocked.Exchange(ref listener, null)?.Stop();
		}
		catch (SocketException) {
		}
	}

	private async Task AcceptLoopAsync(TcpListener accepting) {
		try {
			while (!stopping.IsCancellationRequested) {
				TcpClient client;

				try {
					client = await accepting.AcceptTcpClientAsync(stopping.Token).ConfigureAwait(false);
				}
				catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException or InvalidOperationException) {
					return;
				}

				if (!slots.Wait(0)) {
					client.Dispose();
					continue;
				}

				_ = ServeAsync(client);
			}
		}
		finally {
			// Free the port for whoever tries next (and let IsListening say so).
			if (ReferenceEquals(Volatile.Read(ref listener), accepting)) {
				Volatile.Write(ref listener, null);
			}

			try {
				accepting.Stop();
			}
			catch (SocketException) {
			}
		}
	}

	private sealed class Refusal(int status, string message, IReadOnlyList<string>? instances = null) : Exception(message) {
		public int Status { get; } = status;

		public IReadOnlyList<string>? Instances { get; } = instances;
	}

	private sealed record Head(string Line, List<(string Name, string Value, string Raw)> Headers);

	private async Task ServeAsync(TcpClient client) {
		TcpClient? upstream = null;

		try {
			using (client) {
				client.NoDelay = true;
				var stream = client.GetStream();

				try {
					var (headBytes, extra) = await ReadHeadAsync(stream).ConfigureAwait(false);
					var head = Parse(headBytes);
					var upgrade = head.Headers.Any(header => header.Name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase));
					var target = Choose(head);

					upstream = new TcpClient { NoDelay = true };
					using (var connecting = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token)) {
						connecting.CancelAfter(options.ConnectTimeout);

						try {
							await upstream.ConnectAsync(IPAddress.Loopback, target.Port, connecting.Token).ConfigureAwait(false);
						}
						catch (Exception exception) when (exception is OperationCanceledException or SocketException) {
							throw new Refusal(502, $"instance '{target.Name}' does not answer", [target.Name]);
						}
					}

					Interlocked.Increment(ref forwarded);
					await PipeAsync(stream, upstream, Rebuild(head, target, upgrade), extra).ConfigureAwait(false);
				}
				catch (Refusal refusal) {
					await ReplyAsync(stream, refusal).ConfigureAwait(false);
				}
			}
		}
		catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) {
			// The other end went away.
		}
		finally {
			upstream?.Dispose();
			slots.Release();
		}
	}

	// --- reading and checking the head --------------------------------------------------------------------------------

	private async Task<(byte[] Head, byte[] Extra)> ReadHeadAsync(NetworkStream stream) {
		using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
		limit.CancelAfter(options.HeadTimeout);

		var buffer = new byte[MaxHeadBytes + 4096];
		var count = 0;

		while (true) {
			int read;

			try {
				read = await stream.ReadAsync(buffer.AsMemory(count, buffer.Length - count), limit.Token).ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (!stopping.IsCancellationRequested) {
				throw new Refusal(408, "the request head did not arrive in time");
			}

			if (read == 0) {
				throw new IOException("closed before a request");
			}

			var from = Math.Max(0, count - 3);
			count += read;
			var end = buffer.AsSpan(from, count - from).IndexOf(HeadEnd);

			if (end >= 0) {
				var headLength = from + end + HeadEnd.Length;

				if (headLength > MaxHeadBytes) {
					throw new Refusal(431, "the request head is too big");
				}

				return (buffer[..headLength], buffer[headLength..count]);
			}

			if (count >= MaxHeadBytes) {
				throw new Refusal(431, "the request head is too big");
			}
		}
	}

	private static Head Parse(byte[] bytes) {
		var text = Encoding.Latin1.GetString(bytes, 0, bytes.Length - HeadEnd.Length);

		foreach (var letter in text) {
			if (letter == '\0' || (letter < ' ' && letter is not ('\t' or '\r' or '\n')) || letter == '\x7f') {
				throw new Refusal(400, "control characters in the request head");
			}
		}

		var lines = text.Split("\r\n");

		if (lines.Any(line => line.Contains('\n') || line.Contains('\r'))) {
			throw new Refusal(400, "a bare line break in the request head");
		}

		if (!RequestLine.IsMatch(lines[0])) {
			throw new Refusal(400, "not a request line");
		}

		var headers = new List<(string Name, string Value, string Raw)>();

		foreach (var line in lines.Skip(1)) {
			if (line.Length > 0 && line[0] is ' ' or '\t') {
				throw new Refusal(400, "folded headers are not accepted");
			}

			var match = HeaderLine.Match(line);

			if (!match.Success) {
				throw new Refusal(400, "a header line is not 'name: value'");
			}

			headers.Add((match.Groups[1].Value, match.Groups[2].Value, line));
		}

		return new Head(lines[0], headers);
	}

	private InstanceEntry Choose(Head head) {
		int Count(string name) => head.Headers.Count(header => header.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
		string? Value(string name) => head.Headers.FirstOrDefault(header => header.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

		if (Count("Host") > 1 || Count("Content-Length") > 1 || Count(RouterNames.Header) > 1) {
			throw new Refusal(400, "a header that may be given once was given twice");
		}

		if (Count("Transfer-Encoding") > 0 && Count("Content-Length") > 0) {
			throw new Refusal(400, "Transfer-Encoding together with Content-Length");
		}

		if (options.AllowedHosts is { } allowed) {
			if (Value("Host") is not { } host || !allowed.Contains(host, StringComparer.OrdinalIgnoreCase)) {
				throw new Refusal(403, "this name is not served here");
			}
		}

		var wanted = Value(RouterNames.Header);

		if (wanted is not null && wanted.Length > 0 && !RouterNames.IsValid(wanted)) {
			throw new Refusal(400, "the instance name is not valid");
		}

		var resolution = registry.Resolve(options.Service, wanted);

		switch (resolution.Problem) {
			case RouteProblem.NoInstance:
				throw new Refusal(503, "no WonOS instance listens for this", resolution.Names);

			case RouteProblem.NotFound:
				throw new Refusal(404, $"no instance named '{wanted}' listens for this", resolution.Names);

			case RouteProblem.Ambiguous:
				throw new Refusal(409, $"several instances listen for this; name one with the {RouterNames.Header} header", resolution.Names);
		}

		var target = resolution.Entry!;

		// Never forward to ourselves (an entry that points at the front port would loop for ever).
		if (target.Port == Port) {
			throw new Refusal(502, $"instance '{target.Name}' listens on the front port", [target.Name]);
		}

		return target;
	}

	// The head as it goes on: the instance header gone, Connection: close (so the next request is routed again), Host the instance's own.
	private byte[] Rebuild(Head head, InstanceEntry target, bool upgrade) {
		var text = new StringBuilder(head.Line).Append("\r\n");

		foreach (var (name, _, raw) in head.Headers) {
			if (name.Equals(RouterNames.Header, StringComparison.OrdinalIgnoreCase)) {
				continue;
			}

			if (!upgrade && name.ToLowerInvariant() is "connection" or "keep-alive" or "proxy-connection") {
				continue;
			}

			if (options.RewriteHost && name.Equals("Host", StringComparison.OrdinalIgnoreCase)) {
				continue;
			}

			text.Append(raw).Append("\r\n");
		}

		if (options.RewriteHost) {
			text.Append("Host: 127.0.0.1:").Append(target.Port).Append("\r\n");
		}

		if (!upgrade) {
			text.Append("Connection: close\r\n");
		}

		return Encoding.Latin1.GetBytes(text.Append("\r\n").ToString());
	}

	// --- passing the bytes through ---------------------------------------------------------------------------------

	private async Task PipeAsync(NetworkStream client, TcpClient upstream, byte[] head, byte[] extra) {
		var upStream = upstream.GetStream();
		await upStream.WriteAsync(head, stopping.Token).ConfigureAwait(false);

		if (extra.Length > 0) {
			await upStream.WriteAsync(extra, stopping.Token).ConfigureAwait(false);
		}

		// The response's end is the instance closing the connection (it was told to). The request's rest goes the other way meanwhile.
		var response = CopyAsync(upStream, client, afterwards: null);

		var request = CopyAsync(client, upStream, afterwards: () => {
			try {
				upstream.Client.Shutdown(SocketShutdown.Send);
			}
			catch (Exception exception) when (exception is SocketException or ObjectDisposedException) {
			}
		});

		// A client that vanished (a reset) ends the other direction too: nothing is left to answer.
		_ = request.ContinueWith(done => {
			if (done.IsFaulted) {
				upstream.Dispose();
			}
		}, TaskScheduler.Default);

		await response.ConfigureAwait(false);
		upstream.Dispose();
		client.Dispose();

		try {
			await request.ConfigureAwait(false);
		}
		catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) {
		}
	}

	private async Task CopyAsync(Stream from, Stream to, Action? afterwards) {
		var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);

		try {
			using var idle = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);

			while (true) {
				idle.CancelAfter(options.IdleTimeout);
				var read = await from.ReadAsync(buffer, idle.Token).ConfigureAwait(false);

				if (read == 0) {
					break;
				}

				await to.WriteAsync(buffer.AsMemory(0, read), idle.Token).ConfigureAwait(false);
			}

			afterwards?.Invoke();
		}
		finally {
			ArrayPool<byte>.Shared.Return(buffer);
		}
	}

	private static async Task ReplyAsync(NetworkStream stream, Refusal refusal) {
		var body = JsonSerializer.SerializeToUtf8Bytes(new { error = refusal.Message, instances = refusal.Instances ?? [] }, Json);

		var head = $"HTTP/1.1 {refusal.Status} {Reason(refusal.Status)}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n";
		await stream.WriteAsync(Encoding.ASCII.GetBytes(head)).ConfigureAwait(false);
		await stream.WriteAsync(body).ConfigureAwait(false);
		await stream.FlushAsync().ConfigureAwait(false);
	}

	private static string Reason(int status) => status switch {
		400 => "Bad Request",
		403 => "Forbidden",
		404 => "Not Found",
		408 => "Request Timeout",
		409 => "Conflict",
		431 => "Request Header Fields Too Large",
		502 => "Bad Gateway",
		503 => "Service Unavailable",
		_ => "Error"
	};
}
