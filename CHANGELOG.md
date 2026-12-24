# Changelog

All notable changes to this project. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versioning follows [SemVer](https://semver.org/).

## [4.0.3] - 2026-12-24

### Changed
- **Unified `data\` and `cache\` storage layout (`McpStorageContext`)** — reorganized `%LocalAppData%\<McpName>\` into `bin\`, `data\` (`knowledge`, `tools`, `logs`, `sessions`, `settings.json`, `update-state.json`, `pending-install.json`, `activity.jsonl`), and `cache\` (`db`, `db-dumps`, `scripts`, `outputs`, `exports\dxf`, `exports\images`, `scratch`, `updates`). Added an automatic, idempotent, cross-process mutex-guarded migration (`MigrateLegacyLayout`) on startup so existing user lessons and settings move cleanly without overwriting newer data.
- **Removed `%TEMP%` dependency for caches & fixed multi-brand isolation** — moved `model.db` / `staging.db`, `db-dumps`, `scripts`, `outputs`, and default DXF/image exports from hardcoded `%TEMP%\RevitMCP\*` into `McpStorageContext.CacheDirectory` so different brands (`McpName`) no longer collide.
- **DraftCodeLab repository & update manifest URLs** — updated release/update manifest URLs and links to `DraftCodeLab/revit-mcp`.

### Added
- **Live activity progress & virtualized feed** — added progress reporting (`IRevitScriptContext.ReportProgress`, `ActivityEventPublisher.UpdateProgress`, `IpcRequestHelper.DispatchWithActivityAsync`) for scripts and `apply_changes` batches, plus MD3 virtualized feed and project selector styles in `RevitMCP.App`.

### Fixed
- **Clear Cache button in `RevitMCP.App`** — now accurately measures and clears the entire `cache\` directory (including `model.db`, exports, updates, and empty subdirectories) as well as any leftover pre-migration `%TEMP%` caches.
- **Uninstaller cleanup (`installer/RevitMCP.iss`)** — always removes `cache\` (and legacy `updates\`), and cleanly removes `data\` plus legacy root files when the user chooses not to keep data.

## [4.0.2] - 2026-12-23

### Changed
- **DraftCode rebranding & visual identity** — updated product branding to **DraftCode Revit MCP** across desktop app, Revit ribbon (`DraftCode` tab → `Revit MCP` panel), installer metadata, and READMEs (`@draftcodelab`).
- **Desktop App UI refresh (`RevitMCP.App`)** — applied the DraftCode dark navy/cyan/orange color palette (`#111725`, `#02DDF9`, `#FE6505`), added a custom frameless dark title bar with integrated version badge and native Windows window controls, and added a direct `@draftcodelab` Telegram channel link in the sidebar.
- **Vector-generated icons & social banner** — rebuilt `RevitMCP.ico` and `16/32/64 px` ribbon icons from a clean vector master (`design/icons/icon-master.svg`) and added a `1280×640` README/GitHub banner (`assets/banner.png`).

## [4.0.1] - 2026-12-23

### Fixed
- **Installer hang on "Closing applications"** — switched `installer/RevitMCP.iss` to `CloseApplications=no` with explicit `KillProcess` in both `InitializeSetup` and `ssInstall`, and updated `MainWindow.OnWindowClosing` in `RevitMCP.App` to minimize to tray only on explicit `WindowCloseReason.WindowClosing` (allowing installer / OS shutdown to exit cleanly without hanging).
- **Auto-cleanup of stale activity history** — `RevitMCP.App` now automatically prunes activity entries when a Revit instance closes, after a reboot (`ActivityFeedStore.PruneToProcesses`), or immediately when a document is closed in Revit (`AppControlCommands.DocumentClosed`), keeping the Activity feed focused strictly on currently open sessions and projects.

### Added
- **Unobtrusive update notifications** — `RevitMCP.App` now periodically checks for updates in the background, shows a native Windows toast notification once per new version (`LastNotifiedVersion`), displays a sidebar update badge, updates the tray menu item to `Install Update vX.Y.Z`, and adds a `Skip version` button.

## [4.0.0] - 2026-12-23

### Added
- **Standalone Revit MCP Desktop App (`RevitMCP.App`, Avalonia 11 + Material Design 3)** — replaces both the in-Revit `AgentActivityDockablePane` and `RevitMCP.Updater` with a modern, independent `.NET 8` desktop & system tray application (`TrayIcon` + single-instance `AppControlPipe`). Works without Revit running, launches automatically in the system tray, and can be raised from the Revit ribbon button.
  - **Activity & Project Filter:** cross-process `activity.jsonl` feed (`ActivityFeedStore`) with live push via `RevitMCP-App-Control`, project-level filtering by canonical `DocumentKey` (showing chips only for projects with activity), smart `Clear project` / `Clear all`, active Revit status tooltip, and IPC-powered `Select in Revit (N)` (enabled only when the matching project is currently active in Revit).
  - **One-click AI Apps setup (#5):** `AiClientConfigRegistrar` with auto-detection (`Connected` / `Not connected` / `Not installed`) and safe `.revitmcp.bak` config patching for 10 popular AI clients: Claude Desktop, Claude Code, Cursor, Antigravity, Windsurf, Gemini CLI, VS Code (Copilot), OpenCode, Codex (OpenAI), and DSH — available both in the Desktop App and via `RevitMCP.Cli connect`.
  - **Built-in Updates & Changelog:** real manifest check, download progress, SHA-256 verification, Revit-close wait, Windows Task Scheduler auto-checks, and embedded RU/EN release notes history sorted by `SemVersion`.
  - **Settings:** instant RU/EN language switching, `Code` / `Full` MCP tool profile switcher, tray & Windows autostart toggles, and temporary cache cleanup.
- **Direct CLI Tool Mode (#1)** — `RevitMCP.Cli` now supports direct subcommands without starting the MCP stdio server or loading all tool schemas into context: `RevitMCP.Cli tools [--json]`, `RevitMCP.Cli <tool-name> --help` (both `snake_case` and `kebab-case`), `RevitMCP.Cli <tool-name> [--param val | --json '<obj>'|@file|-] [--raw]`, and `RevitMCP.Cli connect [--list | <client> | --all]`.

### Changed
- **Headless `RevitMCP.Plugin`** — removed `AgentActivityDockablePane` and all in-Revit WPF/XAML localization overhead. The plugin now publishes activity via `ActivityEventPublisher` and exposes a single ribbon button (`OpenRevitMcpAppCommand`) that focuses or launches `RevitMCP.App`.
- **Installer & CI** — updated `build-installer.ps1`, `installer/RevitMCP.iss` (now checks for `.NET 8 Runtime`, installs `RevitMCP.App` to `bin\app`, enables tray autostart by default, and opens the AI Apps tab after interactive setup), and `.github/workflows/ci.yml`. Removed the legacy `RevitMCP.Updater` project.
- **Case-insensitive IPC parameter deserialization** — `IpcRequestHelper.TryParseParams` now uses `PropertyNameCaseInsensitive = true`.

### Tests
- Added `CliToolRunnerTests`, `AiClientConfigRegistrarTests`, and `ActivityAndAppControlTests`.

## [3.0.2] - 2026-12-23

### Fixed
- **Idle CPU / self-sustaining `Idling` storm (#35)** — `AgentActivityDockablePane.UpdateUiState` now returns early when UI state and document title are unchanged (and reuses frozen `SolidColorBrush` instances), and `RevitMcpApp.OnIdling` throttles main window title cache refreshes to at most once per second. Replaced the passive `StaleIdlingThreshold` busy rule with on-demand `WM_NULL` wake probing (`GetFreshSessionInfo` using `ManualResetEventSlim`) and added `RevitTaskDispatcher.WakeIdling` so read-only edit-mode tasks drain promptly without keeping idle Revit awake.
- **`sync_db` `AccessViolationException` on `PropertySetElement` (#38)** — `SyncDbHandler.ExportElementParameters` now skips `PropertySetElement` (Material Assets), whose `Parameter.StorageType` can raise native protected-memory violations in Revit 2019–2020, and wraps per-parameter reads in a defensive `try/catch` so a single broken parameter never aborts the entire SQLite export.

## [3.0.1] - 2026-12-23

### Added
- **Centralized MCP response output guard (`McpOutputGuard`)** — protects AI agent context windows from oversized MCP text payloads across all tools (`FormatMcpTextResult`, `ExecuteCSharpTool.FormatScriptResult`, `ExportViewImageTool`). Payloads exceeding 32,768 chars (configurable via `REVIT_MCP_MAX_OUTPUT_CHARS`) are spilled to `%TEMP%\RevitMCP\outputs\` with automatic cleanup (>3 days or >50 files) and replaced by a compact JSON envelope with head/tail previews, byte/char counts, and `savedTo` file path while preserving binary `image` content blocks.

### Tests
- Added `McpOutputGuardTests` (6 tests covering pass-through, JSON/text spill-to-file, UTF-16 surrogate-pair boundary safety, cleanup retention, and image-block preservation).

## [3.0.0] - 2026-12-22

### Added
- **SQLite Model Read-Model & Staged Apply architecture (`sync_db`, `query_sql`, `stage_sql`, `apply_changes`)** — introduces a three-tier hybrid workflow (SQLite analytics → Staged tabular writes → Roslyn C# modeling) registered in both `code` and `full` profiles (35 tools total, 21 in `code` mode). SQLite runs out-of-process inside `RevitMCP.Cli` (.NET 8) to avoid native `e_sqlite3.dll` conflicts inside `Revit.exe`; `SyncDbHandler` streams compact NDJSON dumps to `%TEMP%` (< 20 MB RAM) and `ModelDbStore` bulk-imports them in a single transaction.
- **Core schema & linked RVT models (schema v3)** — `meta`, `links`, `levels`, `elements` (instances + types with stable triple keys `row_id` / `unique_id` / `element_id` surviving SWC renumbering), `param_defs` (canonical `unit_type_id` / `guid`), `parameters`, `lookup_elements` (materials, phases, worksets), plus `v_types` and `v_element_params` (`owner_unique_id`). Supports scoped sync (`categories`, `activeViewOnly`, `includeParams`, wildcard `paramNames` like `ADSK_*`) and read-only linked Revit models (`includeLinks`, `linkNames`).
- **Modular Stage 5 extensions (opt-in flags on `sync_db`)** — `includeViews` (`views`, `sheets`, `viewports`, `schedule_instances`, `v_sheet_views`), `includeGeometry` (`geometry` coordinates & BoundingBox in mm, `spatial_elements` for Room/Space/Area status), and `includeRelations` (`element_relations`: host, super-component, group, assembly, `Room`/`FromRoom`/`ToRoom` by creation phase).
- **Safe staged tabular writes (`stage_sql` → `apply_changes`)** — isolated `staging.db` (`staged_param_updates`, `staged_type_changes`, `staged_deletes`) with `ATTACH 'file:model.db?mode=ro' AS model`, `sqlite3_set_authorizer`, and `v_staged_diff` ("before → after" preview). `apply_changes` enforces `doc_key` matching, strict order (`type_changes` → `param_updates` → `deletes`), unit/StorageType conversion, `WorksharingUtils.GetCheckoutStatus` guards, `onlyEmpty`, `dryRun`, `atomic`/`best_effort`, automatic safe batching (25 types / 500 params / 100 deletes), compact deduplicated warnings, live `AgentActivityDockablePane` reporting (`log_activity`), and immediate `model.db` updates.
- **Freshness check & lazy `DocumentChanged` delta sync (Stage 4)** — `DocumentChangeTracker` listens to `DocumentChanged`, `DocumentSaved`, `DocumentSynchronizedWithCentral`, and `DocumentReloadedLatest` (2021+) in memory (< 1 ms, 10k-element safety threshold). `sync_db` now skips export in ~1–5 ms (`syncMode: "up_to_date"`) when nothing changed (even across CLI/Revit restarts and local `Ctrl+S`), performs element-level incremental updates (`syncMode: "delta"`, ~25–40 ms) on local edits/deletions while preserving `row_id` and existing FKs, and automatically falls back to `full` sync when external central changes arrive via SWC or `Reload Latest`.

### Tests
- Added `ModelDbStage1Tests`, `ModelDbStage2Tests`, `ModelDbStage2BAnd3Tests`, `ModelDbStage4Tests`, and `ModelDbStage5Tests` (19 SQL pipeline tests), verified cross-version builds for R2019–R2027, and updated tool-roster assertions to 35 total / 21 in `code` profile.

## [2.2.0] - 2026-12-21

### Added
- **Out-of-process modal dialog management (`manage_dialogs`)** - new MCP tool (`action: "inspect" | "click"`, registered in both `code` and `full` profiles; 31 tools total, 17 shown in `code` mode) powered by Win32 UI inspection (`Win32RevitDialogInspector`, `RevitDialogWatcher`, `DialogButtonClassifier`). Works even while Revit's ExternalEvent/UI thread is blocked by a modal dialog. Automatically detects modal dialogs during long-running background jobs (`McpJobManager`) and `launch_revit`, surfacing `status: "modal_blocked"` with dialog titles, text, and button metadata. Safe informational dialogs can be dismissed directly, while dangerous buttons (`Delete`, `Save`, `Overwrite`, `Upgrade`, etc.) are flagged `isDangerous: true` and require explicit `confirmDangerous: true` after user consent.
- **Safe workshared model handling (`inspect_model_file` & `manage_documents`)** - `RevitFileInfoReader` now detects worksharing role (`non_workshared`, `central`, `local`) and central path directly from `.rvt` headers without Revit. `manage_documents` action `open` now refuses to open a central workshared model directly by default (`CENTRAL_MODEL_REQUIRES_MODE`) unless `allowDirectCentralOpen: true` is explicitly passed; instead, callers can pass `createLocal: true` (with optional `localPath`) to create and open a local copy via `WorksharingUtils.CreateNewLocal`, or use `detachMode` (`preserve_worksets` / `discard_worksets`). `DocumentInfo` now exposes `isDetached`, `worksharingRole`, and `centralModelPath`, and `ManageDocumentsResult` returns `localCopyPath`.
- **File-based script iteration & accurate line mapping in `execute_csharp`** - `execute_csharp` now accepts either inline `code` or a file path `scriptPath` (mutually exclusive). Every inline `code` call is automatically persisted to `%TEMP%\RevitMCP\scripts\` via `ScriptScratchStore` and its path is returned in `ExecuteScriptResult.scriptPath`, allowing agents to edit a failing script in place and re-run it via `scriptPath` instead of rewriting the whole script from scratch. `ScriptScratchStore` automatically cleans expired (>7 days) and excess (>50) `.cs`/`.csx` files strictly inside `%TEMP%\RevitMCP\scripts\` at server startup and at most once per hour, never touching external user files. `RoslynScriptEngine` now emits `#line` directives (preserving 1-to-1 line numbering even with custom `using` directives), reports 1-based mapped file/line/column compiler diagnostics, and emits Portable PDBs so runtime stack traces also point to the exact source file and line.

### Tests
- Added `DialogHandlingTests`, worksharing tests in `ModelFileVersionTests` and `DocumentToolingTests`, and `ScriptFileExecutionTests` (scratch store save/cleanup, `code`/`scriptPath` validation, Roslyn `#line` and Portable PDB line mapping, server instructions). Updated tool-roster assertions to 31 total / 17 in `code` profile.

## [2.1.0] - 2026-12-18

### Added
- **Two-phase UI task dispatch with fast fail (`RevitUiBusy`)** - `QueuedTaskDispatcher<TContext>` (used by `RevitTaskDispatcher`) separates start acquisition (`acquireTimeout`, default 5s) from execution. If Revit's UI thread does not become idle in time (or `ExternalEvent.Raise()` returns `Denied`/`TimedOut`), the task is atomically marked `Canceled` via `Interlocked.CompareExchange`, never runs as a ghost later, and immediately returns JSON-RPC `-32001` (`RevitUiBusy`) with an actionable English reason and `lastIdlingUtc` age.
- **Honest UI readiness & hang detection (zero extra document-event overhead)** - added `Starting` and `Busy` states plus `busyReason` and real `lastIdlingUtc` to `RevitSessionInfo` and `ping`. `RevitMcpApp` starts in `Starting` until `OnIdling` actually fires (so `launch_revit` waits until Revit is genuinely ready). On every status query it checks: `IsExecuting` → `Processing`, `!_hasSeenIdling` → `Starting`, Win32 `IsWindowEnabled(hWnd) == false` → `ModalActive`, Win32 `SendMessageTimeout(hWnd, WM_NULL, SMTO_ABORTIFHUNG, 100ms) == 0` → `Busy`, and stale `lastIdlingUtc > 10s` → `Busy`.
- **Non-blocking IPC and MCP transport with cancellation** - `NamedPipeIpcServer` now accepts `MaxAllowedServerInstances` concurrently and dispatches requests asynchronously per session with `cancel_request` support. `RevitMcpClient` uses a background receive loop with request-ID demultiplexing (`ConcurrentDictionary`) and fire-and-forget cancellation. `RevitSessionRouter` pools per-pipe clients under a `SemaphoreSlim` so a busy Revit instance never blocks another open Revit. `McpServer` processes `stdin` concurrently with thread-safe `stdout` writes and handles `notifications/cancelled`.
- **Hybrid background jobs (`get_job_status` / `cancel_job`) and `notifications/progress`** - `McpJobManager` runs calls synchronously up to 25s; longer operations (opening/creating/upgrading large projects, heavy scripts) automatically promote to background jobs returning `{ status: "running", jobId, toolName, elapsedSeconds, hint }` instead of timing out. Added `get_job_status(jobId, waitSeconds?)` and `cancel_job(jobId)` (registered in both `code` and `full` profiles; 30 tools total, 16 shown in `code` mode), plus periodic `notifications/progress` when a client passes `_meta.progressToken`.
- **Clear AI guidance for long Revit operations** - `initialize` instructions, `RevitUiBusy` hints, and background job hints explain in English that pauses up to ~10 minutes on large models (opening, creating, saving, upgrading, synchronizing) are normal, instructing agents to poll `ping`/`get_job_status` instead of restarting Revit.

### Fixed
- **IPC `ping` deadlock when Revit UI thread is busy** - `RevitMcpApp.GetCurrentSessionInfo()` previously read `Process.GetCurrentProcess().MainWindowTitle` from background IPC threads, which sends a synchronous Win32 `WM_GETTEXT` message and blocks until the Revit UI thread unfreezes (caught live on two Revit 2023 instances during a 45s/60s operation). Main window handle and title are now cached exclusively on the UI thread (`RefreshMainWindowCacheOnUiThread`), making `ping`, `get_session_info`, and `RevitUiBusy` checks wait-free.
- **Torn NDJSON frames on cancellation** - `NdJsonStreamWriter.WriteMessageAsync` now writes and flushes a complete JSON line atomically once `_writeLock` is acquired.

### Tests
- Added `TimeoutResilienceTests` covering `QueuedTaskDispatcher` (`acquireTimeout`, ghost-execution prevention, `Denied` handling), concurrent Named Pipe demultiplexing and cancellation in `RevitMcpClient`, non-blocking `McpServer` (`ping` during slow call, `notifications/progress`, `notifications/cancelled`), and `McpJobManager` / `get_job_status` / `cancel_job`. Updated tool-count assertions to 30 total / 16 in `code` profile (361 tests total).

## [2.0.0] - 2026-12-16

### Breaking Changes
- **Code Mode (`code` profile) is now the default tool profile** - `tools/list` now advertises **14 core/session/knowledge/UI tools** (`execute_csharp`, `describe_tool`, `manage_documents`, `export_view_image`, `revit_api_lookup`, `ping`, instance tools, and knowledge tools) and hides 14 individual Revit-backed model tools behind the in-script `Tools` facade inside `execute_csharp`. This cuts tool-schema prompt overhead and guides agents to batch multi-step Revit workflows into a single `execute_csharp` round-trip. All 28 tools remain registered internally (so `describe_tool` and direct `tools/call` still work), and users who prefer the classic 28-tool list can switch back anytime with `RevitMCP.Cli.exe --set-profile full`, `REVITMCP_TOOL_PROFILE=full`, or `--profile full`.

### Added
- **In-script `Tools` facade (`IRevitToolsFacade`) in `execute_csharp`** - all 16 Revit-backed model tools are now directly callable inside C# Roslyn scripts as `Tools.<Method>(new <Request> { ... })` or dynamically via `Tools.Call<TResult>("tool_name", new { ... })` with strict `JsonUnmappedMemberHandling.Disallow` validation. Backed by a unified `PluginCommandRegistry`, every script call records a structured `toolCalls[]` execution trace, deduplicates `affectedElementIds`, propagates Revit warnings, automatically nests open transactions via `SubTransaction` (`RevitTransactionHandle`), supports soft (`ThrowOnError = false`, default) and fail-fast (`Tools.ThrowOnError = true` / `Tools.CallOrThrow(...)`) modes, and emits MCP `image` content blocks for `Tools.ExportViewImage` without leaking raw Base64 into JSON text.
- **CLI tool profiles & persistent settings** - added `--profile <full|code>`, `--set-profile <full|code>`, `--show-profile`, and `REVITMCP_TOOL_PROFILE` environment override, persisted in `%LocalAppData%\RevitMCP\settings.json` (resolution priority: `--profile` → `REVITMCP_TOOL_PROFILE` → `settings.json` → `code`).
- **Reflected C# DTO shapes in `describe_tool`** - `describe_tool` attaches `csharpFacade` (`method`, `callExample`, `typedExample`, `requestType`, `resultType`, `requestShape`, `resultShape`) for all 16 facade tools, including nested DTOs and `[JsonPropertyName]` JSON aliases.
- **`manage_dimensions` upgrades (`source: "edge"`, `direction: "aligned"`, `CurtainWall` auto-resolution)** - added `source: "edge"` to snap to view-perpendicular linear corner edges (eliminates helper `ReferencePlane` workarounds on miter-joined walls and angled facades), explicit `direction: "aligned"` with `lineStartUvMm`/`lineEndUvMm` or `lineStartMm`/`lineEndMm` for arbitrary angles, automatic `CurtainWall` mullion/panel face & edge extraction, and pre-commit `reference_plane` visibility & perpendicularity checks with actionable error hints.
- **`manage_documents` `action: "edit_family"`** - opens a loadable family from a project by `familyName` or `familyId` (`Family`, `FamilySymbol`, or `FamilyInstance`), either activated as a tab in the Revit Family Editor UI via a scratch `.rfa` copy (`activate: true`, default) or kept in memory with zero disk writes (`activate: false`).

### Fixed
- **`SmartFailuresPreprocessor` silently rolled back transactions after resolving errors** - when `failuresAccessor.ResolveFailure(...)` resolved a recoverable `Error`-level failure, returning `FailureProcessingResult.Continue` caused Revit to roll back the entire transaction; it now returns `FailureProcessingResult.ProceedWithCommit` (with a 3-attempt loop guard) so valid elements stay committed while Revit resolves/removes only the failing element.
- **Silent commit rollback reporting across mutating handlers** - `ManageDimensionsHandler`, `CreateElementsHandler`, `TransformElementsHandler`, `ManageParametersHandler`, `VisualOverrideHandler`, and `RevitScriptContext` (`WithTransaction` / `WithTransactionGroup`) now verify `TransactionStatus.Committed` and post-commit element survival instead of returning false `Success = true` with ghost element IDs.
- **`RevitScriptContext.UseDocument(doc)` ignored when a project was open** - `_preferredDocument` now takes priority over `ActiveUIDocument?.Document`, enabling `Tools.InspectFamily` / `Tools.FamilyParameters` on in-memory `EditFamily` documents while the host project stays active; `WithTransactionGroup` also safely nests via `WithTransaction` when `Doc.IsModifiable` is already true.
- **MCP schema ↔ DTO contract mismatches** - `transform_elements` now accepts schema-advertised `translation`, `rotationAxisOrigin`, and `rotationAxisDirection` alongside `dx`/`dy`/`dz`/`axisOrigin`/`axisDirection`; `export_view_image` adds `saveToDisk` (saving to `%TEMP%\RevitMCP_Images\...` when `outputPath` is omitted) and `viewName`; `visual_override` and `manage_selection` element/view IDs migrated from `int` to `long` for Revit 2024+ 64-bit IDs; `ManageParametersHandler` returns `Success = false` when `TotalUpdated == 0`.
- **Roslyn scripting reliability** - `Context` is now strongly-typed (`IRevitScriptContext` instead of `dynamic`, eliminating `CS1977` with lambdas), and `IsAllowedScriptReference` filters loaded host AppDomain assemblies to avoid `CS0433` conflicts with third-party Revit add-ins (e.g., `ModPlus.Newtonsoft.Json`).

### Tests
- 347 unit tests including recursive `InputSchema` ↔ Request DTO contract validation across all 16 model tools, Roslyn typed/dynamic `Tools` facade execution, profile resolution/filtering, `edit_family`, and `aligned`/`edge` dimension schemas.

## [1.6.0] - 2026-12-11

### Added
- **`export_view_dxf` tool** - lossless 2D export of a view (or sheet) to an ASCII DXF file in millimeters (`DXFExportOptions.TargetUnit = Millimeter`), so the agent can analyze exact geometry and annotations with scripts (e.g. ezdxf) instead of pixels: annotation-overlap detection, distance measurement, layer/entity extraction. Returns the saved file path and size, not the content; default path `%TEMP%\RevitMCP_Dxf\<viewId>_<viewName>.dxf`, custom `outputPath` supported. **Coordinate frame:** Revit writes the DXF in the project's world coordinates (mm, origin at the internal origin point) projected onto the view plane — not the view's local UV frame; the result reports `dxfOriginUvMm` so callers map DXF→view-UV via `U = X + dxfOriginUvMm.u`, `V = Y + dxfOriginUvMm.v` (verified on a 45°-rotated section: the frame is fixed and independent of the crop). Optional crop window (`cropUvMm` or `cropElementIds` + `cropMarginMm`, same UV-mm frame as `manage_dimensions`) reuses the shared `ViewCropExporter` (temporary view duplicate inside a rolled-back transaction group — model and undo stack untouched); crop only **culls** elements fully outside the window (intersecting geometry is exported untrimmed, datum/annotation extents adapt to the crop) and does not shift the coordinate frame; sheets export whole only, perspective 3D and non-printable views are rejected with clear errors, crop during sketch edit / modal dialogs is refused. `export_view_image` crop logic was refactored onto the same shared helper. Tests: DXF DTO camelCase roundtrip + defaults, result roundtrip incl. `dxfOriginUvMm` (325 tests total).
- **DXF→Revit element map sidecar for `export_view_dxf`** - Revit natively embeds element ids in every exported DXF entity as XDATA under the registered app id `REVIT` (flag `1`→ElementId, `5`→typeId, `2`→categoryId [negative = BuiltInCategory], `3`→annotationElementId; INSERT block names also embed an id). The tool now parses that XDATA and writes a ready-to-use sidecar `<dxfName>.elements.json` next to the DXF, and reports `elementMapPath` / `entityCount` / `elementCount` in the result. Each entry maps a DXF entity (by handle, group code 5) to its `elementId` / `typeId` / `categoryId` / `blockName`, so the agent can correlate DXF geometry with Revit elements and pass `elementId` straight to `query_elements`, `manage_parameters`, `inspect_element_geometry`, `manage_dimensions`, `manage_selection`, … — no raw-DXF group-code parsing required. The sidecar is self-documenting (a `howTo` field + `xdataFlags` legend + `dxfOriginUvMm` for DXF→view-UV conversion), so it works for any user/agent without external knowledge. Map generation is best-effort: a failure leaves `elementMapPath` null but never fails the DXF export. Parsing is pure text/JSON (`DxfElementMapReader`, no Revit API) and unit-tested. Tests: XDATA parse (ids, block name, ENTITIES-only section filtering, missing-XDATA nulls), build counts, sidecar JSON camelCase/null-omission roundtrip, result field roundtrip.
- **Crop-window export in `export_view_image`** - the agent can now export a zoomed-in region of a view instead of the whole drawing: `cropUvMm` (explicit window in view UV coordinates, mm — same frame as `manage_dimensions` `ViewFrameInfo`) or `cropElementIds` + `cropMarginMm` (default 500 mm, union of element bounding boxes projected into the view). The plugin duplicates the view with detailing inside a transaction group, applies the crop box to the duplicate, exports it with `FitToPage` (true zoom: lineweights and annotations preserved) and rolls the group back — the model and undo stack are untouched. The result echoes `cropped` / `cropUvMm` so the agent can iteratively zoom into sub-regions. Sheets and perspective 3D views are rejected with a clear error; crop requests during sketch edit mode / modal dialogs are refused instead of hanging. Tests: crop DTO camelCase roundtrip, margin default, result crop echo.

### Changed
- **`query_knowledge` merged into `recall_knowledge`** - the two knowledge-lookup tools overlapped (raw substring search vs ranked recall). `recall_knowledge` now covers both: default mode is the ranked, version/status-filtered recall; `rawSearch=true` reproduces the former `query_knowledge` audit search (unranked substring over topic/category/content, full bodies, includes archived/superseded/conflicted, empty `task` lists everything, `categories` becomes a substring filter). `QueryKnowledgeTool` / `QueryKnowledgeRequest` removed; native tool count 29 → 28. MCP instructions, README (EN/RU), living specification and the roster test updated.
- **Tool descriptions/schemas polished for self-sufficiency** - so a knowledge-free agent uses each tool correctly without trial and error: `execute_csharp` documents the injected `knowledge` envelope + `recall_knowledge`/`record_lesson` workflow; `select_revit_instance` cross-references `list_revit_instances` and per-call `processId`; `manage_parameters` states it edits project element instances and points to `family_parameters` for family definitions; `inspect_model_file` lists the `unknown_version` recommendation; `query_elements` `boundingBox` and `inspect_element_geometry` state the project (world) mm frame; `create_elements`/`transform_elements` state the mm project frame, the absence of `dryRun`, and cross-reference `query_elements`; `manage_selection` notes it acts on the active view; `family_parameters` `copy.from` drops the unsupported `processId` field.

### Removed
- **BIM-Map subsystem** - `get_bim_map`, `search_bim_map`, `rebuild_bim_map` and `manage_cache` tools, the plugin indexer and IPC handlers, the Shared SQLite layer (`BimMapDatabase`, `CacheCleaner`) and `Stage4Tests`. Real-project evidence showed the cached map was never the agent's analysis path: zero map-tool calls across the OpenCode history, a permanently empty `links` list, no invalidation on model changes and an empty parameter index, while live `execute_csharp` / `query_elements` answered every question from fresh data. Model analysis now relies exclusively on live tools. The `Microsoft.Data.Sqlite` / `SQLitePCLRaw` dependencies and the native `e_sqlite3.dll` resolution hook were removed with it (28 native tools remain after the `query_knowledge` merge). Orphaned `%LocalAppData%\RevitMCP\models\*.db` files can be deleted manually.

### Fixed
- **`outputPath` argument silently ignored in `export_view_image`** - the MCP schema advertises `outputPath`, but the DTO property `OutputFilePath` never matched it under camelCase deserialization, so a custom destination path was dropped (and the image was only returned as Base64). Both export DTOs now carry `[JsonPropertyName("outputPath")]`; `export_view_dxf` binds it from the start.
- **`inspect_schema` `sections` enum rejected `'all'`** - the description told callers to use `'all'` and the handler supports it, but the schema enum omitted it, so schema-validating clients rejected the value. `'all'` added to the enum; a stray comma in the `category` description fixed.
- **`visual_override` required `elementIds` for reset actions** - `reset_isolate` / `reset_temporary_isolate` reset the whole view's temporary hide/isolate mode and ignore `elementIds`, yet the schema marked it required. `required` is now `["action"]`, `elementIds` is documented as required for all other actions, and the `reset_temporary_isolate` alias (already accepted by the handler) is added to the enum and description.
- **`export_view_image` advertised a dead `dpi` parameter** - the handler always exports with `FitToPage` + `PixelSize` (hardcoded 150 DPI) and never read a DPI value (the request DTO has no such property). The misleading `dpi` parameter was removed; `pixelSize` is documented as the sole size control (longest dimension).
- **`query_elements` `fields` description overstated the options** - only `'boundingbox'` is honored; `id`/`category`/`typeName`/`familyName`/`level` are always returned and parameters are governed by `includeParameters`/`parameterNames`. The schema now enums `["boundingbox"]` and explains the rest.
- **`create_elements` / `manage_dimensions` schema gaps** - `familyInstance` gained an object description (identify by `familySymbolId` or `familyName`+`typeName`; `location` vs `startPoint`/`endPoint`) and `structuralType` documents `'Unknown'`; `transform_elements` rotation-axis components and `manage_dimensions` `positionUvMm`/`positionMm`/`reset` gained descriptions stating the coordinate frame and precedence (`reset` > `positionMm` > `positionUvMm` > `offsetUvMm`).

## [1.5.1] - 2026-12-10

### Fixed
- **Add-in fails to load when the Windows user name contains non-ASCII characters (e.g. Cyrillic)** - the installer wrote `RevitMCP.addin` with Inno Setup's `SaveStringToFile`, which encodes text in the system ANSI code page while the manifest declares `encoding="utf-8"`. A Cyrillic user name in the `<Assembly>` path (`%LocalAppData%\RevitMCP\bin\<year>\RevitMCP.Plugin.dll`) became `?` characters on non-Russian system locales or invalid UTF-8 bytes on Russian ones, so Revit could not resolve the DLL. The manifest is now written as real UTF-8 without BOM via `WideCharToMultiByte(CP_UTF8)`, and the path is XML-escaped (`&`, `<`, `>`). Re-running the fixed installer repairs an existing broken manifest.

### Added
- **Application icon** - a BIM floor-plate stack emblem (`design/icons/icon-master.png`) is now embedded everywhere: the setup executable (`SetupIconFile`), `RevitMCP.Updater.exe` and `RevitMCP.Cli.exe` (`ApplicationIcon`), the updater window, tray balloon and Start-menu shortcut, and the Revit ribbon button (regenerated `Resources/icon16/32/64.png`). `design/icons/build-ico.ps1` and `build-pngs.ps1` regenerate the `.ico` (16-256 px) and the PNG sizes from the master.

## [1.5.0] - 2026-12-08

### Added
- **Updates without Revit** - `RevitMCP.Cli.exe --update` checks the release manifest headlessly (exit code 2 when a newer release exists), and `--update --install` downloads the installer, verifies its SHA-256 and starts the silent in-place update. The command refuses to install while Revit is running (exit code 3) unless `--wait` is passed, because the plugin DLLs are locked; it reuses the manifest URL and title from `bin\updater\update-config.json` and the shared update state helpers. The installer now also creates a Start-menu **Revit MCP Updater** shortcut, so the existing WPF updater is reachable without opening Revit.
- **Scheduled update checks** - the installer registers a per-user Windows Task Scheduler job (`<McpName> Update Check`) that runs `RevitMCP.Updater.exe --background` at sign-in and once a day. Revit no longer has to be running for a check; the plugin only reads `update-state.json` and renders the banner. Uninstall removes the task.
- **Visible download and install progress** - the updater window shows the release notes first, then bytes, percent, SHA-256 verification, "close Revit to continue" with the running PIDs and an "Installing..." phase. `ShutdownBlockReason` warns Windows during the critical copy; Inno shows its own progress afterwards.
- **Self-repair after an interrupted install** - `pending-install.json` is written before the installer starts and cleared only after the installed files report the target version. If the power goes out, the next scheduled check re-verifies the cached installer and silently repairs the installation, or notifies that the installer must be downloaded again.
- **Clickable update notification** - a toast outside Revit opens the updater; it is shown at most once per version per 24 hours.
- Tests: `UpdateTaskDefinitionTests`, `InstalledVersionProbeTests`, `PendingInstallStoreTests`, `UpdateProgressTextTests`; 317 tests total.

### Changed
- The Revit plugin no longer launches background update checks on startup.

### Fixed
- **Add-in load failures on Revit 2019-2024 when other add-ins preload `netstandard.dll`** - `RevitMCP.Shared` is now built for both `netstandard2.0` and `net48` in the `R2019`-`R2024` configurations. Revit loads add-ins into its own .NET Framework AppDomain; a conflicting `netstandard.dll` loaded by another add-in made type resolution fail with `Could not load type 'System.IO.Stream' from assembly 'netstandard, Version=2.0.0.0'`, so the plugin never started its named-pipe server and the CLI reported a broken pipe. The plugin now consumes the `net48` build, while the CLI and tests keep `netstandard2.0`; Revit 2025+ is unchanged. Verified across all nine plugin configurations and the full test suite.
- **Installer startup crash in the originally published 1.5.0 build** - the Inno Setup script imported `ShutdownBlockReasonCreateW` from `user32.dll`, but Windows exports this API without the `W` suffix, so the setup aborted with `Runtime error (at -1:0): Cannot Import dll: <utf8>user32.dll` before any window appeared. The 1.5.0 installer binaries were re-published on 2026-12-09 with the corrected import (`ShutdownBlockReasonCreate`); the version number is unchanged.
- **Update task registration refused on non-admin accounts** - the logon trigger was emitted without `<UserId>`, which means "any user's logon" and Windows rejects it for standard accounts (`schtasks /Create` exits with "Access is denied"), so the scheduled check silently never appeared. The trigger is now scoped to the installing user's SID. Fixed in the same 2026-12-09 re-publish.

## [1.4.1] - 2026-12-08

### Fixed
- **Add-in load failures on Revit 2019-2024 when other add-ins preload `netstandard.dll`** - `RevitMCP.Shared` is now built for both `netstandard2.0` and `net48` in the `R2019`-`R2024` configurations. Revit loads add-ins into its own .NET Framework AppDomain; a conflicting `netstandard.dll` loaded by another add-in made type resolution fail with `Could not load type 'System.IO.Stream' from assembly 'netstandard, Version=2.0.0.0'`, so the plugin never started its named-pipe server and the CLI reported a broken pipe. The plugin now consumes the `net48` build, while the CLI and tests keep `netstandard2.0`; Revit 2025+ is unchanged. Verified across all nine plugin configurations and the full test suite (287 tests).

## [1.4.0] - 2026-12-08

### Added
- **Version-aware opening** - new `inspect_model_file` tool reads the Revit release a `.rvt`/`.rfa`/`.rte`/`.rft` was last saved in straight from its `BasicFileInfo` stream: a small OLE compound-document reader in Shared (regular FAT and mini-stream chains, UTF-16 text at an arbitrary byte offset), so no Revit instance is needed and the model is never opened. It also returns the build stamp, worksharing flag, central path, `installedVersions` (Program Files scan plus the uninstall registry), `runningInstances`, `matchingRunningProcessId`, `matchingInstalledVersion`, `upgradeRequired`, a `recommendation` (`open_in_running_instance`, `launch_revit`, `confirm_upgrade`, `cannot_open`, `unknown_version`) and a human-readable `message`.
- **`launch_revit` tool** - starts a requested installed release detached, verifies that the Revit MCP add-in manifest exists for it, waits for the session to register in `SessionRegistry` (default 120 s) and returns the `processId` to use with `manage_documents`; `alreadyRunning: true` when that release is already open. Missing release and missing add-in produce an error that names the installed releases.
- **Opening guard** - `manage_documents` action `open` now reads the file header first: a model saved in a newer Revit fails with `FILE_NEWER_THAN_HOST` instead of Revit's opaque message, and a model saved in an older Revit fails with `UPGRADE_REQUIRES_CONFIRMATION` unless `allowUpgrade: true`. An upgrade is framed as a last resort that needs the user's explicit consent: the guard is a default refusal, not a hard block, and `save`/`save_as`/`sync_with_central` are not re-checked, so the rule is carried by `initialize.instructions`, the tool descriptions and both READMEs. Results report `savedInVersion`, `savedInBuild`, `openedWithUpgrade` and `versionCheckError`; unreadable headers do not block the open.
- Tests: `ModelFileVersionTests.cs` builds synthetic compound files (mini stream and regular FAT) and covers header parsing, alignment, version comparison, installed-release discovery, the `allowUpgrade` schema and local-only registration of the two new tools (32 tools, 285 tests).

### Removed
- Obsolete design documents that duplicated the code or the living specification: the architecture essay, deployment guide, tool roster, testing matrix, agent-memory target-state spec, dimensions work log, structural-primitives plan and custom-install design note. The living specification, the API introspection spec and the release notes remain.

### Changed
- `initialize.instructions` now require `inspect_model_file` before opening a model: open it in the release it was saved in (using the matching `processId` or `launch_revit`), and never upgrade it without explicit user permission. The `manage_documents` and `list_revit_instances` descriptions say the same.
- The living specification now describes shipped behavior: current version, actual knowledge-base storage and lifecycle (`recall_knowledge`, `knowledge_health`, `consolidate_knowledge`), 32 tools and 285 tests; the never-implemented dynamic-tool stage was dropped.
- `CONTRIBUTING.md` no longer quotes the 101-test snapshot; the installer example uses 1.4.0.
- Release metadata is current: `build-installer.ps1` reads the default version from `Directory.Build.props`, the installer and issue-template examples show 1.4.0, the README lists OpenCode and the full Revit 2019-2027 range, and the GitHub description/release notes were refreshed.

## [1.3.0] - 2026-12-07

### Added
- **Document control** - `manage_documents` gained `activate` and an `open` flag `activate`; opening a file that is already open now activates that document instead of reopening it, and the result reports the real `isActive` state. `documentTitle` targets an already-open document for `save`, `save_as`, `close` and `sync_with_central`. Closing the active document activates another open document first. Documents that have never been saved have no file path and cannot be activated; save them with `save_as` first.
- **Work without an open document** - Revit can now be driven when zero documents are open. `manage_documents` gained `new_project` and `new_family` (optional `templatePath`, `savePath`, `units`), which create and save the first document to `%LocalAppData%\RevitMCP\scratch` unless a path is given; `list` explains the empty state instead of failing. `execute_csharp` no longer needs an active UI document: `context.Doc` falls back to the first open non-linked document, and `context.UseDocument(doc)` selects a document created inside the script (`App.Application.NewProjectDocument(...)` / `NewFamilyDocument(...)`) before `WithTransaction`. Tool descriptions and `initialize.instructions` describe the recovery path.
- **Per-call instance routing and tool discovery** - every Revit-backed tool accepts an optional `processId` that targets one Revit process for that call and leaves the sticky `select_revit_instance` choice unchanged. The new `describe_tool` tool returns the description and full input schema of one or more tools (`name` or `names`) in the same shape as `tools/list`, including the `processId` parameter (30 native tools total).
- **`execute_csharp` dry run** - `dryRun: true` applies the script and rolls everything back. The plugin wraps the call in a transaction group, so transactions opened by the script itself are undone as well as those opened through `context.WithTransaction`. The response reports `dryRun`, `rolledBack`, `changes[]` (added/modified/deleted elements with class, name and category; modified ones are the ids the script passed to `AddAffectedElements`; the list is capped at 200 with `changesTruncated`) and before/after `measurements[]`: `elementCount`, `formVolume` in m3 (sum of form solids), `pathLength` in mm (sum of curve elements) and every family parameter value or formula that changed, formatted exactly as `inspect_family` formats it. `rolledBack` is true once the group is undone; `changes[]` and `measurements[]` show whether the script touched anything. A dry run omits `affectedElementIds` because the rollback leaves nothing to select; the ids remain in `changes[]`. Document lifecycle (open, close, save, sync) stays in `manage_documents`, which runs without a transaction: Revit forbids those calls while a transaction group is open.
- **Family tooling** - new `inspect_family` and `family_parameters` MCP tools (30 native tools total). `inspect_family` returns a read-only structured snapshot of the active `.rfa`: parameters (data type/spec, reporting, formula, shared GUID, value), family types, dimensions with references resolved to element and `refType` plus `isGeometric`, reference planes, adaptive reference points, curve elements (reference lines with point ids and arc radius) and forms (volume, surface area) - one call instead of hand-written `execute_csharp` dumps. `family_parameters` is the batch editing counterpart: `list`, `add` (family, shared and per-type values), `update` (current type or a map of type name to value), `rename` and `remove` (returns dependent formulas/dimensions and requires `force`). The whole batch runs in one transaction, supports `onError: rollback|continue` and `dryRun`, converts units through `RevitUnitConverter`, and resolves data types and groups from the running Revit assembly (no hand-written lists; `ParameterType` on 2019-2021, `ForgeTypeId` specs on 2022+). `family_parameters` also owns formulas through `set_formula` (an empty string clears it): a shared analyzer checks parameter names (case-sensitive), function names and arity, operators (`!=`, `>=`, `<=` are rejected with workarounds), units and dimensions, then Revit's own `SetFormula` is the oracle; on rejection the failing subexpression is localized on a temporary parameter inside a rolled-back subtransaction. `copy` imports parameter definitions from another family (an open document or a saved `.rfa`, opened and closed around the read) in the same transaction: shared parameters are re-resolved by GUID, `matchBy: guid|name` decides what counts as existing, `include`/`exclude` accept `*`/`?` wildcards, built-in and reporting parameters are skipped, and formulas are applied after all adds - a formula that cannot be applied leaves the parameter copied with a warning. `FamilyParameter.Definition` is now typed as `Definition`, so `dataType` and `group` also resolve for shared parameters.
- **Revit API introspection** - new `revit_api_lookup` MCP tool. It reflects over `RevitAPI`, `RevitAPIUI`, `RevitAPIIFC` and related assemblies loaded in the running Revit process and reads the XML documentation shipped next to them. Returns real C# signatures and overloads, `[Obsolete]` messages, enum values (capped and pageable), XML summaries, parameter docs and documented exceptions. No open document is required; the tool never executes Revit API members and does not touch the UI thread.
- **Deterministic failure diagnosis** — a failed `execute_csharp` now returns a top-level `diagnosis` object: error class, API member extracted from the stack or compiler message, the reflected signature and documented exceptions, targeted hints (open transaction, unbound curve, failure mode, `ElementId` versioning, overload mismatch), suggestions for misspelled members and a ready-to-record lesson draft. Nothing is written to memory automatically.

### Changed
- `initialize.instructions` now tell the agent to call `revit_api_lookup` before writing code for an unfamiliar type, member or overload instead of guessing the API, to use `execute_csharp` with `dryRun: true` to try a change without keeping it, to pass `processId` for a one-call instance override, to use `manage_documents` for switching and targeting documents and for creating the first document when none is open, and to call `describe_tool` when a tool schema is unclear.
- `execute_csharp` dry runs now enumerate elements through filtered collectors (`WhereElementIsNotElementType()` plus `WhereElementIsElementType()`), so `elementCount` and `changes[]` are populated on Revit 2019-2023; an unfiltered collector there throws and previously left the snapshot silently empty. The script globals also expose `AddAffectedElements` (`ElementId` and `long` overloads) as a shorthand for `context.AddAffectedElements`.
- `family_parameters` `set_formula` rejects a type parameter formula that references instance parameters before calling Revit and names them, instead of surfacing Revit's opaque "invalid formula string".

### Fixed
- Formula dimension detection now understands namespaced AEC spec ids such as `autodesk.spec.aec:length-2.0.1`. On Revit 2022+ `set_formula` now validates units and reports the result type ("a Length") instead of "an unknown type".

## [1.2.2] - 2026-12-03

### Added
- Lightweight WPF `MarkdownText` renderer (`src/Localization/MarkdownText.cs`) formatting headings, bullet lists, bold text, and inline code inside `AgentActivityDockablePane` and `RevitMCP.Updater`.

### Changed
- Clicking **Download & Install** in `RevitMCP.Updater` now hides the window immediately, shows a Windows system notification, and downloads/installs silently in the background once all `Revit.exe` instances close.

## [1.2.1] - 2026-12-02

### Added
- `README.ru.md` with complete Russian setup, client configuration, and tools documentation, cross-linked from `README.md`.
- Full RU/EN localization of `AgentActivityDockablePane` (header, status bar, activity feed cards, and live `RU / EN` switcher in the pane header) and Revit ribbon/pane registration.

### Changed
- Refactored WPF UI localization in `RevitMCP.Plugin` and `RevitMCP.Updater` to shared `ResourceDictionary` files (`Strings.en.xaml`, `Strings.ru.xaml`) with `{DynamicResource Loc.*}` bindings and automated key/placeholder parity tests.
- Dynamic multi-language discovery in `scripts/generate-update-manifest.ps1` (`docs/whats-new/*.md`).
- Simplified GitHub Releases to publish only `RevitMCP-Setup-<version>.exe` and `update-manifest.json` (removed redundant per-version zip archives).

## [1.2.0] - 2026-12-02

### Added
- Automatic updates via standalone thin client `RevitMCP.Updater.exe` (`net48` WPF, no Start Menu shortcut or Revit ribbon clutter).
- Silent background update check triggered on `RevitMcpApp.OnStartup` (throttled every 12 hours, direct `releases/latest/download/update-manifest.json` fetch without GitHub API rate limits, SHA-256 installer verification).
- Non-intrusive update banner and update history panel inside `AgentActivityDockablePane` showing changes across single or multi-version jumps, manual update check, and auto-check toggle.
- Silent Inno Setup upgrade after all `Revit.exe` instances close, followed by a native Windows post-install notification (`--post-install`) and automatic cleanup of cached installers.
- `scripts/generate-update-manifest.ps1` and `update-manifest.json` asset publishing in `.github/workflows/release.yml`, with configurable `-UpdateManifestUrl` for forks.

### Fixed
- `installer/RevitMCP.iss`: immediately abort in `WizardSilent()` mode if `Revit.exe` is still running instead of looping on suppressed `MsgBox`.

## [1.1.0] - 2026-12-02

### Added
- `manage_dimensions` MCP tool (26 native tools total): linear and chain dimensions, batch dimensioning, spot elevations, 2D overlap detection, and `autoStagger` text placement (compatible with Revit 2019–2027).

## [1.0.1] - 2026-11-30

### Added
- Agent memory layer: `execute_csharp` now returns a `knowledge` envelope with the canonical rules and the lessons that match the submitted code or the failure text, so the agent no longer has to remember to search its own notes.
- `recall_knowledge` — explicit retrieval by task description, error text, category and Revit version, with char budgets.
- `record_lesson` v2: structured fields (`appliesWhen`, `symptoms`, `cause`, `rule`, `codeRef`), duplicate gate (`needs_resolution`), explicit `mergeInto`, conflict detection (`conflict`, both entries leave Canon) and `distinctReason`.
- Retrieval scoring by symptom match, token coverage, category, API symbols and recency; `knowledgeGap` with a pre-filled template when a failure matches nothing.
- Outcome feedback: ids injected into an `execute_csharp` call get `hits`/`successes`/`failures` counters.
- `knowledge_health` — status counts, duplicate clusters, unresolved conflicts, stale drafts, recorded gaps and project-bound entries, with recommendations.
- `consolidate_knowledge` — deterministic pass that merges duplicates, flags contradictory rules, confirms entries with a proven success, demotes rules that keep failing and archives drafts unused for 91 days; `dryRun` by default, writes only on `dryRun: false`.
- `gaps.json` records error signatures that matched no lesson, so uncovered failures can become lessons; `index.json` is rebuilt from the Markdown files after a consolidation pass.
- `instructions` in the MCP `initialize` response describe the memory protocol.

### Changed
- `execute_csharp` failures are now returned as the same JSON envelope as successes with `isError: true`, instead of a flat `Script failed (...)` line. Clients that matched the old text must read `errorCode` and `errorMessage`.
- 25 native tools (was 22).
- Outcome counters are attributed: an entry gets `successes`/`failures` only when its symptom matched the error text or its `codeRef` appears in the executed code; other injected entries get a bare `hits`.
- Two entries with the same scope and a similar rule are treated as duplicates (`needs_review`) instead of conflicts, so consolidation can merge them.

### Fixed
- Memory was blind on an existing knowledge base: `RenderCanon` only emitted entries marked `Canonical`, which no legacy lesson ever is, and it was evaluated only after a lesson had matched. Canon is now built from every non-conflicted entry before matching, so rules recorded by older versions reach the agent on the first call.
- `record_lesson` rejected `symptoms`, `appliesWhen`, `revitVersions` and `categories` when an agent sent a plain string instead of an array (JSON error `The JSON value could not be converted to System.Collections.Generic.List<string>`); a converter now accepts both shapes.
- `gapTemplate.member` was filled with the exception type (`InvalidOperationException`) instead of the API member from the failing code.
- Canon lines taken from legacy lessons started with markdown headings (`### Проблема ...`); the effective rule now skips headings and is capped at 240 characters.

## [1.0.0] - 2026-11-20

First public release: a server written entirely in C#.

### Added
- stdio MCP server (`RevitMCP.Cli`) with 22 native tools.
- Revit add-in (`RevitMCP.Plugin`) with a WPF DockablePane: live agent action log, safe element selection, readiness status.
- Windows Named Pipe IPC with NDJSON: several Revit instances at once, routed by PID.
- Roslyn `execute_csharp` engine with direct access to `Doc`, `App`, `UIDoc`, `WithTransaction`, `WithTransactionGroup`; isolated `AssemblyLoadContext` (.NET 8) and a SHA-256 delegate cache (net48).
- BIM-Map on SQLite WAL + FTS5 with LRU auto-cleanup.
- Structural modeling primitives: slabs with openings, beams, columns, `area_reinforcement`, `rebar`.
- `check_intersections` — 3D solid clashes with intersection volume in m³.
- `inspect_element_geometry`, `visual_override`, `export_view_image`, `manage_selection`.
- Inno Setup installer: deploys binaries to `%LocalAppData%\RevitMCP\` and writes only an `.addin` manifest into the Revit folder.
- CI (builds every configuration) and a release workflow (installer plus per-version archives).

### Changed
- Revit 2019–2027 support with pinned API package versions: `R2019`–`R2024` → net48, `R2025`–`R2026` → net8.0-windows, `R2027` → net10.0-windows.

### Removed
- The obsolete `tests/commandset` project.
