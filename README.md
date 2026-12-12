# Vibedev

A Windows desktop dashboard for coding projects, built with .NET 10 and WPF. Dark editor-style UI, recursively split project panels and floating windows.

## Start

```powershell
dotnet run --project src/Vibedev
```

Requires Windows 10 version 2004 or later, the .NET 10 SDK, Git on PATH, and Microsoft Edge WebView2 Runtime. Terminal assets are bundled; Node is only needed to regenerate them.

The app starts maximized.

Double-click **Build Vibedev.bat** to create a portable, self-contained Windows x64 build in `artifacts/Vibedev`. Then use **Run Vibedev.bat** to launch it. The build script requires the .NET 10 SDK and works from any current directory.

Or build from the command line:

```powershell
dotnet publish src/Vibedev -c Release -r win-x64 --self-contained true -o artifacts/Vibedev
```

Run `artifacts/Vibedev/Vibedev.exe`. Keep the whole published folder together. Git and WebView2 Runtime must still be installed.

## Workspace

- **Add project** on the dashboard or the activity rail adds an existing local folder. Non-Git folders can also be edited and run.
- **Scan a directory** remembers one search root and finds Git repositories throughout its subdirectories, including nested repositories and Git worktrees. Git metadata, dependency/build output directories and directory links are skipped. Unreadable directories are listed in task output.
- Click a project in the sidebar or dashboard to open its panel. Filter using the sidebar field.
- Click and hold a project name, then drag to move its panel. Drop on a docking target to arrange it beside another panel, or elsewhere to leave it as a floating window. Drag a project out of the sidebar to create a new window, including another window for an already open project. A click without dragging still opens the existing panel.
- The compact dashboard shows open projects in small frames without numbers, in panel order, with their branch and whether they have changes, including background panels, splits and floating windows. Closing a project's last panel removes its frame; it stays registered in the sidebar. **Pull all** lives on the dashboard and includes all registered projects.
- Each dashboard frame has a Claude activity light: **gray** means no activity observed, **red** means open Markdown tasks in `tasks/open` with no activity, **blue** means Claude is busy, **orange** means Claude needs permission or input, and **green** means previously observed activity has stopped. Green remains even with open tasks, until another run starts; its history lasts for the current Vibedev app run. When several sessions match, waiting takes precedence over busy. Hover the light for session names, folders, waiting reasons and read errors. While projects wait, the window title shows the count (`Vibedev · 2 waiting`). When a project starts waiting while no Vibedev window is in front, the taskbar button flashes until Vibedev comes to the foreground; press `W` to jump to the waiting projects in turn.
- Claude session metadata is read from `%USERPROFILE%/.claude/sessions/*.json` (or `sessions` under `CLAUDE_CONFIG_DIR`) every two seconds. Matches use the project folder and its subfolders, or the same Git common directory for linked worktrees, including worktrees outside the project folder. Nested independent repositories and separate clones do not match solely by a shared parent or remote. Process names and recorded creation times filter stale records and reused process IDs. Temporary partial writes preserve the last verified state. No MCP server, port, authentication keys or conversation transcripts are needed.
- The dashboard has its own row above the project workspace. Opening, splitting, docking and floating projects never replace it or use its space. The activity-rail button shows or hides this row and lights up while it is visible. Dashboard visibility is remembered; older layouts automatically move the dashboard out of project panes.
- Hide or show the Projects sidebar with the activity-rail button or `Ctrl+B`; its close button also hides it. Visibility and width are remembered.
- **Split → / Split ↓** in the panel's **⋯** menu opens a project beside the current panel; repeat inside either pane to nest layouts. A project can appear in multiple panels.
- Click a project panel to activate it; a thin blue border and glow mark the active panel. Press `Shift+F` outside editors and text inputs to maximize it within the project workspace, then press `Shift+F` again to restore the split layout. Floating project windows maximize and restore with the same shortcut. Press `F` (same context) to open a quick-open dialog: fuzzy filename search (`fipl` finds `FilePlanner.cs`), Up/Down to move, Enter to open, and a dropdown to limit results to `*.cs`. Press `1`-`9` to open the project with that number in the sidebar. Press `C` to jump to the active project's Git tab and commit message; Enter there runs commit all, pull & push. Press `R` to pull the active project. Press `W` to open the next project whose Claude session is waiting for input (orange light), cycling in sidebar order after the active project; it does nothing when no project waits. Switching projects or changing the panel layout exits focus mode.
- Each project panel has a distinct frame and a top header with its name, folder path and close button, above the run controls. Close and Run stay visible in narrow splits. The **⋯** menu contains split, float and C# server actions. Project tab strips stay hidden. Switch projects through the sidebar or dashboard. **Float** detaches a panel. Dock floating panels before splitting them.
- Right-click a dashboard project card or project panel for **Close project**, **Float project / Dock project**, Git review/commit/pull/push, status refresh, move left/right, **Replace project**, or **Swap with project**. Dashboard actions target that project's active panel, or its first panel if another project is active. Closing checks unsaved edits and leaves the project registered. Replacement keeps the panel's position, including floating windows; swaps preserve editors across groups, splits and floating windows. Right-click the dashboard background to add projects, refresh statuses, pull all projects or hide the dashboard.
- Hide or show the terminal and task output with the activity-rail terminal button, the panel's close button or `Ctrl+backtick`. Its height and visibility are remembered; running a project reveals it again. The terminal tab shows the active project's own terminal (see Run configurations).
- Right-click a sidebar project to remove it from the workspace. Its files stay on disk.
- Projects, scan root, panel sizes, floating positions and open file paths persist in `%LOCALAPPDATA%/Vibedev`. They are saved about two seconds after the layout changes or a file tab opens or closes, and again on close, so a crash keeps the current session; the panel layout is not saved while focus mode is active. Unsaved edits are handled before closing; unsaved content itself is not persisted.

## Editing and Git

Double-click an explorer file to open it. Edits autosave after 800 ms without typing, including in background tabs. The editor footer shows autosave status; disk conflicts or write failures pause autosave and preserve your edits for explicit resolution with `Ctrl+S`. `Ctrl+S` also saves immediately, `Ctrl+F` finds, `Ctrl+H` opens replace and `Ctrl+W` closes the file. Search and replace use literal, case-insensitive text. Editors provide line numbers, syntax highlighting, undo/redo and C# indentation.

Markdown files (`.md` and `.markdown`, case-insensitive) open in a rendered **Preview**. Choose **Edit** for the Markdown source with syntax highlighting and word wrap, then **Preview** to see the current buffer. The dark preview styles headings, emphasis, lists, read-only task checkboxes, quotes, tables and fenced code blocks with a **Copy** button. Tables and long code blocks scroll within the page. Reading position is retained across view changes, and external updates refresh clean previews automatically. Find/replace and project search switch to source so matches can be edited.

Relative Markdown links open project files in the same panel; heading links scroll within the preview. Local images resolve relative to the Markdown file within the project. Web and email links open their normal application when clicked. Raw HTML is shown as text, and remote images, scripts and embedded web content are not loaded. Rendering uses bundled assets and the existing WebView2 Runtime; **Edit** remains available if preview initialization fails.

C# files use [csharp-ls](https://github.com/razzmatazz/csharp-language-server) for member completion (`Ctrl+Space` or typing `.`), error/warning underlines, hover information and go-to-definition (`F12`). Changes are synchronized before saving. Choose **C# server** from the project panel's **⋯** menu to install version 0.26.0 into `%LOCALAPPDATA%/Vibedev/LanguageServer`, or to retry after a server failure. Installation requires the .NET 10 SDK and NuGet access. An existing global/PATH installation is also detected. Server startup and failures appear in task output; each panel owns and disposes its own session. VS Code extensions and debugger breakpoints are not implemented.

Each project panel has **Explorer**, **Search**, **Git** and **Tasks** tabs. **Tasks** lists Markdown files in the project's `tasks/open` folder and all its subfolders, showing relative paths; click a task to open it in the main file editor. The count beside the project name and the task list update automatically as files are added, renamed or removed. The **TASKS** panel beside the file tabs (click the task count to show or hide it) lists the same files with the `model` and `effort` from each task's frontmatter. **copy** copies `/task N` (the file's leading number). **run** shows that project's terminal and types `claude --model <model> --effort <effort> "/task N"` into its shell, followed by Enter; each flag is left out when its value is empty or contains anything other than letters, digits, `_`, `.`, `-`, `[` and `]`. Hover **run** for the exact command. It is disabled while a project Run occupies that project's terminal. `Ctrl+Shift+F` opens project search; `Ctrl+P` opens filename search. Choose filenames, file contents or both. Results include unsaved text in that panel's editors, and double-clicking a result opens its matching line. Search respects Git ignore rules, skips binary files, build/dependency folders and directory links, and limits results to 500 matches. The file tree shows the project folder's contents without a root row or its extra indentation, with folder/file icons, nested indentation and full-row selection; refreshing preserves expanded folders and the selected file.

UTF-8, UTF-16 and UTF-32 with supported BOMs are preserved, along with line endings. Binary files and files over 8 MB are refused. Saving detects external changes and asks before overwriting them. Concurrent saves from separate panels are serialized, so conflicting edits stay in their editor for resolution. After a save failure, typing keeps autosave paused until an explicit save succeeds or the clean file is reloaded. A debounced file watcher updates the tree after creates, renames and deletions and reloads clean editors after external changes. Dirty buffers are preserved. Deleted open files remain available in their tabs; saving them requires explicit overwrite confirmation.

The **Git** tab shows branch/status and separate **Staged** and **Changes** lists. Click a file to open a colored unified diff. Ctrl/Shift+click selects multiple files; **+ Selected** saves and stages only those files, and **− Selected** unstages them while preserving working copies. Enter a message and click **Commit all, pull & push** to save open editor files, stage all changes, commit, pull and push in order. The action stops at the first failure and keeps the message for reference; details appear in **Git & Task Output**. **Commit staged** commits only the index, and separate **Pull** and **Push** actions remain available. Git-ignored files stay excluded.

Use the **Changes / Recent commits** switch at the top of the Git tab to browse the latest 100 commits on the current branch. Click a commit or its arrow to expand a sublist of changed files with their change statuses; renamed files show both paths. Double-click a changed file (or select it and press Enter) to open a read-only diff against the commit's parent in the main file panel. Each file and commit gets its own tab; opening it again activates the existing tab. Hover a commit for its author, date and full hash. Merge commits list changes against their first parent. Refreshing preserves expanded commits and historical diffs, and switching back preserves the draft commit message.

**Pull all** runs ordinary `git pull` for each project using existing Git configuration, credentials and credential helpers. It attempts pulls with local changes, without stashing. One failure does not stop the remaining projects. Results appear on the dashboard and in **Git & Task Output**. Git actions are serialized per project. Vibedev stores no credentials.

`git status` never contacts the remote, so Vibedev runs a quiet background `git fetch` for every Git project about 20 seconds after startup and then every 10 minutes, four at a time, and refreshes that project's status afterwards so the sidebar's **↓N behind** stays current. Busy projects are skipped, as is every project while a pull of all projects runs. Background fetches do not show a spinner or switch to **Git & Task Output**; a failure (or a fetch that takes over two minutes) is logged there once per project until a fetch succeeds again. Repositories without a remote stay silent.

Build locations such as `Program.cs(12,4)` or `Program.cs:12:4` are clickable in the terminal. Ctrl+click or double-click them in **Git & Task Output**. Navigation opens the corresponding registered project, file, line and column. Relative build paths use the task working directory or the trailing project path in MSBuild errors.

## Run configurations

The run dropdown reads only `.vscode/launch.json`, including comments and trailing commas. Refresh it after editing configurations. Without launch configurations, Run is disabled.

Supported .NET configurations:

- `coreclr` / `clr`, `request: launch`: `program` (DLLs run through `dotnet`, executables directly), `args`, `cwd`, `env` and `preLaunchTask`.
- `dotnet`, `request: launch`: `projectPath`, optional `launchSettingsProfile`, `args`, `cwd`, `env` and `preLaunchTask`. If `projectPath` is absent, exactly one `.csproj` must exist directly in the root. `dotnet run` uses the project's standard launch settings.
- Variables: `${workspaceFolder}`, `${workspaceFolderBasename}`, `${env:NAME}`, `${pathSeparator}` and `${/}`.
- Prelaunch tasks from `.vscode/tasks.json`: `process` and `shell`, string arguments, `options.cwd`, `options.env` and task dependencies, executed in dependency order. Shell tasks use Windows PowerShell. Background tasks, extension-provided task types, custom shells and task Windows overrides report unsupported errors.

Attach, other runtime types, unresolved extension/input variables, launch Windows overrides, `envFile`, `pipeTransport` and `postDebugTask` report explicit errors. Debugger-only settings such as `stopAtEntry`, `justMyCode` and `serverReadyAction` do not affect Run. Browser launching is not implemented. Use `dotnet` configurations for launchSettings profiles. Use launch configurations you trust: they execute local programs.

Each project has its own terminal, started in the project folder the first time it is shown or used. The **TERMINAL** tab shows the active project's terminal (the one highlighted in the sidebar; it stays while focus moves to the terminal or sidebar), and its label names that project. Switching projects switches the terminal; the others keep running in the background with their scrollback. With no active project, a shared PowerShell terminal is shown. **Stop**, **Clear**, `Ctrl+backtick` and focus act on the visible terminal. A project's terminal is closed when the project is removed from the workspace, and all terminals close with Vibedev. Only one project run is active at a time; Run uses the terminal of the project being run and brings it into view. Output history stays visible. Run first saves edits in every open panel of that project, including floating windows; a cancelled or failed save prevents launch. Starting Run replaces the interactive PowerShell process with the project; when it finishes, fresh PowerShell starts in its working directory. Shell variables are not retained across a project run. Stop terminates the run and its process tree, including prelaunch tasks. Keyboard input, ANSI colors, Unicode, resize and Ctrl+C are supported through Windows ConPTY and bundled xterm.js.

Example `.vscode/launch.json`:

```jsonc
{
  "version": "0.2.0",
  "configurations": [
    {
      "name": "My app",
      "type": "coreclr",
      "request": "launch",
      "preLaunchTask": "build",
      "program": "${workspaceFolder}/bin/Debug/net10.0/MyApp.dll",
      "cwd": "${workspaceFolder}",
      "args": [],
      "env": { "ASPNETCORE_ENVIRONMENT": "Development" }
    }
  ]
}
```

Example `.vscode/tasks.json`:

```json
{
  "version": "2.0.0",
  "tasks": [
    {
      "label": "build",
      "type": "process",
      "command": "dotnet",
      "args": ["build", "${workspaceFolder}/MyApp.csproj"],
      "problemMatcher": "$msCompile"
    }
  ]
}
```

## Verification

```powershell
dotnet build Vibedev.slnx -c Release
dotnet test tests/Vibedev.Tests -c Release
dotnet run --project tests/Vibedev.SmokeTests -c Release
dotnet run --project tests/Vibedev.SmokeTests -c Release -- --project-drag
dotnet run --project tests/Vibedev.SmokeTests -c Release -- --dashboard
dotnet run --project tests/Vibedev.SmokeTests -c Release -- --focus-mode
dotnet run --project tests/Vibedev.SmokeTests -c Release -- --context-menu
dotnet run --project tests/Vibedev.SmokeTests -c Release -- --tasks
dotnet run --project tests/Vibedev.SmokeTests -c Release -- --git-sync
dotnet run --project tests/Vibedev.SmokeTests -c Release -- --sidebar-pull
dotnet run --project tests/Vibedev.SmokeTests -c Release -- --git-history
dotnet run --project tests/Vibedev.SmokeTests -c Release -- --claude-sessions
dotnet run --project tests/Vibedev.SmokeTests -c Release -- --polish
dotnet run --project tests/Vibedev.SmokeTests -c Release -- --markdown
```

Core tests use disposable local Git remotes and check selective staging/unstaging/committing, renames, Unicode paths, build-location parsing, LSP message framing, commit-all, push/pull, cancellation, text encoding, external-change protection, recursive discovery, project search, Markdown rendering and launch resolution. Windows smoke tests exercise actual WPF panels, file watching, Git diffs and selection, tab swaps, terminal visibility, C# completion/diagnostics/hover/definitions, clickable xterm errors, layout restoration, WebView2 and ConPTY input/stop. The `--markdown` suite covers preview/edit switching, images, local links, live updates, scrolling and floating windows. Install C# support with **⋯ → C# server** (or `dotnet tool install --global csharp-ls --version 0.26.0`) before running smoke tests. Screenshots/results are written under `artifacts/`, leaving workspace projects untouched.

Regenerate terminal assets with `npm ci --ignore-scripts` and `npm run build`.

## Components

[AvalonDock](https://github.com/Dirkster99/AvalonDock) supplies docking and layout serialization; [AvalonEdit](https://github.com/icsharpcode/AvalonEdit) supplies editing; [WebView2](https://learn.microsoft.com/en-us/microsoft-edge/webview2/) hosts [xterm.js](https://github.com/xtermjs/xterm.js). Launch handling follows the supported subset of [VS Code C# launch settings](https://code.visualstudio.com/docs/csharp/debugger-settings). License notices are in `THIRD-PARTY-NOTICES.md` and the terminal vendor directory.

## License

Vibedev uses the custom [Vibedev Source-Available License 1.0](LICENSE).
You may use it for commercial work and create and sell your own products with it.
You may study, modify and redistribute Vibedev for free, but you may not sell
Vibedev or modified versions, bundle it with a paid offering, or charge for
access to it as a hosted service without separate written permission. Your own
projects and output are not subject to this license merely because you used
Vibedev to develop them.

The resale restriction makes this source-available software, rather than open
source under the [Open Source Definition](https://opensource.org/osd).
Third-party components retain their own licenses; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
