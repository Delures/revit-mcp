<p align="center">
  <img src="assets/banner.png" alt="DraftCode Revit MCP" width="100%" />
</p>

# DraftCode Revit MCP

English | [Русский](README.ru.md)

An MCP server for Autodesk Revit, written entirely in C#. It lets an AI agent (Claude Desktop, Claude Code, Cursor, Antigravity, VS Code, OpenCode and other MCP clients) read the model, create elements, check clashes and run arbitrary C# code inside a running Revit session.

Supported Revit versions: **2019–2027**.

[![CI](https://github.com/DraftCodeLab/revit-mcp/actions/workflows/ci.yml/badge.svg)](https://github.com/DraftCodeLab/revit-mcp/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/DraftCodeLab/revit-mcp)](https://github.com/DraftCodeLab/revit-mcp/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/DraftCodeLab/revit-mcp/total)](https://github.com/DraftCodeLab/revit-mcp/releases)
[![Stars](https://img.shields.io/github/stars/DraftCodeLab/revit-mcp)](https://github.com/DraftCodeLab/revit-mcp/stargazers)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![Telegram](https://img.shields.io/badge/Telegram-@draftcodelab-26A5E4?logo=telegram&logoColor=white)](https://t.me/draftcodelab)

---

## Installation

1. Download `RevitMCP-Setup-<version>.exe` from [Releases](https://github.com/DraftCodeLab/revit-mcp/releases/latest).
2. Run the installer. It deploys the binaries to `%LocalAppData%\RevitMCP\`, creates a `RevitMCP.addin` manifest for every supported Revit version (2019–2027), and installs the **Revit MCP** desktop & tray application.
3. Open **Revit MCP** (from the system tray, Start menu, or the **Revit MCP** ribbon button in Revit) and connect your AI apps in one click on the **AI Clients** tab.
4. Start Revit — your AI agent is ready to work with the model.

Nothing is written into the Revit installation folder: only a manifest file (`.addin`, under 1 KB) lands there. All binaries and data stay isolated in `%LocalAppData%\RevitMCP\`.

### Updates

Updates are checked automatically in the background (by the **RevitMCP Update Check** Windows Task Scheduler job and every 12 hours while **Revit MCP** is running in the tray), so Revit does not have to be open:

- When a new release is available, you get a native Windows notification and a badge on the **Updates** tab (with changelog, real download progress, and SHA-256 verification).
- You can enable **Install updates automatically** in **Settings**: the app downloads and verifies the installer in the background, waits until all Revit windows are closed, and applies the update silently.
- **`RevitMCP.Cli.exe --update`** checks headless and prints the available version; `--update --install` downloads, verifies SHA-256 and runs a silent in-place update (close Revit first or add `--wait`; otherwise exits with code 3).
- If Windows loses power during an install, the next check detects the half-applied update, re-verifies the cached installer and silently repairs the installation.

---

## Connecting an AI client

### One-click setup (recommended)

Open **Revit MCP → AI Clients** and click **Connect** (or **Connect detected**) to register Revit MCP automatically. Before editing any config file, a `.revitmcp.bak` backup is created.

You can also do the same from the command line:

```powershell
# List detected clients and connection status
RevitMCP.Cli.exe connect --list

# Connect all detected AI clients
RevitMCP.Cli.exe connect --all

# Connect or disconnect a specific client
RevitMCP.Cli.exe connect cursor
RevitMCP.Cli.exe disconnect cursor
```

Supported out of the box (10 clients): **Claude Desktop**, **Claude Code**, **Cursor**, **Antigravity**, **Windsurf**, **Gemini CLI**, **VS Code (Copilot)**, **OpenCode**, **Codex (OpenAI)**, and **DSH**.

### Manual configuration

The server speaks MCP over stdio, so any MCP client just needs the path to `RevitMCP.Cli.exe`:

```json
{
  "mcpServers": {
    "Revit-MCP": {
      "command": "%LOCALAPPDATA%\\RevitMCP\\bin\\cli\\RevitMCP.Cli.exe",
      "args": []
    }
  }
}
```

Most clients expand `%LOCALAPPDATA%` in the `command` field. If yours does not, replace it with the expanded path, e.g. `C:\Users\<you>\AppData\Local\RevitMCP\bin\cli\RevitMCP.Cli.exe`.

| Client | Configuration file |
| :--- | :--- |
| Claude Desktop | `%APPDATA%\Claude\claude_desktop_config.json` |
| Claude Code | `%USERPROFILE%\.claude.json` or `claude mcp add Revit-MCP -- <path to exe>` |
| Cursor | `%USERPROFILE%\.cursor\mcp.json` |
| Antigravity | `%USERPROFILE%\.gemini\antigravity\mcp_config.json` |
| Windsurf | `%USERPROFILE%\.codeium\windsurf\mcp_config.json` |
| Gemini CLI | `%USERPROFILE%\.gemini\settings.json` |
| VS Code (Copilot) | `%APPDATA%\Code\User\mcp.json` (key `servers`) |
| OpenCode | `%USERPROFILE%\.config\opencode\opencode.json` (key `mcp`, `type: local`) |
| Codex (OpenAI) | `%USERPROFILE%\.codex\config.toml` (`[mcp_servers.Revit-MCP]`) |
| DSH | `%USERPROFILE%\.dsh\profiles\desktop\cordis.patch.yml` |
| Cline / Roo Code | `%APPDATA%\Code\User\globalStorage\<extension>\settings\cline_mcp_settings.json` |

Restart the client after editing the configuration: the tool list is cached at startup. Revit must be running — without it the server still answers, but model tools report "no active session".

### Direct CLI mode (zero MCP schema overhead)

You can also invoke any Revit MCP tool directly from the terminal or shell-capable AI agents without loading MCP tool schemas into context:

```powershell
# List all available tools (or --json)
RevitMCP.Cli.exe tools

# Inspect parameters of a tool (snake_case or kebab-case)
RevitMCP.Cli.exe query_sql --help

# Call tools directly with flags or JSON/stdin
RevitMCP.Cli.exe ping
RevitMCP.Cli.exe query_sql --sql "SELECT category, COUNT(*) FROM elements GROUP BY category"
```

### Tool profiles: Code Mode (default) vs Full

Starting with **2.0.0**, `RevitMCP.Cli` defaults to **Code Mode (`code`)**:
- **`code` (default):** exposes **21 tools** in `tools/list` (`sync_db`, `query_sql`, `stage_sql`, `apply_changes`, `execute_csharp`, `describe_tool`, `manage_documents`, `export_view_image`, `revit_api_lookup`, `ping`, instance tools, `manage_dialogs`, job tools `get_job_status`/`cancel_job`, and knowledge tools). The 14 individual model tools stay hidden from `tools/list` and are called inside `execute_csharp` via the in-script `Tools.*` facade (`Tools.QueryElements(...)`, `Tools.Call<T>(...)`), with full schema/DTO inspection via `describe_tool`.
- **`full` (classic mode):** advertises all **35 tools** individually in `tools/list`.

```powershell
# Switch permanently (%LocalAppData%\RevitMCP\settings.json)
RevitMCP.Cli.exe --set-profile full
RevitMCP.Cli.exe --set-profile code

# Inspect current profile & source
RevitMCP.Cli.exe --show-profile

# Per-run override (takes priority over env & settings.json)
RevitMCP.Cli.exe --profile full
```

You can also override via environment variable `REVITMCP_TOOL_PROFILE=full|code`. Restart your MCP client after changing the profile.

---

## What you get

| Aspect | Revit MCP (C#) |
| :--- | :--- |
| **Stack** | **100% C#**: .NET 8 CLI + multi-target headless plugin (net48 / net8.0-windows / net10.0-windows) + Avalonia 11 (.NET 8) desktop & tray app |
| **IPC transport** | **Non-blocking Windows Named Pipes** (`\\.\pipe\RevitMCP-{Year}-{PID}`) + NDJSON with request multiplexing, `notifications/cancelled`, and no size limit |
| **Several Revit instances** | **Yes**, pooled per-pipe clients routed by PID; a busy Revit never blocks another instance |
| **Timeout, busy & dialog resilience** | **2-phase dispatch** (`acquireTimeout` 5s → fast `RevitUiBusy`), honest `Starting`/`Busy`/`ModalActive`/`Processing` states, auto-promotion >25s to background jobs (`get_job_status`/`cancel_job`), and out-of-process **`manage_dialogs`** inspection/dismissal with dangerous-button guards |
| **Model versions & worksharing** | **`inspect_model_file`** reads the `.rvt`/`.rfa` release and worksharing role (`central`/`local`) without Revit; **`launch_revit`** starts the required release; **`manage_documents`** blocks accidental upgrades and direct central opens (`createLocal: true` supported) |
| **SQLite Read-Model & Staged Apply (3.0)** | Out-of-process SQLite snapshot (`sync_db` / `query_sql`) with linked RVT, views/sheets, geometry/rooms & relations extensions, smart `up_to_date` / `DocumentChanged` delta sync, and safe SQL-staged parameter/type/delete writes (`stage_sql` → `apply_changes`) with `v_staged_diff`, `dryRun`, worksharing checkout guards & auto-batching |
| **Free-form code & Code Mode** | **Full `IRevitScriptContext` + `Tools.*` facade**: pass inline `code` (auto-saved to `%TEMP%\RevitMCP\scripts` with auto-cleanup) or `scriptPath`, with exact `#line` / Portable PDB diagnostics, `WithTransactionGroup`, and `toolCalls[]` tracing |
| **Roslyn** | **Isolated `AssemblyLoadContext`** (.NET 8), SHA-256 delegate cache (net48), no leak between calls |
| **Desktop & tray UI** | **Standalone `Revit MCP` app (Avalonia 11, Material dark theme)**: live per-project activity feed with safe element selection in Revit, 1-click setup for 10 AI clients, updates & changelog, settings (RU / EN) |
| **Direct CLI mode** | Call any tool straight from the terminal (`RevitMCP.Cli.exe tools`, `<tool> --help`, `--param`/`--json`) with zero MCP context overhead |
| **Structural & modeling** | Walls, slabs with openings, beams, columns, area reinforcement and rebar in millimetres |
| **Dimensioning** | **`manage_dimensions`**: linear and chain dimensions, batch dimensioning, spot elevations, 2D overlap detection and `autoStagger` |
| **Agent memory** | Self-improving Markdown knowledge base with automatic recall in `execute_csharp`, duplicate/conflict gates, outcome feedback and consolidation |
| **API introspection** | **`revit_api_lookup`**: real signatures, overloads, `[Obsolete]` flags, enum values and documented exceptions of the running Revit version; deterministic failure diagnosis in `execute_csharp` |
| **Auto-updates** | Background checks (Task Scheduler + tray app), native Windows Toast notifications, optional automatic install after Revit closes, visible download progress, SHA-256 verification, cached-installer self-repair and multi-version changelog |
| **Clashes** | **`check_intersections`**: 3D solid intersections, volume in m³, extents |

---

## MCP tools (35 registered; 21 shown in default `code` profile, all 35 in `full`)

| Tool | Purpose |
| :--- | :--- |
| `sync_db` | Export the active Revit model (and optional RVT links, views/sheets, geometry/rooms, relations) into local SQLite (`model.db`) with instant `up_to_date` freshness check and `DocumentChanged` delta sync |
| `query_sql` | Run read-only `SELECT` / `WITH` queries over `model.db` and `v_staged_diff` (`elements`, `param_defs`, `parameters`, `v_element_params`, `v_sheet_views`, `geometry`, `spatial_elements`, `element_relations`) |
| `stage_sql` | Stage mass parameter edits, type changes, or element deletions into `staging.db` (`staged_*`) while reading `model.db` read-only |
| `apply_changes` | Apply pending `staging.db` changes to Revit in strict order (`types` → `params` → `deletes`) with unit conversion, worksharing checkout guards, `dryRun`, `atomic`/`best_effort`, auto-batching, and single Undo |
| `ping` | Non-blocking connectivity, UI readiness state (`Ready`/`Starting`/`Busy`/`ModalActive`/`Processing`), `busyReason` and `lastIdlingUtc` check |
| `manage_dialogs` | Out-of-process Win32 modal dialog inspector & clicker (`inspect`/`click`); works while Revit UI is blocked, flags dangerous buttons (`isDangerous=true`) |
| `get_job_status` | Poll and retrieve the final result of a background job started when a tool call exceeded the 25s synchronous threshold |
| `cancel_job` | Cancel a running background job by `jobId` |
| `list_revit_instances` | Discover running Revit processes |
| `select_revit_instance` | Switch the active process (or pass `processId` per call) |
| `inspect_model_file` | Revit release and worksharing role (`non_workshared`/`central`/`local`, `centralModelPath`) read from `.rvt`/`.rfa`/`.rte`/`.rft` headers without Revit, plus installed/running releases and opening recommendation |
| `launch_revit` | Start an installed Revit release and wait for its MCP session; returns the processId to open the model in the right version |
| `describe_tool` | Full description, input schema, and `csharpFacade` (`Tools.*` signature, examples, reflected request/result DTO shapes) of one or more tools |
| `execute_csharp` | Compile and run C# through Roslyn (inline `code` auto-saved to `%TEMP%\RevitMCP\scripts` or file via `scriptPath`) with Revit API, `Tools.*` facade, exact `#line`/PDB diagnostics, `dryRun` (`changes[]` + `measurements[]`), `toolCalls[]` trace and MCP `image` blocks |
| `revit_api_lookup` | Reflect the running Revit API: real signatures, overloads, `[Obsolete]`, enum values and XML-documented exceptions |
| `inspect_schema` | Categories, families, types, document parameters |
| `inspect_family` | Family Editor snapshot: parameters (reporting, formula, shared GUID), types, dimensions with resolved references, adaptive points, reference lines, forms |
| `family_parameters` | Batch add/update/rename/remove/copy of family parameters and formulas: shared parameters, per-type values, unit conversion, `dryRun`, all-or-nothing rollback |
| `query_elements` | Select elements by category and AABB (mm) |
| `record_lesson` | Store a rule or lesson in the knowledge base |
| `recall_knowledge` | Retrieve the rules that apply to a task or an error; `rawSearch=true` does an unranked audit search over all lessons (including archived) |
| `knowledge_health` | Duplicates, conflicts, stale and project-bound entries, uncovered errors |
| `consolidate_knowledge` | Merge duplicates, confirm proven rules, archive dead drafts (dry run by default) |
| `manage_parameters` | Batch read/write parameters with unit conversion |
| `export_schedule` | View schedules, rebar schedules and room lists as JSON |
| `manage_documents` | list / open / new_project / new_family / edit_family / activate / save / save_as / close / sync_with_central; target a non-active document by title; open loadable families from a project (`edit_family`); `open` refuses version upgrades without `allowUpgrade=true` and direct central opens without `createLocal=true` / `detachMode` / `allowDirectCentralOpen=true` |
| `export_view_image` | Export a view (or a crop window / element-framed region) to Base64 PNG/JPEG for vision models |
| `export_view_dxf` | Export a view or sheet (optionally cropped) to an ASCII DXF file in mm for lossless 2D analysis; returns the file path plus an element-map sidecar (`<dxfName>.elements.json`) linking each DXF entity to its Revit `elementId`/`typeId`/`categoryId` |
| `transform_elements` | move / rotate / copy / delete with offsets in mm and degrees |
| `create_elements` | Walls, levels, grids, families, rooms, lines; slabs with openings, beams, columns, `area_reinforcement`, `rebar` |
| `manage_dimensions` | Linear/chain/aligned dimensions, batch dimensioning, spot elevations, CurtainWall mullions & vertical corner edges (`source: "edge"`), overlap detection and auto-stagger |
| `check_intersections` | 3D solid clashes via `ElementIntersectsElementFilter` with AABB fallback, intersection volume |
| `manage_selection` | Read and set the Revit UI selection |
| `inspect_element_geometry` | Analytical geometry in mm: contours, openings, thicknesses, centroid |
| `visual_override` | Transparency, colours, isolate/hide, 3D Solid mode for rebar |

Resources: `revit://sessions`, `revit://knowledge/rules`.

### Revit versions: opening without upgrading the model

Before opening a file the agent calls `inspect_model_file`: it reads the release from the `.rvt`/`.rfa` header (no Revit needed) and reports installed and running releases. It then opens the model in the release it was saved in, or starts that release with `launch_revit`. A model saved in a newer release than the running Revit cannot be opened at all; the agent reports the required release.

**Upgrading is a last resort, not a convenience.** It is irreversible once saved and locks out colleagues still on the older release, so it happens only with the user's explicit consent: `manage_documents` refuses without `allowUpgrade: true`. There is no hard block on writing, so this rests on the agent's instructions - when working with someone else's model, ask for its original release.

---

## Building from source

Requirements:

- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) — required
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) — only for the `R2027` configuration
- Inno Setup 6 — only for building the installer

```powershell
# tests
dotnet test tests/RevitMCP.Tests/RevitMCP.Tests.csproj -c R2025

# build and deploy the add-in for a specific Revit version
.\deploy-addin.ps1 -RevitYear 2025

# full distribution (all versions + installer)
.\build-installer.ps1 -AppVersion 4.0.1
```

### Supported Revit versions

| Revit | Target framework | Configuration | Revit API package |
| :--- | :--- | :--- | :--- |
| 2019 | net48 | `R2019` | 2019.0.1 |
| 2020 | net48 | `R2020` | 2020.0.1 |
| 2021 | net48 | `R2021` | 2021.1.9 |
| 2022 | net48 | `R2022` | 2022.1.0 |
| 2023 | net48 | `R2023` | 2023.0.0 |
| 2024 | net48 | `R2024` | 2024.2.0 |
| 2025 | net8.0-windows | `R2025` | 2025.0.0 |
| 2026 | net8.0-windows | `R2026` | 2026.0.0 |
| 2027 | net10.0-windows | `R2027` | 2027.0.0 |

The API package version is pinned in `Directory.Build.props` (`RevitApiVersion`): a floating `2026.*` range pulls 2026.5.0, whose assemblies reference `System.Runtime 10.0.0.0` and break the .NET 8 build. Version-specific API differences live behind `#if REVIT_2019` (schema inspection, pane helpers), `#if REVIT_2019 || REVIT_2020` (spot dimensions), and `#if REVIT_2026 || REVIT_2027` (rebar terminations) sections.

---

## Project layout

```
├── Directory.Build.props      # R2019..R2027, TFM and API package pins
├── RevitMCP.sln
├── deploy-addin.ps1           # build + deploy the add-in
├── build-installer.ps1        # distribution + Inno Setup installer
├── installer/RevitMCP.iss
├── scripts/                   # Release manifest generator
├── docs/
└── src/
    ├── RevitMCP.Shared/       # JSON-RPC, NDJSON IPC, DTOs, Roslyn engine
    ├── RevitMCP.Plugin/       # Headless Revit add-in: Named Pipe server, model operations, ribbon launcher
    ├── RevitMCP.Cli/          # MCP stdio server + direct CLI tool runner
    └── RevitMCP.App/          # Standalone desktop & tray app (Avalonia 11): activity, AI apps, updates, settings
```

## Storage layout

| Path | Contents |
| :--- | :--- |
| `%APPDATA%\Autodesk\Revit\Addins\<year>\RevitMCP.addin` | the only file inside the Revit folder |
| `%LocalAppData%\RevitMCP\bin\<year>\` | plugin assemblies |
| `%LocalAppData%\RevitMCP\bin\cli\` | `RevitMCP.Cli.exe` |
| `%LocalAppData%\RevitMCP\bin\app\` | `RevitMCP.App.exe` and `update-config.json` |
| `%LocalAppData%\RevitMCP\activity.jsonl` | cross-process agent activity history |
| `%LocalAppData%\RevitMCP\knowledge\` | agent knowledge base (Markdown) |
| `%LocalAppData%\RevitMCP\sessions\` | files of active Revit sessions |
| `%LocalAppData%\RevitMCP\update-state.json` | update check cache and applied release history |
| `%LocalAppData%\RevitMCP\pending-install.json` | marker of an unfinished install, used for self-repair |
| `%LocalAppData%\RevitMCP\updates\` | verified installer cache (kept until the new version is confirmed) |
| `%LocalAppData%\RevitMCP\logs\updater.log` | updater check, task registration and repair log |
| `%TEMP%\RevitMCP\scripts\` | auto-saved `execute_csharp` scratch `.cs` files (auto-cleaned after 7 days / max 50 files) |

---

## Documentation

- [Living specification](docs/specs/LIVING_SPECIFICATION.md)
- [Revit API introspection](docs/specs/API_INTROSPECTION_SPEC.md)
- [What's new (English)](docs/whats-new/en.md) | [Что нового (Русский)](docs/whats-new/ru.md)
- [Changelog](CHANGELOG.md)
- [Contributing](CONTRIBUTING.md)
- [Security policy](SECURITY.md)

## Code Signing Policy

Free code signing is provided by [SignPath.io](https://about.signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).

- **Committers and reviewers:** repository maintainers listed on [GitHub](https://github.com/DraftCodeLab/revit-mcp).
- **Signed artifacts:** official release installers (`RevitMCP-Setup-*.exe`) and binaries built exclusively via GitHub Actions from tagged releases.
- **Privacy policy:** this program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it (such as checking GitHub Releases for updates or connecting to a user-configured AI client).

## Community & Contact

- Telegram channel: [@draftcodelab](https://t.me/draftcodelab)
- Bugs & feature requests: [GitHub Issues](https://github.com/DraftCodeLab/revit-mcp/issues)

## License

MIT — see [LICENSE](LICENSE).


