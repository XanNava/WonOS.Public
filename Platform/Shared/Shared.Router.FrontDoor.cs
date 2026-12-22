namespace WonOS.Shared.Routing;

// The front door of one service: whichever instance gets the well-known port first keeps it and forwards what arrives there
// (ReverseProxy) to the instance each request names. The others try again every few seconds, so when the holder closes one of
// them takes over without anyone being told - the same way a Shell used to take over the page reader's port, but now every
// instance keeps listening on a port of its own, so nothing is lost while the door changes hands.
public sealed class FrontDoor : IDisposable {
	private readonly ReverseProxy proxy;
	private readonly int frontPort;
	private readonly TimeSpan retry;
	private readonly CancellationTokenSource stopping = new();
	private Task? loop;

	public FrontDoor(InstanceRegistry registry, RouteOptions options, int frontPort, TimeSpan? retry = null) {
		proxy = new ReverseProxy(registry, options);
		this.frontPort = frontPort;
		this.retry = retry ?? TimeSpan.FromSeconds(10);
	}

	// This process holds the front port now.
	public bool Holding => proxy.IsListening;

	public int Port => frontPort != 0 ? frontPort : proxy.Port;

	public long Forwarded => proxy.Forwarded;

	// Why it does not hold the port (null while it does, or before the first try).
	public string? LastProblem { get; private set; }

	// Tries once now, then keeps trying in the background.
	public void Start() {
		if (loop is not null) {
			return;
		}

		TryHold();
		loop = Task.Run(RunAsync);
	}

	public void Dispose() {
		stopping.Cancel();
		proxy.Dispose();
	}

	private void TryHold() {
		if (proxy.IsListening) {
			return;
		}

		LastProblem = proxy.Start(frontPort, out var problem) ? null : problem;
	}

	private async Task RunAsync() {
		while (!stopping.IsCancellationRequested) {
			try {
				await Task.Delay(retry, stopping.Token).ConfigureAwait(false);
			}
			catch (OperationCanceledException) {
				return;
			}

			TryHold();
		}
	}
}
