# Revit API Introspection Spec (Reflection over the running version)

> **Document purpose:** define how the agent gets ground truth about the Revit API instead of relying on model memory.
>
> **Status:** implemented in `main` (Unreleased). Sections 1–3 describe the shipped behavior; section 6 lists future work.

---

## 1. Problem

The model has long-term memory (`record_lesson`, `recall_knowledge`, the `knowledge` envelope), but memory only records mistakes that already happened. It does not answer "does `Wall.Create` have this overload in Revit 2023?", "which exceptions does `Dimension.Curve` document?", or "is this member obsolete in 2026?".

The result is guessed signatures and avoidable compile/runtime failures. The fix is a read-only reflection catalog over the assemblies of the **running** Revit process.

## 2. Sources of truth

| Source | What it gives |
| :--- | :--- |
| `RevitAPI.dll`, `RevitAPIUI.dll`, `RevitAPIFoundation.dll`, `RevitAPIIFC.dll`, `RevitAPISteel.dll`, `RevitAPIExtData.dll` loaded in the plugin process | public types, members, overloads, parameter names and defaults, `[Obsolete]`, enum values, base types, interfaces |
| `RevitAPI.xml`, `RevitAPIUI.xml`, `RevitAPIIFC.xml` next to the DLLs | type/member summaries, remarks, parameter docs, return docs, documented exceptions |
| `RevitSessionInfo.RevitVersion` | the version label returned with every result |

Reflection is metadata-only: no member is invoked, no transaction is opened, no document is required, and no Revit UI thread dispatch happens (`RequiresIdleUi = false`).

## 3. Tool contract

### `revit_api_lookup`

Input:

```json
{
  "query": "Wall.Create",
  "kind": "any",
  "includeInherited": false,
  "includeObsolete": true,
  "includeDocs": true,
  "limit": 10,
  "offset": 0
}
```

- `query` — exact type name, `Type.Member`, a signature prefix (`Wall.Create(Document, Curve`), or task keywords.
- `kind` — `any`, `type`, `enum`, `member`, `method`, `property`, `field`, `event`, `constructor`.
- `includeInherited` — include base-type members when listing a type.
- `includeObsolete` — set `false` to hide `[Obsolete]` entries.
- `limit` / `offset` — paging; `truncated` reports that more matches exist.

Output (abridged):

```json
{
  "revitVersion": "2024",
  "assemblies": [{ "name": "RevitAPI", "version": "24.1.0.66", "xmlDoc": true }],
  "xmlDocs": true,
  "matches": [
    {
      "type": "Autodesk.Revit.DB.Wall",
      "member": "Create",
      "kind": "method",
      "signature": "public static Wall Create(Document document, IList<Curve> profile, ElementId wallTypeId, ElementId levelId, bool structural)",
      "summary": "Creates a non rectangular profile wall within the project using the specified wall type.",
      "parameters": [
        { "name": "profile", "type": "IList<Curve>", "description": "The profile of the wall." }
      ],
      "exceptions": [
        { "type": "ArgumentException", "when": "The input profile contains at least one helical curve..." }
      ],
      "obsolete": null,
      "documented": true,
      "inherited": false
    }
  ],
  "candidates": [
    { "name": "Autodesk.Revit.DB.Wall.Create", "kind": "method", "reason": "member not found; did you mean 'Create'?" }
  ],
  "truncated": false,
  "elapsedMs": 18,
  "warnings": []
}
```

Behavior:

1. Exact full type name → type entry.
2. Exact simple type name → type entry; if several types share it (`Document`), `candidates` with full names instead of a silent wrong pick.
3. `Type.Member` → all overloads, optionally filtered by the parameter types present in the query.
4. Misspelled member → `candidates` from Levenshtein similarity (`Wall.Createe` → `Wall.Create`).
5. Keyword search → type names first, then member names of matching types, then XML summaries for multi-word task phrases.
6. Enum types return up to 100 values and set `enumValuesTruncated`; query `EnumType.Value` to resolve a specific enum member.
7. `RevitAPI.xml` is loaded lazily once per process; a missing file degrades to signatures without docs (`documented: false`).

## 4. Failure diagnosis in `execute_csharp`

When a script fails, the CLI adds a top-level `diagnosis` object (never on success):

```json
{
  "diagnosis": {
    "errorClass": "geometry",
    "apiMember": "Autodesk.Revit.DB.Dimension.set_Curve",
    "apiSignature": "public Curve Curve { get; set; }",
    "apiSummary": "A curve that represents the dimension line.",
    "documentedExceptions": [{ "type": "ArgumentException", "when": "..." }],
    "hints": ["Check Curve.IsBound before using it; create a bounded curve with Line.CreateBound(start, end)..."],
    "suggestions": [{ "name": "Autodesk.Revit.DB.Dimension.Curve", "kind": "property", "reason": "..." }],
    "draftLesson": {
      "topic": "Autodesk.Revit.DB.Dimension.set_Curve fails: The input curve is not bound.",
      "appliesWhen": ["Revit API", "Revit 2024"],
      "symptoms": ["ArgumentException: The input curve is not bound."],
      "cause": "...",
      "rule": "Check Curve.IsBound before using it..."
    },
    "lookupAvailable": true,
    "revitVersion": "2024"
  }
}
```

Rules:

- The classifier and hints are deterministic; there is no model call.
- `draftLesson` is **advisory**. `record_lesson` is called by the agent after the fix works, not automatically.
- A diagnosis failure never hides the original error: the whole block is wrapped in `try/catch`.
- `apiMember` comes from the exception stack (`at Autodesk.Revit...`) or from `CS1061`/`CS0246`/`CS1503` identifiers.
- Hints cover: missing transaction, unbound curve, Revit failure mode, misspelled member, overload mismatch, missing type/using, `ElementId` versioning, non-editable element, null reference.

## 5. Implementation map

| File | Role |
| :--- | :--- |
| `src/RevitMCP.Shared/Introspection/RevitApiModels.cs` | request/result DTOs |
| `src/RevitMCP.Shared/Introspection/RevitApiCatalog.cs` | reflection, XML parsing, signature formatting, search, scoring |
| `src/RevitMCP.Plugin/Ipc/Handlers/IntrospectionIpcHandlers.cs` | IPC method `revit_api_lookup` |
| `src/RevitMCP.Plugin/Ipc/NamedPipeIpcServer.cs` | handler registration |
| `src/RevitMCP.Cli/Mcp/Tools/IntrospectionTools.cs` | MCP tool schema and call |
| `src/RevitMCP.Cli/Client/RevitMcpClient.cs` | typed client method |
| `src/RevitMCP.Cli/Diagnostics/FailureDiagnoser.cs` | failure parsing, hints, lesson draft |
| `src/RevitMCP.Shared/Scripting/DiagnosisModels.cs` | `diagnosis` DTOs |
| `src/RevitMCP.Cli/Mcp/Tools/CoreTools.cs` | attaches diagnosis to failed `execute_csharp` results |

## 6. Future work

- Offline multi-version catalog (`MetadataLoadContext` over installed `RevitAPI.dll`) for planning with Revit closed and for `since`/version diffs.
- SDK code examples (`RevitSDK/Samples`) next to the reflected entry.
- Optional `dryRun` compile check with `#line` mapping back to the user's source lines.
