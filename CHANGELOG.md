# Changelog

All notable changes to this project. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versioning follows [SemVer](https://semver.org/).

## [Unreleased]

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
- `create_annotations` - dimension chains along the global x or y axis from element faces and grids, tags with optional leaders, and text notes; offsets in mm from the element bounding box, so a 1:100 plan uses 1500/2200/2900 mm for the 15/22/29 mm lines.

### Changed
- `execute_csharp` failures are now returned as the same JSON envelope as successes with `isError: true`, instead of a flat `Script failed (...)` line. Clients that matched the old text must read `errorCode` and `errorMessage`.
- 26 native tools (was 22).
- Outcome counters are attributed: an entry gets `successes`/`failures` only when its symptom matched the error text or its `codeRef` appears in the executed code; other injected entries get a bare `hits`.
- Two entries with the same scope and a similar rule are treated as duplicates (`needs_review`) instead of conflicts, so consolidation can merge them.

### Fixed
- Memory was blind on an existing knowledge base: `RenderCanon` only emitted entries marked `Canonical`, which no legacy lesson ever is, and it was evaluated only after a lesson had matched. Canon is now built from every non-conflicted entry before matching, so rules recorded by older versions reach the agent on the first call.
- `record_lesson` rejected `symptoms`, `appliesWhen`, `revitVersions` and `categories` when an agent sent a plain string instead of an array (JSON error `The JSON value could not be converted to System.Collections.Generic.List<string>`); a converter now accepts both shapes.
- `gapTemplate.member` was filled with the exception type (`InvalidOperationException`) instead of the API member from the failing code.
- Canon lines taken from legacy lessons started with markdown headings (`### Problem ...`); the effective rule now skips headings and is capped at 240 characters.

## [1.0.0] - 2026-11-20

First public release: a server written entirely in C#.

### Added
- stdio MCP server (`RevitMCP.Cli`) with 22 native tools.
- Revit add-in (`RevitMCP.Plugin`) with a WPF DockablePane: live agent action log, safe element selection, readiness status.
- Windows Named Pipe IPC with NDJSON: several Revit instances at once, routed by PID.
- Roslyn `execute_csharp` engine with direct access to `Doc`, `App`, `UIDoc`, `WithTransaction`, `WithTransactionGroup`; isolated `AssemblyLoadContext` (.NET 8) and a SHA-256 delegate cache (net48).
- BIM-Map on SQLite WAL + FTS5 with LRU auto-cleanup.
- SP 63 structural primitives: slabs with openings, beams, columns, `area_reinforcement`, `rebar`.
- `check_intersections` — 3D solid clashes with intersection volume in m³.
- `inspect_element_geometry`, `visual_override`, `export_view_image`, `manage_selection`.
- Inno Setup installer: deploys binaries to `%LocalAppData%\RevitMCP\` and writes only an `.addin` manifest into the Revit folder.
- CI (builds every configuration) and a release workflow (installer plus per-version archives).

### Changed
- Revit 2019–2027 support with pinned API package versions: `R2019`–`R2024` → net48, `R2025`–`R2026` → net8.0-windows, `R2027` → net10.0-windows.

### Removed
- The obsolete `tests/commandset` project.
