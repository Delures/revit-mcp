# What's New in DraftCode Revit MCP

Release highlights written for Revit architects and engineers. For technical change logs, see [CHANGELOG.md](../../CHANGELOG.md).

## [4.0.3] - 2026-12-24

- **Clean `data\` and `cache\` folder layout with automatic migration:** all databases (`model.db`), scripts, large outputs, exports, and downloaded updates now live inside `%LocalAppData%\RevitMCP\cache\` instead of cluttering Windows `%TEMP%`, while lessons, settings, and logs are neatly grouped under `data\`. Existing data migrates automatically on first launch.
- **Complete Clear Cache button:** clearing cache in Settings now removes `model.db`, scripts, outputs, exports, downloaded updates, and any leftover `%TEMP%` files, and reports the exact disk usage.
- **Live progress in Activity monitor:** long scripts and batch parameter updates now report live progress in the desktop app's Activity feed.
- **Updated release & auto-update channel:** auto-updater now checks releases under the `DraftCodeLab/revit-mcp` organization.

## [4.0.2] - 2026-12-23

- **DraftCode visual identity & custom dark title bar:** the desktop app now uses the new DraftCode dark navy/cyan/orange theme with a clean custom title bar, compact version badge, and quick link to the `@draftcodelab` Telegram channel.
- **Crisp vector icons & `DraftCode` Revit tab:** refreshed all ribbon (`16/32/64 px`), tray, and installer icons for high contrast on both light and dark themes, and moved the ribbon panel under the unified **DraftCode** tab in Revit.

## [4.0.1] - 2026-12-23

- **Fixed installer hang on closing applications:** updates and reinstalls no longer stall waiting for background Revit MCP processes or the tray app to close.
- **Automatic activity cleanup:** activity records are now cleared automatically when a project is closed, when Revit exits, or after a PC restart — no stale historical clutter.
- **Native update notifications:** when a new version is released, Revit MCP notifies you once via a clean Windows toast, highlights it in the system tray menu and sidebar, and lets you skip a version if desired.

## [4.0.0] - 2026-12-23

- **New standalone Revit MCP Desktop App (Material Design 3 + System Tray):** replaces both the old Revit dockable pane and the separate updater window. Runs independently in the system tray, opens instantly from the Revit ribbon button, and keeps the Revit plugin completely lightweight and lag-free.
- **One-click setup for 10 AI apps (#5):** automatically detects and connects Claude Desktop, Claude Code, Cursor, Antigravity, Windsurf, Gemini CLI, VS Code (Copilot), OpenCode, Codex, and DSH with automatic `.revitmcp.bak` backups.
- **Project-based Activity Monitor:** filter agent actions by Revit project (`DocumentKey`), clear history per project, inspect errors, and highlight affected elements in Revit with one click.
- **Direct CLI mode to save tokens (#1):** call any tool straight from the terminal (`RevitMCP.Cli tools`, `RevitMCP.Cli query-elements --help`, `RevitMCP.Cli connect --list`) without loading full MCP schemas into context.

## [3.0.2] - 2026-12-23

- **Zero-overhead idle Revit (#35):** stopped the plugin's `Idling` handler from repeatedly redrawing the status bar and keeping Revit awake at high CPU while idle; readiness is now checked on demand via a lightweight window wake probe when an MCP request arrives.
- **Reliable `sync_db` on Revit 2019–2020 (#38):** `sync_db` now skips `PropertySetElement` (Material Assets) parameter exports that could trigger a native `AccessViolationException` on older Revit builds and isolates individual parameter errors instead of failing the full export.

## [3.0.1] - 2026-12-23

- **Automatic protection against oversized MCP outputs:** responses larger than 32 KB (for example, large `execute_csharp` logs or wide `query_sql` results) are now saved automatically to `%TEMP%\RevitMCP\outputs\` with automatic cleanup, while the AI assistant receives a compact head/tail preview and the file path instead of flooding its context window.

## [3.0.0] - 2026-12-22

- **Instant SQL auditing & analytics on huge Revit models (`sync_db` + `query_sql`):** export the open model (and optionally loaded RVT links, views/sheets, geometry/rooms, and host/room relations) into a local SQLite database and query 90,000+ elements in milliseconds without writing C# scripts or blocking Revit's UI thread.
- **Safe mass parameter editing without C# (`stage_sql` + `apply_changes`):** queue parameter edits, type swaps, or deletions in SQL, inspect the "before → after" diff in `v_staged_diff`, test with `dryRun`, and apply safely in chunks with worksharing checkout protection, unit conversion, and single-step Undo.
- **Smart incremental sync (`up_to_date` & `delta`):** unchanged models return `up_to_date` in ~1–5 ms (even after local `Ctrl+S` or restarting the AI client), while local edits and deletions update only touched elements in milliseconds via a lightweight `DocumentChanged` tracker. Sync with Central and Reload Latest automatically trigger a clean refresh so multi-user models stay accurate.

## [2.2.0] - 2026-12-21

- **Handle blocking Revit dialogs without freezing (`manage_dialogs`):** when Revit pops up a modal dialog during model opening, launch, or a long operation, the assistant now inspects the dialog out-of-process and reports its title, text, and buttons instead of timing out. Safe informational notices can be dismissed automatically, while risky actions (Delete, Save, Overwrite, Upgrade) are flagged and always require your confirmation.
- **Safer workshared (Central / Local) models:** `inspect_model_file` now tells whether an `.rvt` is a central model or a local copy before opening it. `manage_documents` refuses to open a central model directly by default and supports creating a fresh local copy (`createLocal: true`) or detaching cleanly so team workflows stay protected.
- **Edit & re-run scripts without rewriting from scratch (`execute_csharp` `scriptPath`):** `execute_csharp` can now run `.cs` files directly via `scriptPath`, and every inline script is automatically saved to `%TEMP%\RevitMCP\scripts\` with its path returned in the result. Compiler errors and stack traces point to the exact file and line number, and old scratch scripts are cleaned up automatically.

## [2.1.0] - 2026-12-18

- **No more timeouts on heavy models:** operations that take longer than 25 seconds (opening, creating, upgrading, or synchronizing large projects) automatically switch to background jobs (`get_job_status` / `cancel_job`) with live progress updates instead of failing with a timeout.
- **Non-blocking multi-Revit communication:** `ping` and status checks stay responsive even while Revit is busy regenerating, and a busy Revit window never blocks another open Revit instance.
- **Honest UI readiness detection:** Revit MCP accurately distinguishes `Starting`, `Busy`, `ModalActive`, and `Processing` states and fails fast instead of queueing ghost commands.

## [2.0.0] - 2026-12-16

- **Code Mode is now the default:** AI clients receive a lean 14-tool surface and chain multi-step Revit workflows (query → inspect → edit → override → export) inside a single `execute_csharp` script via the in-script `Tools.*` facade. This cuts token overhead and round-trips dramatically while preserving full `ToolCalls`, `Warnings`, and Undo transaction grouping. Prefer the classic 28-tool list? Switch back anytime with `RevitMCP.Cli.exe --set-profile full`.
- **Dimensioning for angled walls, mitered corners, and CurtainWalls (`manage_dimensions`):** added `source: "edge"` for vertical corner edges, `direction: "aligned"` for arbitrary-angle dimensions, automatic CurtainWall mullion/panel inspection, and pre-commit reference-plane checks.
- **Open loadable families straight from a project (`manage_documents` → `edit_family`):** open a project family either as a tab in the Family Editor UI or in memory without touching disk (`context.UseDocument` now routes `inspect_family` and `family_parameters` straight to background families).
- **Safer transactions & third-party add-in isolation:** fixed `SmartFailuresPreprocessor` and mutating handlers silently dropping dimensions/elements on resolved errors, aligned `transform_elements` (`translation`) and `export_view_image` (`saveToDisk`) parameters with their MCP schemas, and isolated Roslyn script references from conflicting third-party add-in assemblies (e.g. ModPlus).

## [1.6.0] - 2026-12-11

- **Zoom into a region before exporting an image:** `export_view_image` can now export just a window of a view — an explicit rectangle in view coordinates, or the area around selected elements plus a margin (default 500 mm). The model and undo stack are untouched, and the result reports the exact window so the AI can iteratively zoom into sub-regions.
- **Lossless DXF export with a Revit element map:** the new `export_view_dxf` tool exports a view (or sheet) to a millimeter DXF for exact geometry/annotation analysis, and writes a sidecar JSON that maps every DXF entity back to its Revit element id. The AI can measure, detect overlaps and correlate drawing entities with model elements without parsing raw DXF.
- **One knowledge tool instead of two:** `query_knowledge` is merged into `recall_knowledge` (add `rawSearch: true` for the old unranked audit search), and many tool descriptions/schemas were clarified so the AI uses them correctly on the first try.

## [1.5.1] - 2026-12-10

- **Installs work with any Windows user name:** if your user name contains non-ASCII characters (for example Cyrillic), the add-in manifest used to point at a corrupted DLL path and Revit MCP never loaded. The manifest is now written as proper UTF-8. Re-running the installer repairs an existing broken installation.
- **New application icon:** a BIM floor-plate emblem now appears on the installer, the updater, the tray notification, the Start-menu shortcut and the Revit ribbon button.

## [1.5.0] - 2026-12-08

- **Updates no longer need Revit:** checks run from a Windows scheduled task at sign-in and once a day. A clickable notification opens the updater.
- **You can see what is happening:** the updater shows download progress, SHA-256 verification, the Revit processes it is waiting for, and warns you not to turn off the computer.
- **Interrupted installs repair themselves:** if Windows shuts down mid-install, the next check re-verifies the cached installer and finishes the job.
- **Headless updates:** `RevitMCP.Cli.exe --update` checks from a terminal; add `--install` to download and apply, and `--wait` if Revit is open.

## [1.4.1] - 2026-12-08

- **Revit 2019-2024 loads reliably next to other add-ins:** the shared server library is now built for .NET Framework 4.8 instead of .NET Standard 2.0. A conflicting `netstandard.dll` loaded by another add-in could stop the Revit MCP pane from starting, which the AI client reported as a broken pipe or "no active Revit session".

## [1.4.0] - 2026-12-08

- **The right Revit, every time:** `inspect_model_file` reads the release a model was saved in without opening it, and `launch_revit` starts that release when it is installed. A model saved in a newer Revit is refused with the required release named instead of Revit's opaque error.
- **No accidental upgrades:** `manage_documents` refuses to open an older model in a newer Revit unless the agent passes `allowUpgrade: true`, and the agent is instructed to ask you first. An upgrade rewrites the format irreversibly and cuts off colleagues on the older release.
- **Clear answer when a release is missing:** the tools report what the model needs and what is installed, so the agent tells you instead of improvising.
- **Version check that never blocks a normal open:** an unreadable or unfamiliar header falls back to Revit itself.

## [1.3.0] - 2026-12-07

- **Family tooling for the AI:** the new `inspect_family` and `family_parameters` tools inspect an `.rfa` in one call and batch add, update, rename and remove parameters and formulas, or copy definitions from another family.
- **Risk-free trial runs:** `execute_csharp` with `dryRun` reports the changes and before/after measurements, then rolls everything back so the model stays untouched.
- **Start without an open document:** create a project or family straight from chat; `manage_documents` opens, activates, saves and closes documents.
- **Real API answers and actionable errors:** `revit_api_lookup` returns signatures from the running Revit, `describe_tool` returns exact tool schemas, and failed scripts come with a diagnosis and hints.
- **Targeted calls and formula checks:** `processId` routes a call to a specific Revit instance; formulas are validated against types and units, including Revit 2022+.

## [1.2.2] - 2026-12-03

- **Formatted release notes:** What's New cards in the Revit panel and updater now render headings, bullet points, bold highlights, and inline code cleanly.
- **Quieter updates:** After clicking Update, the updater window closes right away, shows a short Windows notification, and handles downloading and installing silently in the background once Revit is closed.

## [1.2.1] - 2026-12-02

- **Full RU / EN interface in Revit:** The entire Agent Activity pane — header, status bar, action cards, and selection buttons — now switches seamlessly between English and Russian with a single click in the pane header.
- **Russian documentation:** Added a complete Russian guide (`README.ru.md`) with setup instructions for all supported AI clients.

## [1.2.0] - 2026-12-02

- **Automatic updates inside Revit:** Revit MCP now quietly checks for new versions when Revit starts, without interrupting your work with pop-up windows.
- **Update banner & history:** When a new version is ready, a subtle banner appears in the Agent Activity pane. Click the version number at the bottom of the pane anytime to see what changed across the latest releases and switch between English and Russian.
- **Safe installation on exit:** After you click Update, the installer downloads and verifies itself, waits until you save your models and close Revit, installs silently, and shows a Windows notification when ready.

## [1.1.0] - 2026-12-02

- **Dimensions & spot elevations:** The AI assistant can now place linear and chain dimensions, dimension multiple elements in batches, and add spot elevations across Revit 2019–2027.
- **Readable dimension text:** Automatic overlap detection and text staggering keep tightly spaced dimensions clean and legible without manual cleanup.

## [1.0.1] - 2026-11-30

- **Smarter assistant memory:** The assistant automatically recalls your project rules and previously solved Revit quirks before running actions.
- **Cleaner knowledge base:** Duplicate or conflicting notes are detected and merged automatically so guidance stays accurate over time.

## [1.0.0] - 2026-11-20

- **First public release (Revit 2019–2027):** Connect AI assistants directly to running Revit sessions.
- **Model inspection & editing:** Query elements, inspect geometry and parameters, batch-edit parameters, export schedules, and capture view images.
- **Modeling & coordination:** Create walls, levels, grids, rooms, families, slabs with openings, beams, columns, area reinforcement, rebar, and check 3D clashes.
- **Live activity pane:** Watch every assistant action in real time, inspect results, and select modified elements directly in Revit.
