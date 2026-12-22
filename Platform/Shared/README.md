# WonOS.Shared

Small helpers every other part of WonOS uses: where files live, how JSON is saved, how output and the log are written,
and the one place that starts processes. No policy and no references.

| | |
|---|---|
| Project file | `WonOS.Shared.csproj` (net8.0, namespace `WonOS.Shared`) |
| References | nothing |
| Level | 1, plumbing |
| Used by | Core and Services; it is loaded inside Core's load context (the GUI compiles `Shared.LegacyData.cs` and `Shared.Router.*.cs` in as links) |
| Changing it costs | a Core reload (`/rebuild --confirm`, or the Shell's own watcher); in the GUI the Shells also restart by themselves once they are idle |

## What is in it

| File | What it holds |
|---|---|
| `Shared.AppPaths.cs` | `AppPaths`: every folder and file path the app uses |
| `Shared.AppState.cs` | `AppState` (the current folder, the default AI client id), `IStateStore` and `StateStore` |
| `Shared.AppLog.cs` | `IAppLog` and `FileAppLog`: the persistent log |
| `Shared.IOutputWriter.cs` | `IOutputWriter` and `ConsoleOutputWriter` |
| `Shared.JsonFiles.cs` | `JsonFiles`: read and write JSON files safely |
| `Shared.ShellCommandRunner.cs` | `ShellCommandRunner`: run a command string, run a file, capture a program's output |
| `Shared.Router.Registry.cs` | `RouterNames`, `InstanceRegistry`, `InstanceLease`: which WonOS instances run and on which port, one file each in `%AppData%\WonOS\instances` |
| `Shared.Router.Proxy.cs` | `ReverseProxy`, `RouteOptions`: forwards HTTP on 127.0.0.1 to the instance a request names in `X-WonOS-Instance` |
| `Shared.Router.FrontDoor.cs` | `FrontDoor`: holds a service's well-known port, and hands it over when the holder closes |

## AppPaths

One instance per Core generation, made by `CoreEntryPoint` from the folder the Shell was launched in and the Shell's own
folder. Making one creates `%AppData%\WonOS\state` if it is missing.

| Member | Where it points |
|---|---|
| `GlobalRoot` | `%AppData%\WonOS` (`~/.config/WonOS` on Linux) |
| `StateFolder`, `StateFile`, `LogsFile` | `GlobalRoot\state`, `state\state.json`, `state\logs.txt` |
| `ClientsFile` | `GlobalRoot\clients.json` (AI clients, keys encrypted) |
| `ToolPacksFolder` | `GlobalRoot\toolpacks` |
| `ResolveVersionFile()` | `version.xml` beside the Shell, else in the launch folder |
| `ServicesFolder(folder)` | `<folder>\.wonos\services`: a folder's own worker definitions travel with the folder |

Other files under `%AppData%\WonOS` (the GUI's settings, panel logs, connections, notes) are named by whoever owns
them; this class only knows the Core-side ones.

## The rest

- **`JsonFiles`** reads and writes with web defaults, indented. A write goes to a temporary file in the same folder and is
  moved over the real one only after the whole JSON is written, so a crash never leaves half a file. `SafeFileName` turns
  any text into a name that is safe on every platform.
- **`FileAppLog`** appends `[ISO time] message` lines to `logs.txt`. It is best effort: a locked file is skipped rather than
  taking down whatever was running. Every command and every background service writes through it, so there is a record
  even when nobody was looking at the terminal.
- **`ConsoleOutputWriter`** locks around every write so a background service can't interleave with the prompt's own
  coloured text. A host that isn't a console gets Core's `SinkOutputWriter` instead; handlers only ever see
  `IOutputWriter`.
- **`ShellCommandRunner`** is the only place that launches processes for Core. `RunShellCommandAsync` runs a command
  string (PowerShell on Windows, bash elsewhere), `RunFileAsync` runs a file with the interpreter its extension calls for
  (anything else runs directly), and both stream output through callbacks as it arrives. `CaptureAsync` returns stdout then
  stderr, with a timeout, for callers that read the output rather than show it. `FindProgram` looks a program up on the
  path. Core's `/exec` and `/run` and the repeat and watch services all go through it.

## Several WonOS at once

`Shared.Router.*.cs` is how more than one WonOS can run on one computer without fighting over ports: every instance listens on a
port of its own and lists it in the registry, and the *front door* of a service keeps its well-known port and forwards each request
to the instance named in its `X-WonOS-Instance` header (the only one there is, when none is named). The instance name is
`WONOS_INSTANCE`, else `main` (`RouterNames.Wanted`). The GUI compiles these files in as links (`Gui.Instance.cs`, `Gui.Link.cs`);
Services use them for the page reader's receiver. How it works, the answers it gives and what is not behind it: `ARCHITECTURE.md` 7.1.
`tests\router\Router.Tests.csproj` checks it against fake instances (and a real `HttpListener`) on loopback: build a copy of the
tree and run it, never in place (`Shared.csproj` leaves `tests\**` out of its own build).

## Rules

- Never print, log or store a secret through any of these. Redaction of secret flags is `SecretFlags` in Contracts.
- Don't add anything that needs a package or another project. Services use Shared without depending on Core, and that
  only stays true while Shared references nothing.
- New persistent files go through `JsonFiles.WriteAsync` and get their path from `AppPaths`, so they are written the same
  safe way and found in one place.

## Carrying over data from the Alexander days

`LegacyData.MigrateAppData()` copies `%AppData%\Alexander` into `%AppData%\WonOS` the first time any process starts
(from the `AppPaths` constructor, and from the GUI host's `Main`). It only copies, never overwrites, never deletes; the
marker file `.migrated-from-alexander` is written after a copy with no failures. `MetaFolder.Of(folder)` returns
`<folder>\.wonos` and renames an existing `<folder>\.alexander` to it on first use. `ServicesFolder` goes through it.
