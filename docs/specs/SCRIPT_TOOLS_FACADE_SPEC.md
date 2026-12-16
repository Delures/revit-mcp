# Script Tools Facade Specification (`context.Tools` / `Tools`)

> **Status:** Active implementation specification  
> **Scope:** Exposes all 16 Revit-backed model tools inside `execute_csharp` Roslyn scripts (`RevitMCP.Shared`, `RevitMCP.Plugin`, `RevitMCP.Cli`, `RevitMCP.Tests`).

---

## 1. Architecture Overview

Instead of hiding existing MCP tools or introducing a second scripting runtime, `RevitMCP` exposes its existing plugin command handlers directly inside `execute_csharp` via a typed and dynamic facade (`IRevitToolsFacade`), accessible in scripts as `Tools` (or `context.Tools`).

- **Single Source of Truth:**
  - `ScriptToolCatalog` (`RevitMCP.Shared/Scripting/ScriptToolCatalog.cs`) defines the 16 model tools, their facade method names, request/result DTO types, and usage examples.
  - `PluginCommandRegistry` (`RevitMCP.Plugin/Commands/PluginCommandRegistry.cs`) binds each tool name to its plugin handler, read-only metadata, dry-run/lifecycle guards, and outcome extractor (`Success`, `AffectedElementIds`, `ErrorCode`, `ErrorMessage`, `Warnings`).
- **Dual Invocation Styles:**
  - **Strongly-typed:** `Tools.QueryElements(new QueryElementsRequest { Category = "Walls" })`
  - **Dynamic by tool name + anonymous/JSON payload:** `Tools.Call<QueryElementsResult>("query_elements", new { category = "Walls" })`
  - **Strict helpers:** `Tools.ThrowOnError = true` or `Tools.CallOrThrow<TResult>(...)` / `Tools.CallOrThrow(...)`
- **Reflection Sync Guard:**
  - Unit tests in `tests/RevitMCP.Tests/ScriptToolsFacadeTests.cs` enforce exact parity between `McpToolRegistry` (excluding local-only tools, `ping`, and `execute_csharp`), `ScriptToolCatalog`, `IRevitToolsFacade`, and `PluginCommandRegistry`.

---

## 2. Complete Table of 16 Model Tools

| # | MCP Tool Name (`toolName`) | Facade Method | Request DTO | Result DTO | Mutating | Allowed in `dryRun` |
|---|---|---|---|---|---|---|
| 1 | `inspect_schema` | `InspectSchema` | `InspectSchemaRequest` | `InspectSchemaResult` | No | Yes |
| 2 | `query_elements` | `QueryElements` | `QueryElementsRequest` | `QueryElementsResult` | No | Yes |
| 3 | `manage_parameters` | `ManageParameters` | `ManageParametersRequest` | `ManageParametersResult` | Conditional (`set`) | Yes |
| 4 | `create_elements` | `CreateElements` | `CreateElementsRequest` | `CreateElementsResult` | Yes | Yes |
| 5 | `transform_elements` | `TransformElements` | `TransformElementsRequest` | `TransformElementsResult` | Yes | Yes |
| 6 | `manage_dimensions` | `ManageDimensions` | `ManageDimensionsRequest` | `ManageDimensionsResult` | Conditional (not `inspect`) | Yes |
| 7 | `visual_override` | `VisualOverride` | `VisualOverrideRequest` | `VisualOverrideResult` | Conditional (not `isolate`/`reset_isolate`) | Yes |
| 8 | `check_intersections` | `CheckIntersections` | `CheckIntersectionsRequest` | `CheckIntersectionsResult` | No | Yes |
| 9 | `inspect_element_geometry` | `InspectElementGeometry` | `InspectElementGeometryRequest` | `InspectElementGeometryResult` | No | Yes |
| 10 | `manage_selection` | `ManageSelection` | `ManageSelectionRequest` | `ManageSelectionResult` | UI Selection only | Yes |
| 11 | `inspect_family` | `InspectFamily` | `InspectFamilyRequest` | `InspectFamilyResult` | No | Yes |
| 12 | `family_parameters` | `FamilyParameters` | `FamilyParametersRequest` | `FamilyParametersResult` | Conditional (not `list`) | Yes |
| 13 | `export_schedule` | `ExportSchedule` | `ExportScheduleRequest` | `ExportScheduleResult` | No | Yes |
| 14 | `export_view_dxf` | `ExportViewDxf` | `ExportViewDxfRequest` | `ExportViewDxfResult` | No (temp crop uses TG) | Yes (outside open TX) |
| 15 | `export_view_image` | `ExportViewImage` | `ExportViewImageRequest` | `ExportViewImageResult` | No (temp crop uses TG) | Yes (outside open TX) |
| 16 | `manage_documents` | `ManageDocuments` | `ManageDocumentsRequest` | `ManageDocumentsResult` | Lifecycle (`open`/`save`/`close`/`sync`/`new_*`/`activate`) | Only `list` |

---

## 3. Transaction & Lifecycle Rules

1. **`RevitTransactionScope` & `RevitTransactionHandle` (`RevitMCP.Plugin/Utils/RevitTransactionScope.cs`):**
   - If `doc.IsModifiable` is `true` (e.g., script called `WithTransaction` or passed `transactionName`):
     - Opens a `SubTransaction(doc)` instead of `Transaction(doc, ...)`, avoiding `InvalidOperationException: Starting a new transaction is not permitted`.
     - Failure preprocessing is already handled by the enclosing `Transaction`.
   - If `doc.IsModifiable` is `false`:
     - Opens a regular `Transaction(doc, txName)` with `SmartFailuresPreprocessor(warningContext)` and `SetClearAfterRollback(true)`.
   - `RevitTransactionHandle` wraps either `Transaction` or `SubTransaction` with unified `Status`, `Commit()`, `RollBack()`, `HasStarted()`, `HasEnded()`, and `Dispose()` so `FamilyParametersHandler` keeps its exact `DryRun` / `aborted` / `transactionEndedByRevit` rollback semantics.
2. **All 6 Mutating Handlers Adopt `RevitTransactionScope` + Optional `Document` & `IScriptExecutionContext`:**
   - `CreateElementsHandler`, `ManageParametersHandler`, `TransformElementsHandler`, `VisualOverrideHandler`, `FamilyParametersHandler`, `ManageDimensionsHandler`.
   - Existing `Execute(UIApplication, ...)` signatures are preserved; internal/overload support accepts `Document? docOverride` (so `context.UseDocument(doc)` works across tools) and `IScriptExecutionContext? scriptContext` (so warnings flow directly into the script context).
3. **`ViewCropExporter` Guard:**
   - Before opening `new TransactionGroup(doc, "MCP crop export")`, check `doc.IsModifiable`. If `true`, throw `InvalidOperationException` advising the script to call cropped `export_view_image` / `export_view_dxf` outside `WithTransaction` and without `execute_csharp` `transactionName`.
4. **`manage_documents` Guard:**
   - Action `"list"` is always allowed.
   - All other actions (`new_project`, `new_family`, `open`, `activate`, `save`, `save_as`, `close`, `sync_with_central`) are rejected with `ManageDocumentsResult { Success = false, ErrorCode = "DOCUMENT_LIFECYCLE_FORBIDDEN" }` when `ctx.DryRun` is `true`, `ctx.IsInTransactionOrGroup` is `true`, or `(ctx.Doc != null && ctx.Doc.IsModifiable)`.

---

## 4. Response, Error & Observability Contract

1. **In-Script Return Value:**
   - Every `Tools.*` call returns the exact `TResult` object directly to the C# script without JSON truncation or loss.
2. **Step-Level Tracing (`ExecuteScriptResult.ToolCalls`):**
   - Every tool invocation through `RevitToolsFacade` appends a compact `ScriptToolCallRecord` (`tool`, `success`, `durationMs`, optional `affectedCount`, optional `errorMessage`).
   - Diagnostics (`ConsoleOutput`, `ToolCalls`, `Warnings`, `CapturedDialogs`, `Images`) are attached both on normal script completion and when a script throws `TargetInvocationException` (so partial progress up to the failing step is visible to the LLM).
3. **Warnings & Affected Elements:**
   - Warnings and affected/created element IDs from nested tool calls propagate into `RevitScriptContext` (deduplicated for warnings) so `ExecuteScriptResult.Warnings`, `ExecuteScriptResult.AffectedElementIds`, and the Revit DockablePane activity log reflect all sub-operations.
4. **Multimodal Images (`ExecuteScriptResult.Images` & `ExecuteCSharpTool`):**
   - When `Tools.ExportViewImage(...)` succeeds with non-empty `Base64Data`, `RevitToolsFacade` appends a `ScriptImageRecord` to `IScriptToolAwareContext`.
   - `ExecuteCSharpTool.FormatScriptResult` emits each image as an MCP `{ type = "image", data, mimeType }` block and clears `Base64Data` (`null`) on the serialized text JSON block so raw Base64 never bloats the text payload.
5. **Error Policy:**
   - **Default (Soft Mode, `ThrowOnError = false`):** Returns `TResult` (e.g. with `Success = false`) and records the failed step in `toolCalls[]`.
   - **Strict Mode (`Tools.ThrowOnError = true` or `Tools.CallOrThrow(...)`):** Throws `ScriptToolCallException(toolName, errorCode, errorMessage, result)` when `!outcome.Success`.

---

## 5. Compatibility & Verification Checklist

- `RevitMCP.Shared` targets `netstandard2.0` (and `net48` on R2019–R2024): avoid .NET 8-only APIs (`ArgumentNullException.ThrowIfNull`, `JsonElement` missing helpers, etc.).
- `RevitMCP.Plugin` targets `net48` (R2019–R2024), `net8.0-windows` (R2025–R2026), `net10.0-windows` (R2027).
- Verification commands:
  - `dotnet test tests/RevitMCP.Tests/RevitMCP.Tests.csproj`
  - `dotnet build src/RevitMCP.Plugin/RevitMCP.Plugin.csproj -c R2024`
  - `dotnet build src/RevitMCP.Plugin/RevitMCP.Plugin.csproj -c R2025`
  - `dotnet build src/RevitMCP.Cli/RevitMCP.Cli.csproj -c Release`

---

## 6. Tool Profiles (`code` / Code Mode vs `full`)

`RevitMCP.Cli` supports two tool-advertisement profiles via `McpToolProfile` (`RevitMCP.Shared/McpToolProfile.cs`):

- **`code` (Code Mode — default in 2.0.0):** Hides 14 individual model tools from `tools/list` so agents perform model queries, mutations, overrides, and exports inside `execute_csharp` via `Tools.*`. Keeps **14 tools** visible:
  - `execute_csharp`, `describe_tool`, `manage_documents`, `export_view_image`, `revit_api_lookup`, `ping`
  - Session/instance tools: `list_revit_instances`, `select_revit_instance`, `inspect_model_file`, `launch_revit`
  - Knowledge tools: `record_lesson`, `recall_knowledge`, `knowledge_health`, `consolidate_knowledge`
  - All 28 tools remain registered internally so `describe_tool` (which includes `csharpFacade` hints) and direct `tools/call` still work.
- **`full` (classic mode, opt-in):** Advertises all 28 MCP tools in `tools/list`, appends a `[Multi-step tip: ...]` hint to the 14 model tools hidden in `code` mode, and leads `initialize.instructions` with `MULTI-STEP BATCHING RULE`.
- **Resolution priority:**
  1. CLI argument: `--profile full|code`
  2. Environment variable: `REVITMCP_TOOL_PROFILE=full|code`
  3. Persisted user setting: `%LocalAppData%\<McpName>\settings.json` (`toolProfile`, managed via `--set-profile full|code` and `--show-profile`)
  4. Default: `code`

