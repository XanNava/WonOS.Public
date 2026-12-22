using System.Diagnostics;
using System.Text.Json;

namespace WonOS.Shared.Routing;

// Running several WonOS at once (a "main" and a "work", two users' windows, a test copy) used to fail on the ports: a fixed
// port can be held by one program only, and a program that looked for "the" WonOS on 127.0.0.1 could not say which one it meant.
// The way out, in two halves:
//   * every instance listens on a port of its own (any free one) and writes where, as a small file, in %AppData%\WonOS\instances
//     (InstanceRegistry, this file);
//   * a front door (FrontDoor, Shared.Router.FrontDoor.cs) keeps the one well-known port of each service and forwards what arrives
//     to the instance the request names in its X-WonOS-Instance header (ReverseProxy, Shared.Router.Proxy.cs).
// No references and no policy: these files are compiled into Shared (Core's side) and, as links, into the GUI.

public static class RouterNames {
	// The header a request carries to say which instance it is for. Without it, the request goes to the only instance there is.
	public const string Header = "X-WonOS-Instance";

	// The environment variable that names this process's instance. The GUI sets it for itself, so every Shell it starts has the same
	// name (a Shell started alone by hand: WONOS_INSTANCE=work, else "main").
	public const string Variable = "WONOS_INSTANCE";

	public const string DefaultName = "main";

	// The service an instance's window registers under: the claim on its name (the port is 0, the GUI is not a server for it).
	public const string GuiService = "gui";

	public static bool IsValid(string? name) {
		if (name is not { Length: > 0 and <= 40 } || !IsAsciiLetterOrDigit(name[0])) {
			return false;
		}

		foreach (var letter in name) {
			if (!IsAsciiLetterOrDigit(letter) && letter is not ('.' or '_' or '-')) {
				return false;
			}
		}

		return true;
	}

	// The instance this process belongs to, as far as it is told: the environment variable, else "main".
	public static string Wanted() {
		var given = Environment.GetEnvironmentVariable(Variable)?.Trim();
		return IsValid(given) ? given! : DefaultName;
	}

	private static bool IsAsciiLetterOrDigit(char letter) => letter is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9');
}

// One instance's listener for one service, as written to its file.
public sealed record InstanceEntry(string Name, string Service, int Port, int ProcessId, DateTime StartedUtc);

public enum RouteProblem {
	None,

	// Nothing listens for this service.
	NoInstance,

	// The request named an instance and it isn't one of those listening.
	NotFound,

	// The request named none, and more than one is listening.
	Ambiguous
}

public sealed record Resolution(InstanceEntry? Entry, RouteProblem Problem, IReadOnlyList<string> Names);

// Holds an instance's file for as long as it lives; disposing it (or the process ending) frees the name.
public sealed class InstanceLease : IDisposable {
	private readonly string file;

	internal InstanceLease(InstanceEntry entry, string file) {
		Entry = entry;
		this.file = file;
	}

	public InstanceEntry Entry { get; }

	public string Name => Entry.Name;

	public int Port => Entry.Port;

	public void Dispose() {
		try {
			// Only our own: a newer instance of the same name may have written it since.
			if (File.Exists(file) && InstanceRegistry.ReadFile(file) is { } current && current.ProcessId == Entry.ProcessId) {
				File.Delete(file);
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
		}
	}
}

// Which instances are running and where each one listens: one small file per instance and service (<name>.<service>.json), so no
// two processes ever write the same file. A file whose process is gone is stale and is deleted when it is seen. No secrets in it.
public sealed class InstanceRegistry {
	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

	private readonly Func<int, DateTime?> startOf;

	// processStart tells when a process started (UTC), or null when there is none with that id: for tests; the default asks the system.
	public InstanceRegistry(string? folder = null, Func<int, DateTime?>? processStart = null) {
		Folder = folder ?? DefaultFolder;
		startOf = processStart ?? SystemProcessStart;
	}

	public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WonOS", "instances");

	public string Folder { get; }

	// Writes this process's entry for a service - unless another running process holds that name for that service (null then: that
	// is how only one Shell of an instance listens for the page reader, as only one could hold its port before).
	public InstanceLease? TryRegister(string name, string service, int port) {
		if (!RouterNames.IsValid(name)) {
			throw new ArgumentException($"'{name}' is not a usable instance name (letters, digits, . _ - ; at most 40).", nameof(name));
		}

		Directory.CreateDirectory(Folder);
		var path = FileFor(name, service);

		if (ReadFile(path) is { } held && held.ProcessId != Environment.ProcessId && IsAlive(held)) {
			return null;
		}

		var entry = new InstanceEntry(name, service, port, Environment.ProcessId, DateTime.UtcNow);
		var temporary = path + "." + Environment.ProcessId + ".tmp";
		File.WriteAllText(temporary, JsonSerializer.Serialize(entry, Json));
		File.Move(temporary, path, overwrite: true);
		return new InstanceLease(entry, path);
	}

	// Takes the wanted name, or - when a running instance already has it - "name-2", "name-3"...: the first that is free.
	public InstanceLease Claim(string wanted, string service = RouterNames.GuiService, int port = 0) {
		for (var number = 1; number < 100; number++) {
			var suffix = number == 1 ? "" : "-" + number;
			var candidate = (wanted.Length + suffix.Length > 40 ? wanted[..(40 - suffix.Length)] : wanted) + suffix;

			if (TryRegister(candidate, service, port) is { } lease) {
				return lease;
			}
		}

		throw new IOException($"Every name from '{wanted}' to '{wanted}-99' is taken by a running WonOS.");
	}

	// The instances listening for a service now, by name. Entries of processes that are gone are deleted on the way.
	public IReadOnlyList<InstanceEntry> Live(string service) {
		var live = new List<InstanceEntry>();

		if (!Directory.Exists(Folder)) {
			return live;
		}

		foreach (var path in Directory.EnumerateFiles(Folder, "*.json")) {
			if (ReadFile(path) is not { } entry || !entry.Service.Equals(service, StringComparison.OrdinalIgnoreCase)) {
				continue;
			}

			if (IsAlive(entry)) {
				live.Add(entry);
				continue;
			}

			try {
				File.Delete(path);
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			}
		}

		return live.OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase).ToList();
	}

	// Which instance a request is for: the one it names, else the only one there is.
	public Resolution Resolve(string service, string? name) {
		var live = Live(service);
		var names = live.Select(entry => entry.Name).ToList();

		if (string.IsNullOrEmpty(name)) {
			return live.Count switch {
				0 => new Resolution(null, RouteProblem.NoInstance, names),
				1 => new Resolution(live[0], RouteProblem.None, names),
				_ => new Resolution(null, RouteProblem.Ambiguous, names)
			};
		}

		return live.FirstOrDefault(entry => entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } found
			? new Resolution(found, RouteProblem.None, names)
			: new Resolution(null, live.Count == 0 ? RouteProblem.NoInstance : RouteProblem.NotFound, names);
	}

	internal static InstanceEntry? ReadFile(string path) {
		try {
			return File.Exists(path) ? JsonSerializer.Deserialize<InstanceEntry>(File.ReadAllText(path), Json) : null;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			return null;
		}
	}

	private string FileFor(string name, string service) => Path.Combine(Folder, $"{name}.{service}.json");

	// Alive: a process with that id exists and started no later than the entry was written (an id the system gave to another program
	// since started after it).
	private bool IsAlive(InstanceEntry entry) {
		return startOf(entry.ProcessId) is { } started && started <= entry.StartedUtc.AddSeconds(2);
	}

	private static DateTime? SystemProcessStart(int id) {
		try {
			using var process = Process.GetProcessById(id);

			try {
				return process.StartTime.ToUniversalTime();
			}
			catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) {
				// It exists but won't say when it started: take it as running.
				return DateTime.MinValue;
			}
		}
		catch (ArgumentException) {
			return null;
		}
	}
}
