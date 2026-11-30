# Agent Memory Specification: Knowledge Lifecycle

> **Document purpose:** Define how the AI agent must work with the Revit MCP long-term memory so that knowledge accumulates instead of piling up.
>
> **Status:** specification. Sections 2 and 3 describe the code as it exists in `main` today; sections 5–12 describe the target state and are explicitly marked as changes. Nothing in this document claims to be implemented unless it appears in section 2.

---

## 1. Scope

In scope: read path (how knowledge reaches the model), write path (how lessons are accepted), consolidation, outcome feedback, storage format, and the tool contracts that carry all of it.

Out of scope: prompt engineering of third-party clients, model fine-tuning, cross-machine synchronization, and ranking of lessons by semantic embeddings.

---

## 2. Current state in `main`

| Element | Reality | Location |
| :--- | :--- | :--- |
| Knowledge storage | Flat `<slug>.md` files, YAML front matter (`topic`, `category`, `created` as `yyyy-MM-dd`, `revitVersions`) | `src/RevitMCP.Shared/McpStorageContext.cs:126`, `src/RevitMCP.Shared/Knowledge/AgentKnowledgeManager.cs:52-57` |
| Model | `KnowledgeLesson { Id, Topic, Category, RevitVersions, Created, Content, FilePath }` | `src/RevitMCP.Shared/Knowledge/KnowledgeModels.cs:7-30` |
| Write | `RecordLesson` writes one file per `SanitizeFileName(topic)`; same topic silently overwrites | `AgentKnowledgeManager.cs:52-100` |
| Read | `Query` — case-insensitive `Contains` over topic/category/content, no ranking | `AgentKnowledgeManager.cs:105-128` |
| Aggregation | `GetAggregatedRules(revitVersion)` exists and is exposed as MCP resource `revit://knowledge/rules` | `AgentKnowledgeManager.cs`, `src/RevitMCP.Cli/Mcp/McpServer.cs:192-207` |
| Tools | `record_lesson` (`topic`, `content`, optional `category`, `revitVersions`), `query_knowledge` (`query`, optional `category`) — both return plain text, not JSON | `src/RevitMCP.Cli/Mcp/Tools/KnowledgeTools.cs:14-90` |
| Executor result | `ExecuteScriptResult { success, returnValue, consoleOutput, executionTimeMs, errorCode, errorMessage, affectedElementIds, warnings, capturedDialogs }`, serialized to a JSON **string** inside `content[0].text` | `src/RevitMCP.Shared/Scripting/ScriptDtos.cs:60-93`, `CoreTools.cs:142-149`, `McpToolContext.cs:21-34` |
| Executor failure | Flat text via `FormatMcpErrorResult`, `isError: true` — no JSON envelope | `CoreTools.cs:146`, `McpToolContext.cs:37-39` |
| `initialize` response | `protocolVersion`, `capabilities`, `serverInfo` — no `instructions` field | `McpServer.cs:88-102` |
| Process ownership | The knowledge manager lives in the **CLI** process, not in the Revit add-in | `McpServer.cs:17` |
| Concurrency | One in-process `static` lock; two CLI instances can write the same directory | `AgentKnowledgeManager.cs:13` |
| Usage/outcome data | None | — |

Consequences that follow directly from the table:

1. **Write-only memory.** Recall exists as an MCP resource, but nothing pushes it into the executor result; the agent must decide on its own to read it. In the observed session it never did until reminded.
2. **Append-only memory.** Each new topic name produces a new file; the same rule appears under several names.
3. **No quality signal and no contradiction handling.** Every lesson has identical weight regardless of whether it ever prevented a failure.

---

## 3. Problem statement (observed session)

Evidence from an exported two-hour session (Revit 2023, one floor plan, 468 messages):

| Observation | Value |
| :--- | :--- |
| `execute_csharp` calls | 361 (78% of all Revit calls) |
| Other Revit tool calls | 106 |
| `record_lesson` calls | 17 |
| Distinct subjects among those lessons | 3 (dimension offsets, text placement, Dimension API traps) |
| `query_knowledge` calls | 13, all after the user explicitly reminded the agent |
| Output lines with exceptions | 218 |
| Repeated identical API error | `ArgumentException: The input curve is not bound.` ×4 |

The root cause is not the model's diligence. An LLM has no state between sessions and no incentive to curate a knowledge base. Memory quality must be enforced by the tool layer where enforcement is possible; everything else must be honestly labelled as guidance.

---

## 4. Target architecture

Two kinds of knowledge, distinguished by how they reach the model:

| Kind | Content | How it arrives | Budget |
| :--- | :--- | :--- | :--- |
| **Canon** | Short verified rules that always hold | Attached to every `execute_csharp` result; also `/revit://knowledge/rules` | ≤ 3200 chars |
| **Lessons** | Scoped knowledge retrievable by symptom, API symbol, category or task | Top 5 per call, score-filtered | ≤ 2400 chars |

Everything else is an entry **status**, not a separate store:

| Status | Meaning | Injected |
| :--- | :--- | :--- |
| `Draft` | Written once, unverified | Yes, ranked below `Confirmed` |
| `Confirmed` | Succeeded at least twice | Yes |
| `Canonical` | Successes ≥ 3, Failures = 0, no conflict | Yes, and rendered into Canon |
| `Conflicted` | Contradicts another entry on the same scope | **No** — surfaced as a notice |
| `Archived` | Unused for 90 days, or superseded | No |

No raw episode log is kept. Outcome counters carry all the signal needed to judge a lesson, without storing per-session transcripts.

Budget unit: **characters**, with the documented heuristic `1 token ≈ 4 characters`. There is no tokenizer in the process, and pretending otherwise produces an unmeasurable metric.

---

## 5. Data model

Additive extension of the existing `KnowledgeLesson` (the old fields stay, so existing files remain readable):

```csharp
public enum KnowledgeStatus { Draft, Confirmed, Canonical, Conflicted, Archived }

public sealed class KnowledgeEntry
{
    // existing fields
    public string Id { get; init; }
    public string Topic { get; init; }            // was `topic` in front matter
    public string Category { get; init; }
    public string[] RevitVersions { get; init; }
    public string Created { get; init; }          // yyyy-MM-dd, as stored today
    public string Content { get; init; }          // full text, human-readable
    public string FilePath { get; init; }

    // new fields, all optional in front matter
    public string Key { get; init; }              // "annotations/dimension-offsets"
    public string[] AppliesWhen { get; init; }    // ["Dimensions", "Grids", "Linked model"]
    public string[] Symptoms { get; init; }       // exact error strings / API members
    public string? Cause { get; init; }
    public string Rule { get; init; }             // what to do; defaults to Content
    public string? CodeRef { get; init; }         // "Dimension.Curve" or "file:line"
    public KnowledgeStatus Status { get; init; }
    public int Hits { get; init; }                // times injected
    public int Successes { get; init; }           // injected, symptom matched, call succeeded
    public int Failures { get; init; }            // injected, symptom matched, call failed
    public string? Supersedes { get; init; }
    public string? SupersededBy { get; init; }
    public string[]? ConflictsWith { get; init; }
    public DateTime UpdatedAt { get; init; }
    public DateTime? LastUsedAt { get; init; }
}
```

**Why `Symptoms` matters:** retrieval by topic fails exactly when the agent is in trouble. At that moment the agent has an exception text, not a topic name. Entries must be findable by literal error strings (`The input curve is not bound.`) and by API symbols (`Dimension.Curve`, `LeaderEndPosition`, `RVTLINK`).

**Why `AppliesWhen` matters:** a rule learned on one view scale or one category must not silently become global. Entries without any scope remain `Draft` and rank below scoped ones.

`RevitVersions` is a hard filter at injection time: if an entry declares versions and the current session version is not among them, the entry is not injected (it stays visible in `knowledge_health`). With nine supported Revit versions this is the main defense against cross-version garbage.

---

## 6. Agent protocol: enforceable vs advisory

The server cannot force model behaviour. It can only (a) put text in front of the model, (b) reject malformed writes, and (c) report outcomes. The protocol below is therefore split honestly.

### 6.1 Enforced by the server (violation is impossible)

| # | Rule | Mechanism |
| :--- | :--- | :--- |
| E1 | A lesson cannot be written without `Symptoms` or `AppliesWhen`. | `record_lesson` returns `rejected` with `reasons: ["missing_scope"]`. |
| E2 | A near-duplicate cannot be written as a new entry. | `record_lesson` returns `needs_resolution` with `similar[]`; writing requires `mergeInto` or `distinctReason`. |
| E3 | A contradictory entry does not reach the model. | Conflicted entries are excluded from injection and surfaced as a blocking notice. |
| E4 | Injected lessons are counted and scored by outcome. | Server-side bookkeeping in `ExecuteCSharpTool`. |

### 6.2 Advisory (the server can only nudge)

| # | Guidance | Nudge |
| :--- | :--- | :--- |
| A1 | Read the Canon block before writing a script. | It is attached to the previous result and to the tool description. |
| A2 | On failure, search memory by the exact error text before changing approach. | `knowledgeGap` and the prefilled template are returned in the failure text. |
| A3 | Do not record element IDs, coordinates or one-off counts. | Server-side regex rejects entries that look project-specific; the entry can still be resubmitted with `distinctReason`. |
| A4 | Do not treat `record_lesson` as an activity log. | `record_lesson` rejects entries shorter than 40 chars or lacking a `Rule`. |
| A5 | Keep lessons scoped. | Unscoped entries stay `Draft` and rank lower. |

### 6.3 Text shipped to clients

Appended to the memory tool descriptions and returned in `initialize.instructions` (a new field; see 7.6):

```
Long-term memory:
- Canonical rules are attached to every execute_csharp result. Read them before writing code.
- On failure, search memory by the exact exception text before changing approach.
- When recording, prefer merging into an existing entry; create a new one only with a stated
  distinct reason. Never store element IDs, coordinates or one-off counts.
- Lessons are scoped: state category, view, scale and Revit version.
```

---

## 7. Server protocol and hook points

All of this happens in the **CLI** process, inside `ExecuteCSharpTool.ExecuteAsync` (`src/RevitMCP.Cli/Mcp/Tools/CoreTools.cs:83-160`), which is the only place that sees both the request and the `ExecuteScriptResult`.

```mermaid
flowchart TD
    A[execute_csharp] --> B[Select canon + top lessons]
    B --> C[Run script]
    C --> D{Success?}
    D -->|yes| E[Successes++ for matched lessons]
    D -->|no| F[Extract symptom from ErrorMessage]
    F --> G{Entry matched?}
    G -->|yes| H[Failures++ ; high ratio -> needs_review]
    G -->|no| I[knowledgeGap + template in failure text]
    E --> J[Build knowledge envelope]
    H --> J
    I --> J
    J --> K[Serialize as JSON string in content[0].text]
```

### 7.1 Hook points

| Step | Where | Note |
| :--- | :--- | :--- |
| Build the retrieval context | before `ScriptRunner` invocation | needs request code + session Revit version |
| Extract the symptom | `result.ErrorMessage` and `result.ConsoleOutput` | Roslyn already puts `ExceptionType: message` there (`RoslynScriptEngine.cs:57`) |
| Build the envelope | after the result is known | success **and** failure |
| Persist counters | after the envelope is built | must not fail the tool call |

### 7.2 Failure path change (required)

Today a failed execution returns flat text with `isError: true`, so there is nowhere to put `knowledgeGap`. Change: keep `isError: true`, but make the text a JSON object with the same shape as the success envelope, including `errorMessage` and `knowledge`. This is a breaking change for clients that parse the failure text; it must be listed in `CHANGELOG.md`.

### 7.3 Triggers for consolidation

Runs in the CLI process, not in the add-in:

- on CLI start (background, once, at most every 24 h — timestamp in `setup.json`);
- after every 10 accepted writes;
- on demand via `consolidate_knowledge`.

### 7.4 Known concurrency constraint

The current lock is a single-process `static` object. Two CLI instances (for example two agents) writing the same directory can corrupt files. Required: atomic write via temp file + `File.Move(..., overwrite: true)` on the same volume, plus a retry loop on `IOException` while another process holds the file. The sidecar index is rebuilt from files if it is unreadable.

---

## 8. Tool contracts

### 8.1 `execute_csharp` result envelope (change)

```json
{
  "success": true,
  "returnValue": {},
  "consoleOutput": "",
  "executionTimeMs": 412,
  "errorCode": null,
  "errorMessage": null,
  "affectedElementIds": [3522942],
  "warnings": [],
  "capturedDialogs": [],
  "knowledge": {
    "canon": [ { "key": "annotations/dimension-offsets", "rule": "..." } ],
    "lessons": [ { "id": "...", "topic": "...", "rule": "...", "score": 0.81 } ],
    "knowledgeGap": false,
    "gapTemplate": null,
    "injectedChars": 1648
  }
}
```

Every field except `knowledge` already exists; `knowledge` is the only addition. The envelope is serialized as a JSON string in `content[0].text`, as today.

### 8.2 `record_lesson` v2 (additive)

Current required parameters are `topic` and `content`, and the tool returns plain text. Changes:

| Parameter | Required | Notes |
| :--- | :--- | :--- |
| `topic` | yes | Kept; becomes the human title |
| `content` | yes | Kept; becomes the body |
| `category` | no | Kept |
| `revitVersions` | no | Kept |
| `appliesWhen` | conditional | At least one of `appliesWhen` / `symptoms` |
| `symptoms` | conditional | Exact error strings or API members |
| `cause` | no | Why the naive approach fails |
| `rule` | no | Defaults to the first paragraph of `content` |
| `codeRef` | no | API member or `file:line` |
| `mergeInto` | conditional | Entry id from `similar` |
| `distinctReason` | conditional | Required when `similar` is non-empty and no merge |

Response becomes JSON:

```json
{
  "status": "created | merged | needs_resolution | rejected",
  "entry": { "id": "...", "topic": "...", "status": "Draft" },
  "similar": [ { "id": "...", "topic": "...", "score": 0.74 } ],
  "reasons": ["missing_scope"]
}
```

Existing callers that pass only `topic` + `content` keep working, but the result is a `Draft` entry with `reasons: ["missing_scope"]` and it is rejected when a similar entry exists.

### 8.3 `recall_knowledge` (new; `query_knowledge` becomes an alias)

```json
{ "task": "dimension chains for columns on a plan", "categories": ["Annotations"], "limit": 5, "maxChars": 2400 }
```

Returns compact records: `id`, `topic`, `rule`, `symptoms`, `status`, `score`. Full body only with `includeBody: true`.

### 8.4 `knowledge_health` (new)

Returns: counts by status, conflicts with both sides, duplicate clusters with scores, entries unused for more than 90 days, and gaps (error texts seen in failures with no matching entry, derived from the failure counters — not from stored transcripts).

### 8.5 `consolidate_knowledge` (new)

`{ "dryRun": true }` by default; returns the plan (merged, promoted, archived, conflicted) without applying it.

### 8.6 `initialize.instructions` (new)

`McpServer.cs:88-102` gains an `instructions` field carrying the text from 6.3. This is the only reliable way to reach models that do not follow tool descriptions.

---

## 9. Retrieval and scoring

Weights sum to 1.0; the score is the sum, used directly (no second normalization):

| Signal | Weight |
| :--- | :--- |
| Exact substring of a `symptom` in the error text | 0.45 |
| API symbol match (`Dimension.Curve`, `RVTLINK`, `LeaderEndPosition`) | 0.25 |
| Category match | 0.10 |
| `appliesWhen` token overlap with the task or code | 0.10 |
| Historical success rate (`Successes / Hits`, 0.5 when `Hits = 0`) | 0.05 |
| Recency (`exp` decay, 90-day half-life, `now` passed explicitly) | 0.05 |

Thresholds:

- recall driven by an error text: **0.35**;
- recall driven by a task description (no error text available): **0.20**;
- Canon is injected regardless of score, capped at 3200 chars; conflicted entries never enter Canon.

Determinism: ordering is `score`, then `Status` (`Canonical` > `Confirmed` > `Draft`), then `Key`. `now` is a parameter of the scoring function, not `DateTime.UtcNow` read inside it, so tests are reproducible.

Symbol extraction: `[A-Za-z_][A-Za-z0-9_]*\.[A-Za-z_][A-Za-z0-9_]*` plus exception type names; aliases (`Dimension`, `dim`) collapse to one symbol per entry.

---

## 10. Consolidation (deterministic)

**Normalization.** Lowercase, strip punctuation, collapse whitespace, extract API symbols and exception type names.

**Similarity — one function, used by both the write gate and consolidation.** Jaccard over normalized tokens of `topic + symptoms + cause + content`, plus 0.2 when the API symbol sets intersect, clamped to 1.0.

**Duplicate cluster.** Similarity ≥ 0.6.

**Merge.** Target selection: highest `Successes`; tie → newest `UpdatedAt`; tie → lexicographically smallest `Key`. Merge is limited to concatenating distinct `Symptoms` and appending non-conflicting paragraphs from the loser. The loser gets `SupersededBy` and status `Archived`.

**Conflict.** Same `AppliesWhen` and overlapping `Symptoms`, while normalized rule similarity < 0.5 → both become `Conflicted`, `ConflictsWith` is filled on both sides, neither is injected. Conflict resolution is human-only, because choosing between two plausible engineering rules is not a deterministic operation and must not be faked as one.

**Promotion.** `Confirmed → Canonical` when `Successes ≥ 3`, `Failures = 0`, no conflict, and the entry does not contain project-specific values.

**Project-specific detection (regex, no LLM).** An entry is considered project-specific if `Rule` contains a 6–8 digit integer that looks like an element id, a coordinate with an explicit unit (`\d+\.\d+\s*(mm|ft|м)`) not preceded by "offset", or a GUID. Such entries never become Canonical.

**Demotion.** `Failures / Hits > 0.4` with `Hits ≥ 3` → back to `Draft`, flag `needs_review`.

**Archival.** Not used for 90 days (`LastUsedAt` older than the cutoff) and never `Confirmed` → `Archived` flag, file kept. Nothing is deleted automatically.

---

## 11. Feedback and counters

- `Hits++` for every entry injected into a call.
- `Successes++` / `Failures++` only for the entry whose `symptom` matched the error text, or whose `CodeRef` symbol appears in the failing script. Other injected entries receive `Hits` but no outcome credit — otherwise one unrelated failure inflates `Failures` for innocent entries and distorts demotion.
- No counter changes when the failure has no relation to any injected entry.
- On success, `Successes++` for the matched entries only; a call that injected three lessons does not credit all three.

This is the only mechanism that distinguishes a useful rule from a plausible-sounding one.

---

## 12. Storage, atomicity, migration

```
%LocalAppData%\RevitMCP\knowledge\
  <slug>.md            # unchanged layout, extended front matter
  index.json           # id -> {file, key, status, hits, successes, failures, updatedAt}
```

| Concern | Decision |
| :--- | :--- |
| File format | Markdown with YAML front matter — unchanged, so existing files stay readable |
| New fields | Optional front-matter keys; absent means `Draft`, empty `Symptoms`, `Rule = first paragraph` |
| Atomicity | write `<slug>.md.tmp` → `File.Move(tmp, target, overwrite: true)`; retry on `IOException` |
| Index | Rebuilt from files when missing or unparsable; never the source of truth |
| Migration | No file moves, no deletions. On first read, legacy entries become `Draft`; one `consolidate_knowledge dryRun` reports duplicate clusters to the human |
| Growth | Bounded by the number of entries, not by sessions; `index.json` is the only derived file |

---

## 13. Acceptance criteria

| # | Scenario | Expected |
| :--- | :--- | :--- |
| 1 | Canon exists; agent calls `execute_csharp` | Result JSON contains `knowledge.canon` with the rule text |
| 2 | Script fails with `The input curve is not bound.` and an entry has this symptom | `knowledge.lessons` contains it; `Failures` incremented for that entry only |
| 3 | Script fails with an unknown error | `knowledgeGap: true` and `gapTemplate` with `exceptionType` and `member` |
| 4 | `record_lesson` without `symptoms` and `appliesWhen` | `status: rejected`, `reasons: ["missing_scope"]`, nothing written |
| 5 | `record_lesson` with a near-duplicate topic | `status: needs_resolution`, `similar[0].score ≥ 0.6`, nothing written |
| 6 | Same call with `mergeInto` | `status: merged`, one file, loser archived |
| 7 | Two entries with contradictory rules on the same scope | Both `Conflicted`, neither injected, both in `knowledge_health` |
| 8 | Entry with `Successes = 3`, `Failures = 0`, no conflict | Promoted to `Canonical`; appears in `revit://knowledge/rules` |
| 9 | Entry unused for 91 days | `Archived`; absent from retrieval; file preserved |
| 10 | Entry containing an element id in `Rule` | Never promoted to `Canonical` |
| 11 | Two CLI processes write simultaneously | Both files valid; no lost entry; no partial JSON |
| 12 | Legacy `.md` without new fields | Readable as `Draft`; no data lost |

Determinism requirement: scoring, clustering and merge target selection are pure functions of their inputs; the same inputs produce identical output on every run and machine.

---

## 14. Metrics

| Metric | Target |
| :--- | :--- |
| Share of sessions where a recorded error repeats | decreasing per release |
| Lesson reuse rate (`entries with Hits > 0` / total) | > 60% |
| Duplicate rate (writes stopped by the gate) | < 25% of writes |
| Open conflicts | 0 at release |
| Canon size | ≤ 3200 chars |
| Injection overhead per `execute_csharp` | ≤ 5600 chars (`injectedChars`) |

---

## 15. Rollout

| Stage | Scope | Risk |
| :--- | :--- | :--- |
| 1 | `knowledge` envelope in `execute_csharp` (success and failure), Canon from the existing `GetAggregatedRules`, `initialize.instructions`, budgets in characters | Low: no storage change |
| 2 | `KnowledgeEntry` fields as optional front matter, `record_lesson` v2 with the duplicate gate, `recall_knowledge` | Low: additive, legacy files readable |
| 3 | Counters, outcome attribution, `knowledge_health`, atomic writes | Medium: touches the executor hot path |
| 4 | Consolidation, conflict detection, promotion/archival | Medium: human review needed for the first pass |
| 5 | Knowledge tab in the agent pane | Deferred: `knowledge_health` output is enough at the current volume |

Stages 1–2 deliver the visible effect; everything after that is maintenance of quality.

---

## 16. Open questions

1. Should `RevitVersions` be a hard filter (current proposal) or a scoring penalty for neighbouring versions (2023 rule applied to 2024)?
2. Duplicate threshold 0.6 — calibrate on the 17 real lessons from the observed session before freezing.
3. Allow agent-initiated merges of `Canonical` entries, or human-only?
4. Should the first consolidation run on a real knowledge base be `dryRun`-only for a week before it may archive anything?
