using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace RevitMCP.Shared.Knowledge
{
    public class AgentKnowledgeManager
    {
        /// <summary>Entry-to-entry similarity at which a write must be resolved by the caller.</summary>
        public const double ReviewThreshold = 0.60;

        /// <summary>Above this similarity two entries are treated as a conflict, not a duplicate.</summary>
        public const double ConflictThreshold = 0.75;

        /// <summary>Rule similarity above which two scoped entries contradict each other.</summary>
        public const double ContradictionThreshold = 0.50;

        /// <summary>Successful uses required before an entry is promoted to Canonical.</summary>
        public const int PromotionSuccesses = 3;

        /// <summary>Failure ratio above which an entry is demoted for review.</summary>
        public const double DemotionFailureRatio = 0.40;

        /// <summary>Uses required before the failure ratio is trusted.</summary>
        public const int DemotionMinHits = 3;

        /// <summary>Days without use after which an unconfirmed entry is archived.</summary>
        public const int ArchiveAfterDays = 91;

        private readonly string _storageDir;
        private static readonly object _fileLock = new object();

        public AgentKnowledgeManager(string? storageDir = null)
        {
            _storageDir = string.IsNullOrWhiteSpace(storageDir)
                ? McpStorageContext.KnowledgeDirectory
                : storageDir!;

            if (!Directory.Exists(_storageDir))
            {
                Directory.CreateDirectory(_storageDir);
            }
        }

        public string StorageDirectory => _storageDir;

        public RecordLessonResult RecordLesson(RecordLessonRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.Topic))
            {
                throw new ArgumentException("Topic cannot be empty", nameof(request));
            }

            var incoming = new KnowledgeLesson
            {
                Id = SanitizeFileName(request.Topic.Trim()),
                Topic = request.Topic.Trim(),
                Category = string.IsNullOrWhiteSpace(request.Category) ? "General" : request.Category.Trim(),
                RevitVersions = request.RevitVersions?
                    .Where(v => !string.IsNullOrWhiteSpace(v))
                    .Select(v => v.Trim())
                    .Distinct()
                    .ToList() ?? new List<string>(),
                Content = request.Content?.Trim() ?? string.Empty,
                AppliesWhen = Clean(request.AppliesWhen),
                Symptoms = Clean(request.Symptoms),
                Cause = string.IsNullOrWhiteSpace(request.Cause) ? null : request.Cause!.Trim(),
                Rule = string.IsNullOrWhiteSpace(request.Rule) ? null : request.Rule!.Trim(),
                CodeRef = string.IsNullOrWhiteSpace(request.CodeRef) ? null : request.CodeRef!.Trim()
            };

            var result = new RecordLessonResult();

            // Gate 1: scope is mandatory (E1). AppliesWhen or Symptoms, one of them is enough.
            bool hasScope = incoming.AppliesWhen.Count > 0 || incoming.Symptoms.Count > 0;
            if (!hasScope)
            {
                result.Status = "rejected";
                result.Reasons.Add("missing_scope");
                return result;
            }

            // Gate 2: explicit merge with an existing entry.
            if (!string.IsNullOrWhiteSpace(request.MergeInto))
            {
                var target = FindById(request.MergeInto!);
                if (target == null)
                {
                    result.Status = "rejected";
                    result.Reasons.Add("merge_target_not_found");
                    return result;
                }

                target.Content = AppendSection(target.Content, incoming.Category, incoming.Content, incoming.Rule);
                if (incoming.AppliesWhen.Count > 0)
                {
                    target.AppliesWhen = target.AppliesWhen.Union(incoming.AppliesWhen, StringComparer.OrdinalIgnoreCase).ToList();
                }

                target.Symptoms = target.Symptoms.Union(incoming.Symptoms, StringComparer.OrdinalIgnoreCase).ToList();
                target.RevitVersions = target.RevitVersions.Union(incoming.RevitVersions, StringComparer.OrdinalIgnoreCase).ToList();
                target.UpdatedAt = DateTime.UtcNow;
                Save(target);

                result.Status = "merged";
                result.Entry = target;
                return result;
            }

            // Gate 3: look for near-duplicates. The agent must resolve them explicitly.
            var all = GetAllLessons();
            var similar = all
                .Where(e => e.Status != KnowledgeStatus.Archived && string.IsNullOrWhiteSpace(e.SupersededBy))
                .Select(e => new SimilarEntry { Id = e.Id, Topic = e.Topic, Status = e.Status, Score = Math.Round(KnowledgeText.Similarity(incoming, e), 3) })
                .Where(s => s.Score >= ReviewThreshold)
                .OrderByDescending(s => s.Score)
                .ToList();

            if (similar.Count > 0)
            {
                result.Similar = similar;

                bool highOverlap = similar[0].Score >= ConflictThreshold;
                bool callerExplained = !string.IsNullOrWhiteSpace(request.DistinctReason) && request.DistinctReason!.Trim().Length >= 20;

                if (!callerExplained)
                {
                    result.Status = "needs_resolution";
                    result.Reasons.Add(highOverlap ? "conflict_suspected" : "similar_entry_exists");
                    result.Reasons.Add("pass mergeInto to update the existing entry, or distinctReason (>=20 chars) explaining why both are needed");
                    return result;
                }
            }
            else if (!string.IsNullOrWhiteSpace(request.DistinctReason))
            {
                incoming.DistinctReason = request.DistinctReason!.Trim();
            }

            // Gate 4: a same-topic file is an update, never a silent overwrite.
            string filePath = Path.Combine(_storageDir, incoming.Id + ".md");
            var existingSameId = all.FirstOrDefault(e => string.Equals(e.Id, incoming.Id, StringComparison.OrdinalIgnoreCase));
            if (existingSameId != null)
            {
                incoming.Content = AppendSection(existingSameId.Content, incoming.Category, incoming.Content, incoming.Rule);
                incoming.AppliesWhen = existingSameId.AppliesWhen.Union(incoming.AppliesWhen, StringComparer.OrdinalIgnoreCase).ToList();
                incoming.Symptoms = existingSameId.Symptoms.Union(incoming.Symptoms, StringComparer.OrdinalIgnoreCase).ToList();
                incoming.Supersedes = existingSameId.Supersedes;
                incoming.Hits = existingSameId.Hits;
                incoming.Successes = existingSameId.Successes;
                incoming.Failures = existingSameId.Failures;
                incoming.Created = existingSameId.Created;
            }

            incoming.FilePath = filePath;
            incoming.Status = KnowledgeStatus.Draft;
            incoming.UpdatedAt = DateTime.UtcNow;

            if (similar.Count > 0 && similar[0].Score >= ConflictThreshold)
            {
                var against = all.FirstOrDefault(e => e.Id == similar[0].Id);
                bool sameRule = against != null &&
                                KnowledgeText.RuleSimilarity(incoming, against) >= ContradictionThreshold;

                if (sameRule)
                {
                    // Same scope and the same rule: a duplicate, not a disagreement.
                    // Consolidation folds it into the existing entry.
                    incoming.NeedsReview = true;
                    if (!string.IsNullOrWhiteSpace(request.DistinctReason))
                    {
                        incoming.DistinctReason = request.DistinctReason!.Trim();
                    }
                }
                else
                {
                    incoming.Status = KnowledgeStatus.Conflicted;
                    incoming.NeedsReview = true;
                    incoming.ConflictsWith = similar.Where(s => s.Score >= ConflictThreshold).Select(s => s.Id).ToList();

                    if (against != null)
                    {
                        // Same symptoms, different rule: the disagreement is real, both stay out of Canon.
                        against.ConflictsWith = (against.ConflictsWith ?? new List<string>()).Union(new[] { incoming.Id }).ToList();
                        against.NeedsReview = true;
                        if (against.Status != KnowledgeStatus.Archived)
                        {
                            against.Status = KnowledgeStatus.Conflicted;
                        }

                        Save(against);
                    }

                    if (!string.IsNullOrWhiteSpace(incoming.DistinctReason))
                    {
                        incoming.DistinctReason = request.DistinctReason!.Trim();
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(request.DistinctReason))
            {
                incoming.DistinctReason = request.DistinctReason!.Trim();
            }

            Save(incoming);

            result.Status = incoming.Status == KnowledgeStatus.Conflicted ? "conflict" : "created";
            result.Entry = incoming;
            if (incoming.Status == KnowledgeStatus.Conflicted)
            {
                result.Reasons.Add("different_rule_for_same_scope");
            }

            return result;
        }

        /// <summary>Records the outcome of a task that used these entries (E6).</summary>
        public void RecordOutcome(IEnumerable<string> ids, bool success)
        {
            RecordOutcome(ids, success, null, null);
        }

        /// <summary>
        /// Records the outcome and attributes it only to entries whose symptom matched the
        /// error or whose <see cref="KnowledgeLesson.CodeRef"/> appears in the executed code.
        /// Other entries get a bare hit: they were shown, but the outcome says nothing about them.
        /// </summary>
        public void RecordOutcome(IEnumerable<string> ids, bool success, string? errorText, string? code)
        {
            foreach (string id in ids.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var entry = FindById(id);
                if (entry == null)
                {
                    continue;
                }

                entry.Hits++;
                if (IsAttributed(entry, errorText, code))
                {
                    if (success)
                    {
                        entry.Successes++;
                    }
                    else
                    {
                        entry.Failures++;
                    }
                }

                entry.LastUsedAt = DateTime.UtcNow;
                Save(entry);
            }
        }

        private static bool IsAttributed(KnowledgeLesson entry, string? errorText, string? code)
        {
            if (!string.IsNullOrWhiteSpace(errorText) &&
                entry.Symptoms.Any(s => KnowledgeText.SymptomMatches(s, errorText!)))
            {
                return true;
            }

            return !string.IsNullOrWhiteSpace(entry.CodeRef) &&
                   !string.IsNullOrWhiteSpace(code) &&
                   code!.IndexOf(entry.CodeRef!, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>Remembers an error that had no matching entry, so it can become a lesson.</summary>
        public void RegisterGap(string? errorText, string? code)
        {
            if (string.IsNullOrWhiteSpace(errorText))
            {
                return;
            }

            var template = KnowledgeText.BuildGapTemplate(errorText, code);
            string sample = FirstLine(errorText!);
            var gaps = ReadGaps();
            var gap = gaps.FirstOrDefault(g =>
                string.Equals(g.ExceptionType, template.ExceptionType, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(g.Member, template.Member, StringComparison.OrdinalIgnoreCase));

            if (gap == null)
            {
                gap = new HealthGap
                {
                    ExceptionType = template.ExceptionType ?? string.Empty,
                    Member = template.Member ?? string.Empty,
                    Sample = sample
                };
                gaps.Add(gap);
            }

            gap.Count++;
            gap.LastSeen = DateTime.UtcNow;
            if (string.IsNullOrWhiteSpace(gap.Sample))
            {
                gap.Sample = sample;
            }

            WriteGaps(gaps);
        }

        public List<HealthGap> GetGaps()
        {
            return ReadGaps().OrderByDescending(g => g.Count).ThenBy(g => g.ExceptionType, StringComparer.Ordinal).ToList();
        }

        private List<HealthGap> ReadGaps()
        {
            string path = Path.Combine(_storageDir, "gaps.json");
            try
            {
                if (!File.Exists(path))
                {
                    return new List<HealthGap>();
                }

                lock (_fileLock)
                {
                    string json = File.ReadAllText(path, Encoding.UTF8);
                    return System.Text.Json.JsonSerializer.Deserialize<List<HealthGap>>(json) ?? new List<HealthGap>();
                }
            }
            catch
            {
                return new List<HealthGap>();
            }
        }

        private void WriteGaps(List<HealthGap> gaps)
        {
            string path = Path.Combine(_storageDir, "gaps.json");
            var options = new System.Text.Json.JsonSerializerOptions { WriteIndented = true };
            options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
            string json = System.Text.Json.JsonSerializer.Serialize(gaps, options);
            lock (_fileLock)
            {
                WriteAtomic(path, json);
            }
        }

        private static string FirstLine(string text)
        {
            string line = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? text.Trim();
            return line.Length <= 300 ? line : line.Substring(0, 297) + "...";
        }

        /// <summary>Snapshot of the knowledge base: duplicates, conflicts, stale entries, gaps.</summary>
        public KnowledgeHealthReport GetHealth(DateTime? now = null)
        {
            DateTime reference = now ?? DateTime.UtcNow;
            var all = GetAllLessons();
            var report = new KnowledgeHealthReport { GeneratedAt = reference };

            foreach (var entry in all)
            {
                report.ByStatus.Total++;
                switch (entry.Status)
                {
                    case KnowledgeStatus.Draft: report.ByStatus.Draft++; break;
                    case KnowledgeStatus.Confirmed: report.ByStatus.Confirmed++; break;
                    case KnowledgeStatus.Canonical: report.ByStatus.Canonical++; break;
                    case KnowledgeStatus.Conflicted: report.ByStatus.Conflicted++; break;
                    case KnowledgeStatus.Archived: report.ByStatus.Archived++; break;
                }
            }

            report.IsEmpty = all.Count == 0;

            report.Conflicts = all
                .Where(e => e.Status == KnowledgeStatus.Conflicted || (e.ConflictsWith != null && e.ConflictsWith.Count > 0))
                .OrderBy(e => e.Id, StringComparer.Ordinal)
                .Select(e => new HealthConflict { Id = e.Id, Topic = e.Topic, With = e.ConflictsWith ?? new List<string>() })
                .ToList();

            report.Duplicates = FindDuplicateClusters(all);

            report.Stale = all
                .Where(e => e.Status == KnowledgeStatus.Draft || e.Status == KnowledgeStatus.Conflicted)
                .Where(e => string.IsNullOrWhiteSpace(e.SupersededBy))
                .Select(e => new { Entry = e, Days = (int)(reference - LastTouched(e)).TotalDays })
                .Where(x => x.Days >= ArchiveAfterDays)
                .OrderByDescending(x => x.Days)
                .Select(x => new HealthStale { Id = x.Entry.Id, Topic = x.Entry.Topic, DaysSinceUse = x.Days, Status = x.Entry.Status })
                .ToList();

            report.Gaps = GetGaps();
            report.ProjectBound = all
                .Where(e => e.Status != KnowledgeStatus.Archived && string.IsNullOrWhiteSpace(e.SupersededBy))
                .Where(e => KnowledgeText.LooksProjectSpecific(e.EffectiveRule))
                .Select(e => e.Id)
                .ToList();

            report.CanonChars = RenderCanon(3200).Length;

            AddRecommendations(report);
            return report;
        }

        /// <summary>Folds duplicates, settles conflicts, promotes proven entries and archives dead ones.</summary>
        public ConsolidationPlan Consolidate(bool dryRun = true, DateTime? now = null)
        {
            DateTime reference = now ?? DateTime.UtcNow;
            var plan = new ConsolidationPlan { DryRun = dryRun };
            var all = GetAllLessons()
                .Where(e => e.Status != KnowledgeStatus.Archived && string.IsNullOrWhiteSpace(e.SupersededBy))
                .OrderBy(e => e.Id, StringComparer.Ordinal)
                .ToList();

            // 1. Duplicates: keep the proven entry, fold the rest into it.
            foreach (var cluster in FindDuplicateClusters(all))
            {
                var losers = cluster.Drop.Select(id => all.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase)))
                    .Where(e => e != null)
                    .Select(e => e!)
                    .ToList();
                if (losers.Count == 0)
                {
                    continue;
                }

                plan.Merged += losers.Count;
                plan.Actions.Add(new ConsolidationAction
                {
                    Kind = "merged",
                    Id = cluster.Keep,
                    Topic = cluster.KeepTopic,
                    Related = cluster.Drop,
                    Reason = "similarity " + cluster.Score.ToString("0.00", CultureInfo.InvariantCulture) + " >= " + ReviewThreshold.ToString("0.00", CultureInfo.InvariantCulture)
                });

                if (dryRun)
                {
                    continue;
                }

                var winner = all.First(e => string.Equals(e.Id, cluster.Keep, StringComparison.OrdinalIgnoreCase));
                foreach (var loser in losers)
                {
                    winner.Content = AppendSection(winner.Content, "Merged from " + loser.Topic, loser.Content, loser.Rule);
                    winner.AppliesWhen = winner.AppliesWhen.Union(loser.AppliesWhen, StringComparer.OrdinalIgnoreCase).ToList();
                    winner.Symptoms = winner.Symptoms.Union(loser.Symptoms, StringComparer.OrdinalIgnoreCase).ToList();
                    winner.RevitVersions = winner.RevitVersions.Union(loser.RevitVersions, StringComparer.OrdinalIgnoreCase).ToList();
                    loser.Status = KnowledgeStatus.Archived;
                    loser.SupersededBy = winner.Id;
                    loser.UpdatedAt = reference;
                    Save(loser);
                }

                winner.UpdatedAt = reference;
                Save(winner);
            }

            // 2. Conflicts: same scope, opposite rules.
            var live = all.Where(e => e.Status != KnowledgeStatus.Archived).ToList();
            for (int i = 0; i < live.Count; i++)
            {
                for (int j = i + 1; j < live.Count; j++)
                {
                    var a = live[i];
                    var b = live[j];
                    if (!SharesScope(a, b) || KnowledgeText.RuleSimilarity(a, b) >= ContradictionThreshold)
                    {
                        continue;
                    }

                    bool alreadyPaired = (a.ConflictsWith ?? new List<string>()).Contains(b.Id, StringComparer.OrdinalIgnoreCase) &&
                                         (b.ConflictsWith ?? new List<string>()).Contains(a.Id, StringComparer.OrdinalIgnoreCase);
                    if (alreadyPaired)
                    {
                        continue;
                    }

                    plan.Conflicted++;
                    plan.Actions.Add(new ConsolidationAction
                    {
                        Kind = "conflicted",
                        Id = a.Id,
                        Topic = a.Topic,
                        Related = new List<string> { b.Id },
                        Reason = "same scope, different rules"
                    });

                    if (dryRun)
                    {
                        continue;
                    }

                    a.ConflictsWith = (a.ConflictsWith ?? new List<string>()).Union(new[] { b.Id }).ToList();
                    b.ConflictsWith = (b.ConflictsWith ?? new List<string>()).Union(new[] { a.Id }).ToList();
                    a.Status = KnowledgeStatus.Conflicted;
                    b.Status = KnowledgeStatus.Conflicted;
                    a.NeedsReview = true;
                    b.NeedsReview = true;
                    a.UpdatedAt = reference;
                    b.UpdatedAt = reference;
                    Save(a);
                    Save(b);
                }
            }

            // 3. Promotion: a proven entry becomes Canonical, a single success confirms it.
            foreach (var entry in live.Where(e => e.Status != KnowledgeStatus.Conflicted && e.Status != KnowledgeStatus.Archived))
            {
                if (entry.Failures != 0)
                {
                    continue;
                }

                bool conflicted = (entry.ConflictsWith ?? new List<string>()).Count > 0;
                bool projectBound = KnowledgeText.LooksProjectSpecific(entry.EffectiveRule);

                if (entry.Successes >= PromotionSuccesses && !conflicted && !projectBound && entry.Status != KnowledgeStatus.Canonical)
                {
                    plan.Promoted++;
                    plan.Actions.Add(new ConsolidationAction
                    {
                        Kind = "promoted",
                        Id = entry.Id,
                        Topic = entry.Topic,
                        Reason = "successes " + entry.Successes + ", failures 0"
                    });

                    if (!dryRun)
                    {
                        entry.Status = KnowledgeStatus.Canonical;
                        entry.UpdatedAt = reference;
                        Save(entry);
                    }

                    continue;
                }

                if (entry.Successes >= 1 && entry.Status == KnowledgeStatus.Draft && !conflicted)
                {
                    plan.Actions.Add(new ConsolidationAction
                    {
                        Kind = "confirmed",
                        Id = entry.Id,
                        Topic = entry.Topic,
                        Reason = "successes " + entry.Successes + ", failures 0"
                    });

                    if (!dryRun)
                    {
                        entry.Status = KnowledgeStatus.Confirmed;
                        entry.UpdatedAt = reference;
                        Save(entry);
                    }
                }
            }

            // 4. Demotion: a rule that keeps failing goes back to review.
            foreach (var entry in live.Where(e => e.Hits >= DemotionMinHits && e.Status != KnowledgeStatus.Archived))
            {
                double ratio = entry.Hits == 0 ? 0 : (double)entry.Failures / entry.Hits;
                if (ratio <= DemotionFailureRatio || entry.Status == KnowledgeStatus.Conflicted)
                {
                    continue;
                }

                plan.Demoted++;
                plan.Actions.Add(new ConsolidationAction
                {
                    Kind = "demoted",
                    Id = entry.Id,
                    Topic = entry.Topic,
                    Reason = "failures " + entry.Failures + " of " + entry.Hits + " uses"
                });

                if (!dryRun)
                {
                    entry.Status = KnowledgeStatus.Draft;
                    entry.NeedsReview = true;
                    entry.UpdatedAt = reference;
                    Save(entry);
                }
            }

            // 5. Archive: never proven, not used for a quarter.
            foreach (var entry in live)
            {
                if (entry.Status != KnowledgeStatus.Draft && entry.Status != KnowledgeStatus.Conflicted)
                {
                    continue;
                }

                if (entry.Successes > 0 || (entry.Hits > 0 && entry.Status == KnowledgeStatus.Conflicted))
                {
                    continue;
                }

                int days = (int)(reference - LastTouched(entry)).TotalDays;
                if (days < ArchiveAfterDays)
                {
                    continue;
                }

                plan.Archived++;
                plan.Actions.Add(new ConsolidationAction
                {
                    Kind = "archived",
                    Id = entry.Id,
                    Topic = entry.Topic,
                    Reason = "not used for " + days + " days"
                });

                if (!dryRun)
                {
                    entry.Status = KnowledgeStatus.Archived;
                    entry.UpdatedAt = reference;
                    Save(entry);
                }
            }

            if (!dryRun)
            {
                RebuildIndex(reference);
            }

            return plan;
        }

        /// <summary>Rewrites index.json from the Markdown files. The index is never the source of truth.</summary>
        public string RebuildIndex(DateTime? now = null)
        {
            var all = GetAllLessons();
            var index = all.Select(e => new
            {
                id = e.Id,
                file = Path.GetFileName(e.FilePath),
                key = e.Key,
                status = e.Status.ToString(),
                hits = e.Hits,
                successes = e.Successes,
                failures = e.Failures,
                updatedAt = e.UpdatedAt
            }).ToList();

            string path = Path.Combine(_storageDir, "index.json");
            var options = new System.Text.Json.JsonSerializerOptions { WriteIndented = true };
            string json = System.Text.Json.JsonSerializer.Serialize(
                new { generatedAt = now ?? DateTime.UtcNow, entries = index },
                options);

            lock (_fileLock)
            {
                WriteAtomic(path, json);
            }

            return path;
        }

        private static void AddRecommendations(KnowledgeHealthReport report)
        {
            if (report.Conflicts.Count > 0)
            {
                report.Recommendations.Add("Resolve " + report.Conflicts.Count + " conflict(s): keep one rule per scope, then merge or archive the other.");
            }

            if (report.Duplicates.Count > 0)
            {
                report.Recommendations.Add("Run consolidate_knowledge to fold " + report.Duplicates.Sum(d => d.Drop.Count) + " duplicate(s) into their best entry.");
            }

            if (report.Gaps.Count > 0)
            {
                report.Recommendations.Add("Turn the " + report.Gaps.Count + " recorded gap(s) into lessons: the error was seen but no rule covers it.");
            }

            if (report.ProjectBound.Count > 0)
            {
                report.Recommendations.Add("These entries contain element ids or coordinates and will never be promoted: " + string.Join(", ", report.ProjectBound));
            }

            if (report.Stale.Count > 0)
            {
                report.Recommendations.Add(report.Stale.Count + " draft(s) have not been used for " + ArchiveAfterDays + " days and can be archived.");
            }

            if (report.ByStatus.Total > 0 && report.CanonChars > 2800)
            {
                report.Recommendations.Add("Canon uses " + report.CanonChars + " of 3200 characters; tighten the rules or archive dead entries.");
            }
        }

        private static List<HealthDuplicate> FindDuplicateClusters(IEnumerable<KnowledgeLesson> entries)
        {
            var pool = entries
                .Where(e => e.Status != KnowledgeStatus.Archived && string.IsNullOrWhiteSpace(e.SupersededBy))
                .OrderBy(e => e.Id, StringComparer.Ordinal)
                .ToList();

            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var clusters = new List<HealthDuplicate>();

            foreach (var seed in pool)
            {
                if (visited.Contains(seed.Id))
                {
                    continue;
                }

                var group = pool
                    .Where(e => !visited.Contains(e.Id))
                    .Select(e => new { Entry = e, Score = Math.Round(KnowledgeText.Similarity(seed, e), 3) })
                    .Where(x => x.Score >= ReviewThreshold)
                    .ToList();

                if (group.Count < 2)
                {
                    continue;
                }

                var ranked = group
                    .OrderByDescending(x => x.Entry.Successes)
                    .ThenByDescending(x => x.Entry.UpdatedAt)
                    .ThenBy(x => x.Entry.Id, StringComparer.Ordinal)
                    .ToList();

                var keep = ranked[0].Entry;
                visited.Add(keep.Id);
                var drop = new List<string>();
                foreach (var item in ranked.Skip(1))
                {
                    visited.Add(item.Entry.Id);
                    drop.Add(item.Entry.Id);
                }

                clusters.Add(new HealthDuplicate
                {
                    Keep = keep.Id,
                    KeepTopic = keep.Topic,
                    Drop = drop,
                    Score = ranked[0].Score
                });
            }

            return clusters;
        }

        private static bool SharesScope(KnowledgeLesson a, KnowledgeLesson b)
        {
            bool sameScope = a.AppliesWhen.Any(x => b.AppliesWhen.Any(y => string.Equals(x.Trim(), y.Trim(), StringComparison.OrdinalIgnoreCase)));
            if (!sameScope)
            {
                return false;
            }

            if (a.Symptoms.Count == 0 || b.Symptoms.Count == 0)
            {
                return true;
            }

            return a.Symptoms.Any(x => b.Symptoms.Any(y => string.Equals(x.Trim(), y.Trim(), StringComparison.OrdinalIgnoreCase)));
        }

        private static DateTime LastTouched(KnowledgeLesson entry)
        {
            if (entry.LastUsedAt.HasValue && entry.LastUsedAt.Value > DateTime.MinValue)
            {
                return entry.LastUsedAt.Value;
            }

            if (entry.UpdatedAt > DateTime.MinValue)
            {
                return entry.UpdatedAt;
            }

            return DateTime.TryParse(
                       entry.Created,
                       CultureInfo.InvariantCulture,
                       DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                       out var created)
                ? created
                : DateTime.UtcNow;
        }

        public KnowledgeLesson? FindById(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return null;
            }

            return GetAllLessons().FirstOrDefault(l => string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        public List<KnowledgeLesson> GetAllLessons()
        {
            var list = new List<KnowledgeLesson>();

            if (!Directory.Exists(_storageDir))
            {
                return list;
            }

            string[] files;
            lock (_fileLock)
            {
                files = Directory.GetFiles(_storageDir, "*.md");
            }

            foreach (var file in files)
            {
                try
                {
                    var lesson = ParseLessonFile(file);
                    if (lesson != null)
                    {
                        list.Add(lesson);
                    }
                }
                catch
                {
                    // Ignore malformed files
                }
            }

            return list.OrderByDescending(l => l.Created, StringComparer.Ordinal).ToList();
        }

        public List<KnowledgeLesson> Query(string query, string? category = null)
        {
            var all = GetAllLessons();
            string lowerQuery = (query ?? string.Empty).Trim().ToLowerInvariant();
            string? lowerCategory = category?.Trim().ToLowerInvariant();

            return all.Where(lesson =>
            {
                if (!string.IsNullOrWhiteSpace(lowerCategory) &&
                    !lesson.Category.ToLowerInvariant().Contains(lowerCategory))
                {
                    return false;
                }

                if (string.IsNullOrWhiteSpace(lowerQuery))
                {
                    return true;
                }

                return lesson.Topic.ToLowerInvariant().Contains(lowerQuery) ||
                       lesson.Category.ToLowerInvariant().Contains(lowerQuery) ||
                       lesson.Content.ToLowerInvariant().Contains(lowerQuery);
            }).ToList();
        }

        /// <summary>Canonical rules only, newest first, rendered as a compact markdown block.</summary>
        public string RenderCanon(int maxChars = 2000, string? targetRevitVersion = null)
        {
            var canon = GetAllLessons()
                .Where(l => l.Status != KnowledgeStatus.Archived && l.Status != KnowledgeStatus.Conflicted)
                .Where(l => string.IsNullOrWhiteSpace(l.SupersededBy))
                .Where(l => IsVersionApplicable(l, targetRevitVersion))
                .OrderByDescending(l => l.Status == KnowledgeStatus.Canonical)
                .ThenByDescending(l => l.Status == KnowledgeStatus.Confirmed)
                .ThenByDescending(l => l.Successes)
                .ThenByDescending(l => l.UpdatedAt)
                .ToList();

            var sb = new StringBuilder();
            foreach (var entry in canon)
            {
                string line = "- **" + entry.Topic + "**: " + Compact(entry.EffectiveRule);
                if (sb.Length + line.Length + 1 > maxChars)
                {
                    break;
                }

                sb.AppendLine(line);
            }

            return sb.ToString().TrimEnd();
        }

        public string GetAggregatedRules(string? targetRevitVersion = null)
        {
            var lessons = GetAllLessons()
                .Where(l => l.Status != KnowledgeStatus.Archived && string.IsNullOrWhiteSpace(l.SupersededBy))
                .Where(l => IsVersionApplicable(l, targetRevitVersion))
                .ToList();

            if (lessons.Count == 0)
            {
                return "# Revit MCP Knowledge Base & Rules\n\nNo rules recorded yet. Use `record_lesson` to record insights and best practices.";
            }

            var sb = new StringBuilder();
            sb.AppendLine("# Revit MCP Knowledge Base & API Best Practices");
            sb.AppendLine($"*Generated at: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC*\n");

            var grouped = lessons.GroupBy(l => l.Category).OrderBy(g => g.Key);

            foreach (var group in grouped)
            {
                sb.AppendLine($"## Category: {group.Key}\n");
                foreach (var lesson in group)
                {
                    sb.AppendLine($"### {lesson.Topic}");
                    sb.AppendLine($"*Created: {lesson.Created}* | *Versions: {(lesson.RevitVersions.Count > 0 ? string.Join(", ", lesson.RevitVersions) : "All")}* | *Status: {lesson.Status}*\n");
                    if (lesson.AppliesWhen.Count > 0)
                    {
                        sb.AppendLine($"*Applies when: {string.Join("; ", lesson.AppliesWhen)}*\n");
                    }

                    if (lesson.Symptoms.Count > 0)
                    {
                        sb.AppendLine($"*Symptoms: {string.Join("; ", lesson.Symptoms)}*\n");
                    }

                    sb.AppendLine(lesson.Content);
                    sb.AppendLine("\n---");
                }
            }

            return sb.ToString();
        }

        /// <summary>True when the entry does not restrict itself to other Revit versions.</summary>
        public static bool IsVersionApplicable(KnowledgeLesson lesson, string? targetRevitVersion)
        {
            if (string.IsNullOrWhiteSpace(targetRevitVersion) || lesson.RevitVersions.Count == 0)
            {
                return true;
            }

            string target = targetRevitVersion!.Trim();
            foreach (string raw in lesson.RevitVersions)
            {
                string v = raw.Trim();
                if (string.Equals(v, target, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                int dash = v.IndexOf('-');
                if (dash > 0 &&
                    int.TryParse(v.Substring(0, dash).Trim(), out int from) &&
                    int.TryParse(v.Substring(dash + 1).Trim(), out int to) &&
                    int.TryParse(target, out int year) &&
                    year >= from && year <= to)
                {
                    return true;
                }
            }

            return false;
        }

        private void Save(KnowledgeLesson lesson)
        {
            string filePath = lesson.FilePath ?? Path.Combine(_storageDir, SanitizeFileName(lesson.Topic) + ".md");
            lesson.FilePath = filePath;

            var sb = new StringBuilder();
            sb.AppendLine("---");
            sb.AppendLine($"id: \"{EscapeYaml(lesson.Id)}\"");
            sb.AppendLine($"topic: \"{EscapeYaml(lesson.Topic)}\"");
            sb.AppendLine($"category: \"{EscapeYaml(lesson.Category)}\"");
            sb.AppendLine($"created: \"{lesson.Created}\"");
            sb.AppendLine($"updated: \"{lesson.UpdatedAt:yyyy-MM-ddTHH:mm:ssZ}\"");
            sb.AppendLine($"status: \"{lesson.Status}\"");
            if (lesson.RevitVersions.Count > 0)
            {
                sb.AppendLine("revitVersions: " + ToArray(lesson.RevitVersions));
            }

            if (lesson.AppliesWhen.Count > 0)
            {
                sb.AppendLine("appliesWhen: " + ToArray(lesson.AppliesWhen));
            }

            if (lesson.Symptoms.Count > 0)
            {
                sb.AppendLine("symptoms: " + ToArray(lesson.Symptoms));
            }

            if (!string.IsNullOrWhiteSpace(lesson.Cause))
            {
                sb.AppendLine($"cause: \"{EscapeYaml(lesson.Cause!)}\"");
            }

            if (!string.IsNullOrWhiteSpace(lesson.Rule))
            {
                sb.AppendLine($"rule: \"{EscapeYaml(lesson.Rule!)}\"");
            }

            if (!string.IsNullOrWhiteSpace(lesson.CodeRef))
            {
                sb.AppendLine($"codeRef: \"{EscapeYaml(lesson.CodeRef!)}\"");
            }

            if (lesson.Hits > 0)
            {
                sb.AppendLine($"hits: {lesson.Hits}");
                sb.AppendLine($"successes: {lesson.Successes}");
                sb.AppendLine($"failures: {lesson.Failures}");
            }

            if (!string.IsNullOrWhiteSpace(lesson.Supersedes))
            {
                sb.AppendLine($"supersedes: \"{EscapeYaml(lesson.Supersedes!)}\"");
            }

            if (!string.IsNullOrWhiteSpace(lesson.SupersededBy))
            {
                sb.AppendLine($"supersededBy: \"{EscapeYaml(lesson.SupersededBy!)}\"");
            }

            if (lesson.ConflictsWith != null && lesson.ConflictsWith.Count > 0)
            {
                sb.AppendLine("conflictsWith: " + ToArray(lesson.ConflictsWith));
            }

            if (lesson.NeedsReview)
            {
                sb.AppendLine("needsReview: true");
            }

            if (!string.IsNullOrWhiteSpace(lesson.DistinctReason))
            {
                sb.AppendLine($"distinctReason: \"{EscapeYaml(lesson.DistinctReason!)}\"");
            }

            sb.AppendLine("---");
            sb.AppendLine();
            sb.AppendLine(lesson.Content);

            lock (_fileLock)
            {
                WriteAtomic(filePath, sb.ToString());
            }
        }

        private static void WriteAtomic(string filePath, string text)
        {
            string temp = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, text, new UTF8Encoding(false));

            // Two CLI processes may write the same file: retry briefly instead of dropping the write.
            for (int attempt = 0; attempt < 8; attempt++)
            {
                try
                {
                    if (File.Exists(filePath))
                    {
                        File.Replace(temp, filePath, null);
                    }
                    else
                    {
                        File.Move(temp, filePath);
                    }

                    return;
                }
                catch (IOException)
                {
                    System.Threading.Thread.Sleep(40);
                }
                catch (PlatformNotSupportedException)
                {
                    System.Threading.Thread.Sleep(40);
                }
            }

            try
            {
                if (File.Exists(filePath))
                {
                    File.Replace(temp, filePath, null);
                }
                else
                {
                    File.Move(temp, filePath);
                }
            }
            catch
            {
                try
                {
                    File.Delete(temp);
                }
                catch
                {
                    // The previous file stays intact: that is the safe outcome.
                }

                throw;
            }
        }

        private static KnowledgeLesson? ParseLessonFile(string filePath)
        {
            string content;
            lock (_fileLock)
            {
                content = File.ReadAllText(filePath, Encoding.UTF8);
            }

            var lesson = new KnowledgeLesson
            {
                Id = Path.GetFileNameWithoutExtension(filePath),
                FilePath = filePath
            };

            var match = Regex.Match(content, @"^---\r?\n(.*?)\r?\n---\r?\n(.*)$", RegexOptions.Singleline);
            if (!match.Success)
            {
                lesson.Topic = lesson.Id;
                lesson.Content = content;
                return lesson;
            }

            string frontmatter = match.Groups[1].Value;
            lesson.Content = match.Groups[2].Value.Trim();

            var lines = frontmatter.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                int colonIdx = line.IndexOf(':');
                if (colonIdx <= 0) continue;

                string key = line.Substring(0, colonIdx).Trim().ToLowerInvariant();
                string val = line.Substring(colonIdx + 1).Trim().Trim('"', '\'');

                switch (key)
                {
                    case "id":
                        if (!string.IsNullOrWhiteSpace(val)) lesson.Id = val;
                        break;
                    case "topic":
                        lesson.Topic = val;
                        break;
                    case "category":
                        lesson.Category = val;
                        break;
                    case "created":
                        lesson.Created = val;
                        break;
                    case "updated":
                        if (DateTime.TryParse(val, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var updated))
                        {
                            lesson.UpdatedAt = updated;
                        }
                        break;
                    case "status":
                        if (Enum.TryParse(val, true, out KnowledgeStatus status)) lesson.Status = status;
                        break;
                    case "revitversions":
                        lesson.RevitVersions.AddRange(ReadArray(val));
                        break;
                    case "applieswhen":
                        lesson.AppliesWhen.AddRange(ReadArray(val));
                        break;
                    case "symptoms":
                        lesson.Symptoms.AddRange(ReadArray(val));
                        break;
                    case "cause":
                        lesson.Cause = NullIfEmpty(val);
                        break;
                    case "rule":
                        lesson.Rule = NullIfEmpty(val);
                        break;
                    case "coderef":
                        lesson.CodeRef = NullIfEmpty(val);
                        break;
                    case "hits":
                        lesson.Hits = ParseInt(val);
                        break;
                    case "successes":
                        lesson.Successes = ParseInt(val);
                        break;
                    case "failures":
                        lesson.Failures = ParseInt(val);
                        break;
                    case "supersedes":
                        lesson.Supersedes = NullIfEmpty(val);
                        break;
                    case "supersededby":
                        lesson.SupersededBy = NullIfEmpty(val);
                        break;
                    case "conflictswith":
                        lesson.ConflictsWith = ReadArray(val);
                        break;
                    case "needsreview":
                        lesson.NeedsReview = string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);
                        break;
                    case "distinctreason":
                        lesson.DistinctReason = NullIfEmpty(val);
                        break;
                }
            }

            if (string.IsNullOrWhiteSpace(lesson.Topic))
            {
                lesson.Topic = lesson.Id;
            }

            if (string.IsNullOrWhiteSpace(lesson.Category))
            {
                lesson.Category = "General";
            }

            return lesson;
        }

        private static List<string> ReadArray(string value)
        {
            var list = new List<string>();
            if (string.IsNullOrWhiteSpace(value))
            {
                return list;
            }

            foreach (Match m in Regex.Matches(value, "[\"']([^\"']*)[\"']"))
            {
                if (!string.IsNullOrWhiteSpace(m.Groups[1].Value))
                {
                    list.Add(m.Groups[1].Value);
                }
            }

            return list;
        }

        private static int ParseInt(string value)
        {
            return int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;
        }

        private static string? NullIfEmpty(string value)
        {
            string trimmed = value?.Trim() ?? string.Empty;
            return trimmed.Length == 0 ? null : trimmed;
        }

        private static List<string> Clean(IEnumerable<string>? values)
        {
            return values?
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => v.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList() ?? new List<string>();
        }

        private static string ToArray(IEnumerable<string> values)
        {
            return "[" + string.Join(", ", values.Select(v => $"\"{EscapeYaml(v)}\"")) + "]";
        }

        private static string AppendSection(string? existing, string category, string content, string? rule)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(existing))
            {
                sb.AppendLine(existing!.TrimEnd());
                sb.AppendLine();
            }

            sb.AppendLine($"#### Update {DateTime.UtcNow:yyyy-MM-dd} ({category})");
            if (!string.IsNullOrWhiteSpace(rule))
            {
                sb.AppendLine("Rule: " + rule!.Trim());
                sb.AppendLine();
            }

            sb.Append(content?.Trim() ?? string.Empty);
            return sb.ToString().TrimEnd();
        }

        private static string Compact(string text)
        {
            string flat = Whitespace.Replace(text ?? string.Empty, " ").Trim();
            return flat.Length > 240 ? flat.Substring(0, 237) + "..." : flat;
        }

        private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

        private static string SanitizeFileName(string name)
        {
            var invalidChars = Path.GetInvalidFileNameChars();
            var clean = new string(name.Select(ch => invalidChars.Contains(ch) ? '_' : ch).ToArray());
            clean = Regex.Replace(clean, @"\s+", "_");
            clean = clean.Trim('_');
            return clean.Length == 0 ? "lesson" : clean;
        }

        private static string EscapeYaml(string str)
        {
            return (str ?? string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"");
        }
    }
}
