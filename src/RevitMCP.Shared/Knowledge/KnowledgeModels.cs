using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RevitMCP.Shared.Knowledge
{
    public enum KnowledgeStatus
    {
        Draft,
        Confirmed,
        Canonical,
        Conflicted,
        Archived
    }

    public class KnowledgeLesson
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("topic")]
        public string Topic { get; set; } = string.Empty;

        [JsonPropertyName("category")]
        public string Category { get; set; } = "General";

        [JsonPropertyName("revitVersions")]
        [JsonConverter(typeof(StringListConverter))]
        public List<string> RevitVersions { get; set; } = new List<string>();

        [JsonPropertyName("created")]
        public string Created { get; set; } = DateTime.UtcNow.ToString("yyyy-MM-dd");

        [JsonPropertyName("content")]
        public string Content { get; set; } = string.Empty;

        [JsonPropertyName("filePath")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? FilePath { get; set; }

        [JsonPropertyName("key")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Key { get; set; }

        [JsonPropertyName("appliesWhen")]
        [JsonConverter(typeof(StringListConverter))]
        public List<string> AppliesWhen { get; set; } = new List<string>();

        [JsonPropertyName("symptoms")]
        [JsonConverter(typeof(StringListConverter))]
        public List<string> Symptoms { get; set; } = new List<string>();

        [JsonPropertyName("cause")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Cause { get; set; }

        [JsonPropertyName("rule")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Rule { get; set; }

        [JsonPropertyName("codeRef")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? CodeRef { get; set; }

        [JsonPropertyName("status")]
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public KnowledgeStatus Status { get; set; } = KnowledgeStatus.Draft;

        [JsonPropertyName("hits")]
        public int Hits { get; set; }

        [JsonPropertyName("successes")]
        public int Successes { get; set; }

        [JsonPropertyName("failures")]
        public int Failures { get; set; }

        [JsonPropertyName("supersedes")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Supersedes { get; set; }

        [JsonPropertyName("supersededBy")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SupersededBy { get; set; }

        [JsonPropertyName("conflictsWith")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? ConflictsWith { get; set; }

        [JsonPropertyName("needsReview")]
        public bool NeedsReview { get; set; }

        [JsonPropertyName("distinctReason")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? DistinctReason { get; set; }

        [JsonPropertyName("updatedAt")]
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

        [JsonPropertyName("lastUsedAt")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTime? LastUsedAt { get; set; }

        /// <summary>Rule text used for injection: explicit Rule, else the first paragraph of Content.</summary>
        [JsonIgnore]
        public string EffectiveRule
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(Rule))
                {
                    return Rule!.Trim();
                }

                string body = Content ?? string.Empty;

                // Skip markdown headings and blank lines: legacy lessons start with "### Проблема".
                var lines = new List<string>();
                foreach (string raw in body.Replace("\r\n", "\n").Split('\n'))
                {
                    string line = raw.Trim();
                    if (line.Length == 0)
                    {
                        if (lines.Count > 0)
                        {
                            break;
                        }

                        continue;
                    }

                    if (line.StartsWith("#", StringComparison.Ordinal) || line.StartsWith("```", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    lines.Add(line);
                }

                string first = string.Join(" ", lines).Trim();
                if (first.Length == 0)
                {
                    first = body.Trim();
                }

                return first.Length > 240 ? first.Substring(0, 237) + "..." : first;
            }
        }

        [JsonIgnore]
        public bool IsInjected => Status != KnowledgeStatus.Conflicted && Status != KnowledgeStatus.Archived;
    }

    public class RecordLessonRequest
    {
        [JsonPropertyName("topic")]
        public string Topic { get; set; } = string.Empty;

        [JsonPropertyName("content")]
        public string Content { get; set; } = string.Empty;

        [JsonPropertyName("category")]
        public string Category { get; set; } = "General";

        [JsonPropertyName("revitVersions")]
        [JsonConverter(typeof(StringListConverter))]
        public List<string>? RevitVersions { get; set; }

        [JsonPropertyName("appliesWhen")]
        [JsonConverter(typeof(StringListConverter))]
        public List<string>? AppliesWhen { get; set; }

        [JsonPropertyName("symptoms")]
        [JsonConverter(typeof(StringListConverter))]
        public List<string>? Symptoms { get; set; }

        [JsonPropertyName("cause")]
        public string? Cause { get; set; }

        [JsonPropertyName("rule")]
        public string? Rule { get; set; }

        [JsonPropertyName("codeRef")]
        public string? CodeRef { get; set; }

        [JsonPropertyName("mergeInto")]
        public string? MergeInto { get; set; }

        [JsonPropertyName("distinctReason")]
        public string? DistinctReason { get; set; }
    }

    public class SimilarEntry
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("topic")]
        public string Topic { get; set; } = string.Empty;

        [JsonPropertyName("status")]
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public KnowledgeStatus Status { get; set; }

        [JsonPropertyName("score")]
        public double Score { get; set; }
    }

    public class RecordLessonResult
    {
        [JsonPropertyName("status")]
        public string Status { get; set; } = "created";

        [JsonPropertyName("entry")]
        public KnowledgeLesson? Entry { get; set; }

        [JsonPropertyName("similar")]
        public List<SimilarEntry> Similar { get; set; } = new List<SimilarEntry>();

        [JsonPropertyName("reasons")]
        public List<string> Reasons { get; set; } = new List<string>();
    }

    public class RecallKnowledgeRequest
    {
        [JsonPropertyName("task")]
        public string Task { get; set; } = string.Empty;

        /// <summary>
        /// When true, bypasses ranking/version/status filtering and returns the raw matching
        /// lessons (including Archived/Superseded/Conflicted) by substring — the former
        /// query_knowledge audit search. An empty <see cref="Task"/> lists everything.
        /// </summary>
        [JsonPropertyName("rawSearch")]
        public bool RawSearch { get; set; }

        [JsonPropertyName("errorText")]
        public string? ErrorText { get; set; }

        [JsonPropertyName("categories")]
        [JsonConverter(typeof(StringListConverter))]
        public List<string>? Categories { get; set; }

        [JsonPropertyName("limit")]
        public int? Limit { get; set; }

        [JsonPropertyName("maxChars")]
        public int? MaxChars { get; set; }

        [JsonPropertyName("includeBody")]
        public bool IncludeBody { get; set; }
    }

    public class CanonRecord
    {
        [JsonPropertyName("key")]
        public string Key { get; set; } = string.Empty;

        [JsonPropertyName("topic")]
        public string Topic { get; set; } = string.Empty;

        [JsonPropertyName("rule")]
        public string Rule { get; set; } = string.Empty;
    }

    public class LessonRecord
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("topic")]
        public string Topic { get; set; } = string.Empty;

        [JsonPropertyName("rule")]
        public string Rule { get; set; } = string.Empty;

        [JsonPropertyName("symptoms")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        [JsonConverter(typeof(StringListConverter))]
        public List<string>? Symptoms { get; set; }

        [JsonPropertyName("status")]
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public KnowledgeStatus Status { get; set; }

        [JsonPropertyName("score")]
        public double Score { get; set; }

        [JsonPropertyName("body")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Body { get; set; }
    }

    public class GapTemplate
    {
        [JsonPropertyName("exceptionType")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ExceptionType { get; set; }

        [JsonPropertyName("member")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Member { get; set; }

        [JsonPropertyName("suggestedSymptoms")]
        public List<string> SuggestedSymptoms { get; set; } = new List<string>();

        [JsonPropertyName("hint")]
        public string Hint { get; set; } = string.Empty;
    }

    public class KnowledgeEnvelope
    {
        [JsonPropertyName("canon")]
        public List<CanonRecord> Canon { get; set; } = new List<CanonRecord>();

        [JsonPropertyName("lessons")]
        public List<LessonRecord> Lessons { get; set; } = new List<LessonRecord>();

        [JsonPropertyName("conflicts")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? Conflicts { get; set; }

        [JsonPropertyName("knowledgeGap")]
        public bool KnowledgeGap { get; set; }

        [JsonPropertyName("gapTemplate")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public GapTemplate? GapTemplate { get; set; }

        [JsonPropertyName("injectedChars")]
        public int InjectedChars { get; set; }
    }
}

namespace RevitMCP.Shared.Knowledge
{
    /// <summary>
    /// Accepts either a JSON string or an array of strings for list fields, because agents
    /// routinely pass a single error line as a plain string.
    /// </summary>
    public sealed class StringListConverter : JsonConverter<List<string>>
    {
        public override List<string> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var list = new List<string>();

            if (reader.TokenType == JsonTokenType.String)
            {
                string? single = reader.GetString();
                if (!string.IsNullOrWhiteSpace(single))
                {
                    list.Add(single!);
                }

                return list;
            }

            if (reader.TokenType != JsonTokenType.StartArray)
            {
                throw new JsonException("Expected a string or an array of strings.");
            }

            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType == JsonTokenType.String)
                {
                    string? value = reader.GetString();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        list.Add(value!);
                    }
                }
            }

            return list;
        }

        public override void Write(Utf8JsonWriter writer, List<string> value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            foreach (string item in value)
            {
                writer.WriteStringValue(item);
            }

            writer.WriteEndArray();
        }
    }

    /// <summary>Entry count per lifecycle status.</summary>
    public class KnowledgeStatusCounts
    {
        public int Draft { get; set; }
        public int Confirmed { get; set; }
        public int Canonical { get; set; }
        public int Conflicted { get; set; }
        public int Archived { get; set; }
        public int Total { get; set; }
    }

    /// <summary>Two entries that disagree and wait for a human decision.</summary>
    public class HealthConflict
    {
        public string Id { get; set; } = string.Empty;
        public string Topic { get; set; } = string.Empty;
        public List<string> With { get; set; } = new List<string>();
    }

    /// <summary>A group of entries similar enough to be folded into one.</summary>
    public class HealthDuplicate
    {
        public string Keep { get; set; } = string.Empty;
        public string KeepTopic { get; set; } = string.Empty;
        public List<string> Drop { get; set; } = new List<string>();
        public double Score { get; set; }
    }

    /// <summary>An entry that has not been used for a long time.</summary>
    public class HealthStale
    {
        public string Id { get; set; } = string.Empty;
        public string Topic { get; set; } = string.Empty;
        public int DaysSinceUse { get; set; }
        public KnowledgeStatus Status { get; set; }
    }

    /// <summary>An error that was seen without a matching entry.</summary>
    public class HealthGap
    {
        public string ExceptionType { get; set; } = string.Empty;
        public string Member { get; set; } = string.Empty;
        public string Sample { get; set; } = string.Empty;
        public int Count { get; set; }
        public DateTime LastSeen { get; set; }
    }

    /// <summary>Snapshot of the knowledge base health.</summary>
    public class KnowledgeHealthReport
    {
        public bool IsEmpty { get; set; }
        public KnowledgeStatusCounts ByStatus { get; set; } = new KnowledgeStatusCounts();
        public List<HealthConflict> Conflicts { get; set; } = new List<HealthConflict>();
        public List<HealthDuplicate> Duplicates { get; set; } = new List<HealthDuplicate>();
        public List<HealthStale> Stale { get; set; } = new List<HealthStale>();
        public List<HealthGap> Gaps { get; set; } = new List<HealthGap>();
        public List<string> ProjectBound { get; set; } = new List<string>();
        public int CanonChars { get; set; }
        public DateTime GeneratedAt { get; set; }
        public List<string> Recommendations { get; set; } = new List<string>();
    }

    /// <summary>One change that consolidation would make (or made, when applied).</summary>
    public class ConsolidationAction
    {
        public string Kind { get; set; } = string.Empty;
        public string Id { get; set; } = string.Empty;
        public string Topic { get; set; } = string.Empty;
        public List<string> Related { get; set; } = new List<string>();
        public string Reason { get; set; } = string.Empty;
    }

    /// <summary>Result of a consolidation pass.</summary>
    public class ConsolidationPlan
    {
        public bool DryRun { get; set; } = true;
        public List<ConsolidationAction> Actions { get; set; } = new List<ConsolidationAction>();
        public int Merged { get; set; }
        public int Promoted { get; set; }
        public int Demoted { get; set; }
        public int Archived { get; set; }
        public int Conflicted { get; set; }
    }

    /// <summary>Request for a consolidation pass.</summary>
    public class ConsolidateKnowledgeRequest
    {
        public bool DryRun { get; set; } = true;
    }
}
