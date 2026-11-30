# Agent Memory Specification: Knowledge Lifecycle

> **Document purpose:** Define how an AI agent must work with the Revit MCP long-term memory so that knowledge accumulates instead of piling up. The current implementation stores one Markdown file per topic and answers `query_knowledge` with a substring match; nothing prevents duplicates, nothing detects contradictions, nothing measures whether a lesson was useful, and the agent reads memory only when it happens to remember that memory exists.

---

## 1. Problem statement

Evidence from a real two-hour session (exported agent chat, Revit 2023, one floor plan):

| Observation | Value |
| :--- | :--- |
| `execute_csharp` calls | 361 (78% of all Revit calls) |
| Revit tool calls other than the executor | 106 |
| `record_lesson` calls | 17 |
| Distinct topics among those 17 lessons | 3 (dimension offsets, text placement, Dimension API traps) |
| `query_knowledge` calls | 13, all after the user explicitly reminded the agent |
| Failed/exception output lines | 218 (185 containing `failed`) |
| Repeated identical API error | `ArgumentException: The input curve is not bound.` (4 occurrences) |

Four defects follow from this:

1. **Write-only memory.** The agent records experience but does not read it before generating code.
2. **Append-only memory.** Three lessons about one subject coexist under three names; the same rule is rewritten instead of being strengthened.
3. **No quality signal.** A lesson written once from a single episode has the same weight as a rule confirmed by ten successful runs.
4. **No contradiction handling.** Two lessons can prescribe opposite actions and both reach the model.

The root cause is not the model's diligence. An LLM has no state between sessions and no incentive to curate a knowledge base. Memory quality must be enforced by the tool layer: the server decides what is shown, what is accepted, what is merged, and whether a lesson helped.

---

## 2. Design principles

1. **Recall is push, not pull.** Relevant knowledge is attached to tool results by the server. The agent cannot forget to look it up.
2. **Write is gated.** A new entry is accepted only after the server has shown the agent the closest existing entries and the agent has either merged into one of them or justified the difference.
3. **Consolidation is deterministic.** Merging, archiving and promotion are rule-based, not model-based. The LLM is involved only where judgement is genuinely required (conflict resolution, wording).
4. **Value is measured by outcome.** A lesson is good if it prevents a failure, not if it reads well.
5. **The human is the arbiter, not the janitor.** Manual work is limited to resolving conflicts and promoting contested rules.

---

## 3. Memory layers

| Layer | Content | Injection | Size budget |
| :--- | :--- | :--- | :--- |
| **Canon** | Verified rules that always hold (`rules.md`) | Always, in every `execute_csharp` result and in the tool descriptions | ≤ 800 tokens |
| **Lessons** | Scoped knowledge retrieved by symptom, API symbol, category or task | Top 5 per call | ≤ 600 tokens |
| **Episodes** | Raw session evidence: error text, code fragment, element IDs, outcome | Never injected; used to justify and re-verify a lesson | unbounded |
| **Archive** | Superseded, unused or refuted entries | Not injected; readable via `knowledge_health` | unbounded |

Rule: a lesson enters **Canon** only after repeated confirmation (Section 9). Canon entries are short and imperative; lessons may carry examples and code.

---

## 4. Data model

```csharp
public enum KnowledgeConfidence { Draft, Confirmed, Canonical, Conflicted, Archived }

public sealed class KnowledgeEntry
{
    public string Id { get; init; }              // guid
    public string Key { get; init; }             // "annotations/dimension-offsets"
    public string Category { get; init; }        // "Annotations", "Transactions", "Geometry"
    public string Title { get; init; }

    public string[] AppliesWhen { get; init; }   // ["Dimensions", "Grids", "Linked model"]
    public string[] Symptoms { get; init; }      // exact error strings / API members
    public string Cause { get; init; }           // why it happens
    public string Rule { get; init; }            // what to do instead
    public string? CodeRef { get; init; }        // "Dimension.Curve", "src/...:123"
    public string[] RevitVersions { get; init; } // ["2023","2024"]

    public KnowledgeConfidence Confidence { get; init; }
    public int Hits { get; init; }               // times injected
    public int Successes { get; init; }          // injected and the call succeeded
    public int Failures { get; init; }           // injected and the call failed

    public string? Supersedes { get; init; }
    public string? SupersededBy { get; init; }
    public string[] ConflictsWith { get; init; }

    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }
    public DateTime? LastUsedAt { get; init; }
}
```

**Why `Symptoms` matters:** retrieval by topic name fails exactly when the agent is in trouble. At that moment the agent has an exception text, not a topic name. Entries must be findable by the literal error string (`The input curve is not bound.`) and by API symbols (`Dimension.Curve`, `LeaderEndPosition`, `RVTLINK`).

`AppliesWhen` bounds the scope, so a rule learned on one view or one project does not silently become global. Entries without scope are rejected.

---

## 5. Agent operating protocol

These are the behavioural obligations the agent must follow. They are enforced twice: as rules in the tool descriptions (so they are visible at generation time) and by server-side validation (so violation is impossible, not merely discouraged).

### 5.1 MUST

| # | Obligation | Enforcement |
| :--- | :--- | :--- |
| A1 | Before writing a non-trivial script, read the memory block attached to the last tool result, or call `recall_knowledge` with the task description. | Canon block is always attached; tool description states the requirement. |
| A2 | When a call fails, query memory by the literal error text before attempting a different approach. | `execute_csharp` returns `knowledge_gap` and a prefilled template. |
| A3 | Record a lesson only as a generalizable rule with `symptoms` or `appliesWhen`, `cause` and `rule`. | `record_lesson` rejects entries missing these fields. |
| A4 | When the server returns `similar`, either merge into an existing entry (`mergeInto`) or state `distinctReason`. | `record_lesson` returns `needs_resolution` instead of writing. |
| A5 | Keep each lesson scoped: state project, view scale, Revit version and element category conditions. | Template fields are required; unscoped entries stay `Draft`. |
| A6 | On a returned `conflict`, stop and report it to the human instead of choosing a side. | Conflict is surfaced in the tool result and in `knowledge_health`. |

### 5.2 MUST NOT

| # | Prohibition |
| :--- | :--- |
| N1 | Record ephemeral facts: element IDs, one-off coordinates, single-run counts, names of a specific project's views. |
| N2 | Record a second entry when a similar one exists but differs only in wording. |
| N3 | Record a rule that contradicts Canon without declaring the conflict. |
| N4 | Treat `record_lesson` as a log of what was done. It stores reusable rules, not an activity history. |
| N5 | Rewrite an entry to match a failed attempt; a failure is evidence against a rule, not for it. |

### 5.3 Agent instructions shipped to clients

The following block is appended to the memory-related tool descriptions and to the server instructions returned at initialize:

```
Long-term memory:
- Canonical rules are attached to every execute_csharp result. Read them before writing code.
- On failure, search memory by the exact exception text before changing approach.
- When recording, prefer merging into an existing entry; create a new one only with a stated
  distinct reason. Never store element IDs, coordinates or one-off counts.
- Lessons are scoped: state category, view, scale and Revit version.
```

---

## 6. Server-side protocol

```mermaid
flowchart TD
    A[Agent calls execute_csharp] --> B[Retrieve canon + top lessons]
    B --> C[Execute script]
    C --> D{Success?}
    D -->|yes| E[Successes++ for injected lessons]
    D -->|no| F{Symptom match?}
    F -->|yes| G[Failures++ ; if ratio high -> needs_review]
    F -->|no| H[knowledge_gap: true + template]
    E --> I[Attach knowledge block to result]
    G --> I
    H --> I

    J[Agent calls record_lesson] --> K[Normalize + find similar]
    K --> L{Score >= 0.6?}
    L -->|yes, no mergeInto| M[needs_resolution: list similar]
    L -->|no| N[Write entry as Draft]
    M -->|mergeInto| O[Merge into existing + version history]
    M -->|distinctReason| N

    P[Consolidation job] --> Q[Cluster duplicates]
    Q --> R[Merge / flag conflicts]
    R --> S[Promote confirmed -> Canon]
    S --> T[Archive unused > 90 days]
```

Triggers for the consolidation job:

- Revit add-in startup (background, after the IPC server is up);
- every 10 accepted writes;
- once per 24 hours;
- on demand via `consolidate_knowledge`.

---

## 7. Tool contracts

### 7.1 `record_lesson` v2

| Parameter | Required | Notes |
| :--- | :--- | :--- |
| `title` | yes | Imperative, ≤ 80 chars |
| `category` | yes | From a fixed list (Annotations, Transactions, Geometry, Parameters, Documents, BIM-Map, Families, Performance) |
| `rule` | yes | What to do |
| `cause` | yes | Why the naive approach fails |
| `appliesWhen` | yes* | At least one scope tag |
| `symptoms` | yes* | At least one exact error string or API member |
| `codeRef` | no | API member or `file:line` |
| `revitVersions` | no | Defaults to the current session version |
| `mergeInto` | conditional | Entry id returned in `similar` |
| `distinctReason` | conditional | Required when `similar` is non-empty and no merge |

\* At least one of `appliesWhen` / `symptoms` is required.

Response envelope:

```json
{
  "status": "created | merged | needs_resolution | rejected",
  "entry": { "id": "...", "key": "...", "confidence": "Draft" },
  "similar": [ { "id": "...", "key": "...", "title": "...", "score": 0.74 } ],
  "reasons": ["missing_scope"]
}
```

Backwards compatibility: `topic` + `content` remain accepted and are mapped to `title` + `rule`, but such entries are always `Draft` and always require a `distinctReason` if similar entries exist.

### 7.2 `recall_knowledge`

```json
{ "task": "dimension chains for columns on a plan", "categories": ["Annotations"], "limit": 5, "budgetTokens": 800 }
```

Returns compact entries: `key`, `title`, `rule`, `symptoms`, `confidence`, `score`. Full text only on `includeBody: true`.

### 7.3 `knowledge_health`

Returns counts by confidence, conflicts, duplicate clusters with scores, entries unused for more than 90 days, and gaps (error clusters with no matching entry, derived from Episodes).

### 7.4 `consolidate_knowledge`

`{ "dryRun": true }` by default. Returns a proposed plan (merged, promoted, archived, conflicted) without applying it.

### 7.5 `execute_csharp` result envelope

```json
{
  "success": true,
  "result": { },
  "logs": [ ],
  "knowledge": {
    "canon": [ { "key": "...", "rule": "..." } ],
    "lessons": [ { "id": "...", "title": "...", "rule": "...", "score": 0.81 } ],
    "knowledgeGap": false,
    "injectedTokens": 412
  }
}
```

The `knowledge` block is present on every call, including failures. It is not optional and cannot be disabled by the agent (only by the human in settings).

---

## 8. Retrieval and scoring

Score components (sum, then normalized):

| Signal | Weight |
| :--- | :--- |
| Exact substring of a `symptom` in the error text | 0.45 |
| API symbol match (`Dimension.Curve`, `RVTLINK`, `LeaderEndPosition`) | 0.25 |
| Category match | 0.10 |
| `appliesWhen` token overlap with the task | 0.10 |
| Historical success rate (`Successes / Hits`) | 0.05 |
| Recency (`exp decay`, 90-day half-life) | 0.05 |

Rules:

- Canon is injected regardless of score, capped at 800 tokens; if the cap is exceeded, the oldest least-used rules are dropped and reported in `knowledge_health`.
- Lessons below 0.35 are not injected.
- Duplicate symbols in the script (e.g. two uses of `Dimension`) do not multiply the score.
- Deterministic ordering: score, then `Confidence`, then `Key` — no randomness, so results are reproducible in tests.

---

## 9. Consolidation algorithm

**Normalization.** Lowercase, strip punctuation, resolve aliases (`ру`/`ru`, unit synonyms), extract API identifiers with `[A-Za-z_][A-Za-z0-9_]*\.[A-Za-z_][A-Za-z0-9_]*` and exception type names.

**Similarity.** Jaccard over normalized tokens of `title + symptoms + cause + rule`, plus a bonus of 0.2 when the API symbol sets intersect. Threshold 0.6 for a duplicate candidate.

**Merge policy.** Keep the entry with the highest `Successes` as the target. Concatenate distinct `Symptoms`; keep the strictest `Rule`; append examples. The loser is marked `SupersededBy` and moved to Archive. Version history is appended to `entry.history.jsonl`.

**Conflict policy.** Same `appliesWhen` and overlapping `symptoms`, but `Rule` differs in a way that changes the action → both become `Conflicted`, neither is injected, both appear in `knowledge_health` and in the agent's next relevant call as a blocking notice. Resolution is human-only.

**Promotion.** `Confirmed → Canonical` when `Successes ≥ 3`, `Failures = 0`, no conflict, and the rule does not reference project-specific values.

**Demotion.** `Failures / Hits > 0.4` → back to `Draft`, flag `needs_review`. No use for 90 days and never confirmed → Archive.

**Scope split.** If a cluster contains rules that differ only by scope (view scale, category), keep one entry with a conditions table instead of two entries.

---

## 10. Feedback loop

- The server records which entry ids were injected into each `execute_csharp` call (Episodes).
- On success: `Hits++`, `Successes++`, `LastUsedAt = now` for each injected lesson.
- On failure: `Hits++`, `Failures++`; if the exception text matches a `symptom`, the entry is attributed as "attempted and insufficient" rather than "not applicable".
- Attribution is per call, not per entry: a call that injected three lessons and failed increments all three, but the entry whose `symptom` matched gets the `needs_review` flag.
- No counter changes when a lesson was injected but the failure was unrelated (no symptom match and the failing API member is absent from the entry).

This is the only mechanism that distinguishes a useful rule from a plausible-sounding one.

---

## 11. Storage and migration

```
%LocalAppData%\RevitMCP\knowledge\
  entries\<category>\<key>.json
  entries\<category>\<key>.history.jsonl
  episodes\<yyyy-MM>\<session>.jsonl
  rules.md                      # rendered Canon
  archive\<yyyy>\...
  index.json                    # id -> key map, built on write
```

Migration from the current layout (`<topic>.md` with YAML front matter):

1. Parse front matter (`topic`, `category`, `created`, `revitVersions`) and body.
2. Create an entry with `Confidence = Draft`, empty `Symptoms`, `AppliesWhen = [category]`.
3. Run one consolidation pass in `dryRun` mode and report duplicate clusters to the human.
4. Keep the original `.md` files in `archive/legacy/` — no data is deleted.

---

## 12. UI surfaces

The agent pane gets a **Knowledge** tab:

| Area | Content |
| :--- | :--- |
| Header | Counts: Canon / Confirmed / Draft / Conflicts / Gaps |
| Conflicts | Side-by-side rules, buttons **Keep A**, **Keep B**, **Merge** |
| Duplicates | Cluster with similarity score, **Merge** |
| Drafts | List with `Successes / Failures`; **Promote**, **Archive** |
| Gaps | Error clusters with no entry; **Create entry** opens a prefilled form |

All actions are also available through `knowledge_health` and `consolidate_knowledge` for agent-driven workflows, but destructive actions (archive, merge of Canon) remain human-only.

---

## 13. Acceptance criteria

| # | Scenario | Expected |
| :--- | :--- | :--- |
| 1 | Canon exists; agent calls `execute_csharp` | Result contains `knowledge.canon` with the rule text |
| 2 | Script fails with `The input curve is not bound.` and an entry has this symptom | `knowledge.lessons` contains it; `Failures` incremented |
| 3 | Script fails with an unknown error | `knowledgeGap: true` and a template with `exceptionType` and `member` |
| 4 | `record_lesson` without `symptoms` and `appliesWhen` | `status: rejected`, `reasons: ["missing_scope"]`, nothing written |
| 5 | `record_lesson` with a near-duplicate title | `status: needs_resolution`, `similar[0].score ≥ 0.6`, nothing written |
| 6 | Same call with `mergeInto` | `status: merged`, one file, history appended |
| 7 | Two entries with contradictory rules | Both `Conflicted`, neither injected, both in `knowledge_health` |
| 8 | Entry with `Successes = 3`, `Failures = 0` | Promoted to Canon after consolidation; appears in `rules.md` |
| 9 | Entry unused for 91 days | Archived; absent from retrieval; present in archive listing |
| 10 | Migration of legacy `.md` files | Entries created as `Draft`; originals preserved |

Determinism requirement: scoring and clustering are pure functions; the same inputs produce the same ordering across runs and machines.

---

## 14. Metrics

| Metric | Target |
| :--- | :--- |
| Share of sessions where a recorded error repeats | decreasing, measured per release |
| Lesson reuse rate (`entries with Hits > 0` / total) | > 60% |
| Duplicate rate (new entries rejected as similar) | < 25% of writes |
| Conflicts open | 0 at release time |
| Canon size | ≤ 800 tokens |
| Injection overhead per `execute_csharp` | ≤ 1000 tokens |

---

## 15. Rollout

| Stage | Scope | Value |
| :--- | :--- | :--- |
| 1 | Canon block + `knowledge` envelope in `execute_csharp`; `GetAggregatedRules` wired up | Stops "memory exists but is never read" |
| 2 | `KnowledgeEntry` model, `record_lesson` v2 with similar-detection gate, version history | Stops duplicate growth |
| 3 | Consolidation job, `knowledge_health`, archive | Turns the pile into a structure |
| 4 | Counters, outcome attribution, gap templates | Makes "did it help" measurable |
| 5 | Knowledge tab in the pane, conflict resolution UI | Human arbitration in one place |

Stages 1 and 2 are independent of the UI and can ship first.

---

## 16. Open questions

1. Should Canon be versioned per Revit year (2019–2027) or shared with a `revitVersions` filter?
2. Should Episodes be pruned after consolidation, or kept for re-verification of demoted rules?
3. Do we allow agent-initiated merges of Canon entries, or human-only?
4. Should `knowledge_gap` be reported as a GitHub issue automatically, or only in `knowledge_health`?
