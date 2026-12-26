# Scriptor

`Scriptor` is a .NET 10 script runtime with both a desktop GUI (Avalonia) and a CLI host for running user-authored C# routines.

It is designed for **hot-loaded automation scripts**: drop/update `.cs` files in `User_Defined_Scripts`, reload, and run routines immediately.

## What this project does

- Discovers script collections/routines from C# source files.
- Dynamically compiles and runs routines at runtime.
- Supports script metadata via attributes for names, descriptions, parameters, and package dependencies.
- Provides rich execution telemetry (log rows, progress bars, task-level details, success/failure state).
- Persists useful runtime state (defaults, playlists, commands, diagnostics, session logs, window layout).

## Primary components

- `ScriptorCommon`  
  Core runtime, dynamic compilation, metadata models, logger, progress-channel API, and script project generation.

- `GUI`  
  Avalonia desktop app for browsing routines, configuring parameters, running routines/playlists, and viewing progress/log output.

- `Scripts`  
  Console host for interactive script execution.

- `Tests`  
  Automated tests for the runtime and the MCP server: `dotnet test Tests`.

- `User_Defined_Scripts`  
  Hot-loaded script source folder (your automation routines live here).

## How it is used

### 1) Author scripts
Create classes implementing `IScriptCollection` in `User_Defined_Scripts` and annotate with:

- `[ScriptCollectionName]`
- `[ScriptCollectionDescription]`
- `[ScriptRoutine]`
- `[Parameter]`
- optional `[ScriptPackageDependency]`

Routines can be `void`, `Task` or `ValueTask`. Use `async Task`, not `async void`: Scriptor can't tell when an `async void` method ends or fails.

```csharp
[ScriptRoutine("Copy Photos", "Copies new photos to the archive.", Safety = RoutineSafety.Normal)]
public async Task CopyPhotos(IScriptContext context, DirectoryInfo source, int retries = 3)
{
    foreach (var file in source.EnumerateFiles())
    {
        context.ThrowIfCancellationRequested();           // lets Stop work
        await CopyAsync(file, context.CancellationToken);
    }

    context.IsSuccess = context.RunProcess("robocopy", "...") < 8;  // logs its output, and Stop ends it
}
```

- **Stopping:** Stop works in routines that use `context.CancellationToken`, `context.ThrowIfCancellationRequested()`, `context.RunProcess(...)` or a `CancellationToken` parameter. Others run to the end, and the log says so.
- **Failing:** throw, or set `context.IsSuccess = false`. Both count as failed in the app, the CLI (exit code 1) and MCP.
- **Safety:** `ReadOnly`, `Normal` or `Destructive`. The app asks before running a destructive routine, and AI clients are told. Without it, a description that starts with `DANGEROUS` or `DESTRUCTIVE` counts as destructive.
- **Defaults:** `[Parameter]` defaults win; otherwise the default in the method signature is used.
- `[McpHidden]` on a routine or collection keeps it away from AI clients.
- `[ScriptCollectionGroup("Pond")]` on a collection lists it under that group in the sidebar.

#### Using a script in another program
Everything Scriptor adds is optional, and nothing in a script needs Scriptor to be running. To grow a script into its own program, copy the file, reference `ScriptorCommon`, and call the method:

```csharp
await new PhotoScripts().CopyPhotos(new IScriptContext(), new DirectoryInfo(@"D:\Photos"));
```

For that reason, prefer variables in parameter values, as below, over `context.Variables.Get("DevHome", @"D:\Development")`. The method then takes an ordinary path, and only Scriptor knows where it came from. A test compiles and calls a script this way, so it stays true.

### Variables
Set named values, such as `DevHome` = `D:\Development`, under **Settings > Variables**. Then write `{DevHome}` in any value, or in a parameter's default:

```csharp
[Parameter("Repository", "Folder to build.", defaultValue: @"{DevHome}\Scriptor")] DirectoryInfo repository
```

- The name is replaced before the routine starts, in the app, playlists, the CLI and MCP. The app shows the result under the field.
- In a file or folder, an unknown name stops the run. In other text it stays as it is, since the braces may mean something else. `${Name}` and `{{Name}}` are never touched.
- They are stored per PC in `%LocalAppData%\Scriptor\variables.json`, not with the scripts.
- A **secret** is encrypted for your Windows account and replaced by `(hidden)` in output, history and logs. AI assistants can use one only in a password field, and never see it.

### 2) Run from GUI
- Start the `GUI` project.
- Pick a routine on the left, set its values, and press **Run** (F5). **Stop** is Shift+F5.
- Search with Ctrl+F. Star a routine to list it under **Favorites**; the last ones you ran are under **Recent**.
- **Runs** keeps every run with its output and values, including runs started by the CLI and by AI assistants. **Run again** repeats one with the same values.
- **Playlists** run several routines in order or at the same time, and can stop at the first failure.
- **Commands** open web pages and programs.
- The window uses the crystal glass look of Flix Curator and Music Curator. **Settings** has its opacity and a light theme.
- Right-click anything for more: playlists, how safe a routine is, and whether AI assistants can see it.
- Scripts reload when a file is saved. Compile errors are under **Messages**.

| Key | Action |
| --- | --- |
| F5 / Shift+F5 | Run / stop what is selected |
| Ctrl+F | Search |
| Ctrl+R | Reload scripts |
| Ctrl+, | Settings |
| Windows+Alt+S | Quick command, from anywhere |

#### Organizing and deleting
- Right-click a collection and choose **Group** to put it in a group. Right-click a group to rename it or take it apart.
- **Hide from sidebar** also hides it from search and quick commands. It still runs in playlists.
- **Delete** removes the routine or collection from the script file, after showing what goes and which playlists use it. Code that other scripts need can't be deleted.
- Both can be undone with **More > Hidden and deleted**.

#### Writing and debugging in Visual Studio
Needs Visual Studio 2026 or later, the first to support .NET 10. Scriptor picks the newest one installed and ignores older versions.

- **More > Open scripts in Visual Studio** makes the scripts folder a project, `ScriptorScripts.sln`, and opens it. A class you add there loads in Scriptor when you save it. Scriptor writes the project and solution once and leaves your changes alone. Build output and package references are kept in `.scriptor`.
- **More > New script** creates a script with one routine and opens it. **Edit script** opens a routine at its line.
- **More > Debug with Visual Studio** attaches the debugger to the running Scriptor. Set a breakpoint in a script and run it in Scriptor. Pressing F5 in Visual Studio instead starts another Scriptor with the debugger attached.
- Saving a script loads the new version, and the next run uses it.
- **Settings > Compile scripts for debugging** is on by default. The CLI and MCP server always compile optimized code. Errors name the script's line either way.

### 3) Run from CLI
The `Scripts` project supports both interactive mode and CI-friendly non-interactive mode.

#### Show CLI help
```powershell
dotnet run --project Scripts -- --help
```

#### Discovery commands
```powershell
dotnet run --project Scripts -- --list-routines
dotnet run --project Scripts -- --list-playlists
dotnet run --project Scripts -- --list-playlists --playlist-file ".\User_Defined_Scripts\.scriptor\playlists.json"
```

#### Run a routine from CLI (Jenkins/GitLab CI friendly)
```powershell
# by routine display name with explicit parameter override(s)
dotnet run --project Scripts -- --run-routine "Hello to a Person" --set "Person Name=CI Runner"

# by stable routine id with json parameter file
dotnet run --project Scripts -- --run-routine "Scripts.Scripting.HelloWorldScripts.HelloWorlder" --params-file ".\ci\params.json"
```

Parameter JSON shape:
```json
{
  "Person Name": "CI Runner"
}
```

#### Run a playlist from CLI
```powershell
dotnet run --project Scripts -- --run-playlist "Nightly Build Playlist"
dotnet run --project Scripts -- --run-playlist "Nightly Build Playlist" --playlist-file ".\User_Defined_Scripts\.scriptor\playlists.json"
```

#### Common options
- `--scripts-root <path>` override scripts root folder.
- `--playlist-file <path>` override playlist file location.
- `--params-file <path>` load parameter values from JSON.
- `--set "Key=Value"` set one parameter; repeatable, and overrides the file.
- `--var "Name=Value"` set a variable for this run; repeatable, and wins over Settings.
- `--generate-project` create the Visual Studio project without opening it.

A misspelled parameter name or a missing file is an error. Ctrl+C asks the routine to stop; press it again to end the program.

### 4) Use from AI assistants (MCP)
The `Scripts` CLI can run as a [Model Context Protocol](https://modelcontextprotocol.io) server over stdio, so MCP clients such as Claude Desktop, Claude Code, VS Code or Cursor can discover and run your routines.

```powershell
dotnet build Scripts -c Release
.\Scripts\bin\Release\net10.0\Scripts.exe --mcp --scripts-root "D:\Development\Scriptor\User_Defined_Scripts"
```

What the server exposes:

- **One tool per routine.** Tool names are the routine display names in `snake_case` (for example `hello_to_a_person`). Parameters become typed JSON-schema properties with descriptions, defaults, choices and slider ranges. Safety becomes `readOnlyHint` / `destructiveHint`. Default passwords are never sent.
- **Runs:** `scriptor_start_routine` (in the background), `scriptor_get_run`, `scriptor_cancel_run`, `scriptor_list_runs`.
- **Variables:** `scriptor_list_variables`, with secrets hidden.
- **Playlists:** `scriptor_list_playlists`, `scriptor_run_playlist`.
- **Scripts:** `scriptor_reload_scripts`. With *Let assistants read and edit script files* turned on in Settings: `scriptor_list_scripts`, `scriptor_read_script`, `scriptor_check_script`, `scriptor_write_script`. It is off by default, because it lets an assistant write and run any code as you.
- **Resources:** `scriptor://diagnostics`, `scriptor://history`, `scriptor://runs/{runId}/output`.

A call that takes longer than 50 seconds returns a `runId` and keeps running, so slow routines don't hit the client's timeout. Change the limit with `--mcp-wait <seconds>`. Progress is forwarded when the client asks for it, and cancelling the request asks the routine to stop.

Choose which collections assistants can use under **Settings > AI access**, which also has the configuration below ready to copy. Changes apply without restarting the client.

The server supports protocol versions 2024-11-05 to 2025-11-25, which open with a handshake, and 2026-07-28, which doesn't.

Example client configuration (Claude Desktop `claude_desktop_config.json`; other clients use the same `command`/`args` shape):

```json
{
  "mcpServers": {
    "scriptor": {
      "command": "D:\\Development\\Scriptor\\Scripts\\bin\\Release\\net10.0\\Scripts.exe",
      "args": ["--mcp", "--scripts-root", "D:\\Development\\Scriptor\\User_Defined_Scripts"]
    }
  }
}
```

Claude Code: `claude mcp add scriptor -- "D:\Development\Scriptor\Scripts\bin\Release\net10.0\Scripts.exe" --mcp --scripts-root "D:\Development\Scriptor\User_Defined_Scripts"`

Notes:
- Point clients at the built executable rather than `dotnet run`, because `dotnet run` prints build output to stdout, which corrupts the protocol stream.
- In MCP mode, stdout is reserved for the protocol: logger output and any `Console.WriteLine` inside scripts go to stderr (and the session log). Scripts that read from the console get empty input.
- Routines run with your user's permissions, so treat the server like any other local automation and review tool calls before approving them.

## Key features

### Hot reload and dynamic execution
- Watches script files and recompiles on change.
- Excludes only failing script files when possible, so other scripts can still run.

### Rich parameter editing
The GUI automatically picks editors by parameter type and usage hints:

- `bool` -> checkbox
- `enum` -> dropdown
- numeric types -> numeric input
- `FileInfo` -> file picker
- `DirectoryInfo` -> folder picker
- usage hints:
  - `ui:file`
  - `ui:folder` / `ui:directory`
  - `ui:password` (hidden in history, and its default is never sent to AI clients; a value you type is remembered in `defaults.json` as plain text)
  - `ui:multiline`
  - `ui:slider(min,max,step)`

### Quick command
Keep the GUI running in the background or minimized, then press **Windows+Alt+S** to open a command palette centered on the display containing the mouse pointer.

- Type part of a command or routine name; commands are listed before routines.
- Press **Tab** to accept the top match. Suggested parameter assignments are selected for quick editing.
- Press **Enter** to run the selected item, or **Escape** to dismiss the palette.
- Override script parameters inline: `Routine Name -- Parameter=Value; Other Parameter=Value`.
- Run built-in palette commands: `>reload`, `>show`, and `>minimize`.

The selected routine shows its script and parameter descriptions from its attributes.

### Commands
The **Commands** category is for lightweight URL and program launches. Change them with **Edit commands** in the menu beside Settings. They are stored in `<ScriptsRoot>\.scriptor\commands.json` and hot-reload after file changes. New script roots receive **Open Pond.net** and **Open MakeMKV** automatically.

- URL commands open HTTP(S) links in the default browser and cache the site's `/favicon.ico` when available.
- Program commands launch a local executable with optional arguments.
- Commands use the bundled Scriptor image when no custom/site icon is available.
- Set `iconPath` to a PNG, ICO, or Avalonia resource URI to override an icon.
- The default commands are only added to a new scripts folder, so deleted ones stay deleted.

```json
[
  {
    "name": "Pond.net",
    "description": "Open the Pond.net website in your default browser.",
    "type": "Url",
    "target": "https://pond.net"
  },
  {
    "name": "MakeMKV",
    "description": "Start MakeMKV from its standard Windows installation path.",
    "type": "Program",
    "target": "C:\\Program Files (x86)\\MakeMKV\\makemkv.exe",
    "arguments": "",
    "iconPath": "C:\\path\\to\\makemkv.png"
  }
]
```

### Progress channels and task-level logs
- `context.CreateProgressChannel(...)` for managed progress keys.
- `Report(...)` for progress updates.
- `LogInfo/LogWarning/LogError(...)` for task-scoped nested output.
- Each line in the Runs panel has its time. Click a task to see only its messages and progress, and again to see everything. Finished runs keep this too.
- **Copy** in the Runs panel copies a run with its values and output. Select lines and press Ctrl+C to copy only those.

### Playlists
- Create and change them with **Edit playlists**, or right-click a routine and choose **Add to playlist**.
- Items run from top to bottom; the ones in a group run at the same time.
- **Stop at the first failure** is on for new playlists. Playlists made before the option existed keep going, as before.
- A routine's values in a playlist are separate from its own. Select it under the playlist to change them.
- Drag a routine onto another to reorder.
- Run them from the CLI with `--run-playlist`.

### Logging and diagnostics
- Each session writes a log under `<ScriptsRoot>\.scriptor\logs`. The newest 100 are kept.
- The last 500 runs are kept with their output under `<ScriptsRoot>\.scriptor\history`.
- Unhandled/unobserved exceptions are logged.

### Script package dependencies
- Use `[ScriptPackageDependency("Package.Id", "Version")]` in scripts.
- Runtime detects package dependencies, restores generated script project packages, and loads assemblies for dynamic compile/run.

## Project data/state files
Under `<ScriptsRoot>\\.scriptor` (typically `User_Defined_Scripts\\.scriptor`):

- `defaults.json` - saved parameter defaults
- `playlists.json` - playlists
- `commands.json` - lightweight URL and program commands
- `window-state.json` - GUI size/position/state
- `routine-options.json` - favorites, safety choices, groups, what is hidden, and AI access
- `deleted\\` - what was deleted in the app
- `ScriptProject\\` - package references and build output for Visual Studio
- `history\\` - finished runs and their output
- `backups\\` - script files replaced by an AI assistant
- `logs\\session-*.log` - session runtime logs
- `CompiledScripts\\` - generated runtime assemblies

## Notes

- Current target framework is `.NET 10`.
- Some scripts depend on external tools/services (for example Maven, SSH, network shares, remote Linux commands).
- For package-based scripts, keep package IDs/versions explicit and valid (NuGet IDs are case-insensitive, but conventional casing is recommended).
