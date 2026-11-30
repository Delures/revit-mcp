using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace RevitMCP.Shared.Knowledge
{
    /// <summary>Result of retrieval: the envelope that goes to the agent plus the ids it actually contains.</summary>
    public class KnowledgeInjection
    {
        public KnowledgeEnvelope Envelope { get; set; } = new KnowledgeEnvelope();

        /// <summary>Lesson ids whose text reached the agent. Outcome tracking uses exactly these.</summary>
        public List<string> InjectedIds { get; set; } = new List<string>();

        public static KnowledgeInjection Empty => new KnowledgeInjection();
    }

    /// <summary>
    /// Deterministic retrieval: scores entries against the task text and the error text,
    /// then packs the winners into a character budget. No LLM, no randomness.
    /// </summary>
    public class KnowledgeRetriever
    {
        public const double TaskThreshold = 0.20;
        public const double ErrorThreshold = 0.35;

        public const int MaxLessons = 5;
        public const int CanonCharBudget = 2000;
        public const int LessonCharBudget = 4000;
        public const int TotalCharBudget = 6000;

        // Weights sum to exactly 1.0.
        private const double WSymptom = 0.45;
        private const double WTokens = 0.30;
        private const double WCategory = 0.10;
        private const double WSymbols = 0.10;
        private const double WRecency = 0.05;

        private readonly AgentKnowledgeManager _manager;

        public KnowledgeRetriever(AgentKnowledgeManager manager)
        {
            _manager = manager ?? throw new ArgumentNullException(nameof(manager));
        }

        public KnowledgeInjection Build(
            string? task,
            string? errorText = null,
            IReadOnlyList<string>? categories = null,
            string? targetRevitVersion = null,
            int limit = MaxLessons,
            int maxChars = TotalCharBudget,
            bool includeBody = false)
        {
            var injection = new KnowledgeInjection();
            var envelope = injection.Envelope;
            envelope.Conflicts = new List<string>();

            var all = _manager.GetAllLessons()
                .Where(l => l.Status != KnowledgeStatus.Archived)
                .Where(l => string.IsNullOrWhiteSpace(l.SupersededBy))
                .Where(l => AgentKnowledgeManager.IsVersionApplicable(l, targetRevitVersion))
                .ToList();

            envelope.Conflicts = all
                .Where(l => l.Status == KnowledgeStatus.Conflicted)
                .Take(3)
                .Select(l => l.Id)
                .ToList();

            if (all.Count == 0)
            {
                FillGap(envelope, task, errorText, hasMatch: false);
                return injection;
            }

            var taskTokens = KnowledgeText.Tokens(task);
            var errorTokens = KnowledgeText.Tokens(errorText);
            var errorSymbols = KnowledgeText.Symbols(errorText);

            var scored = new List<(KnowledgeLesson Entry, double Score, bool SymptomHit)>();
            foreach (var entry in all)
            {
                if (entry.Status == KnowledgeStatus.Conflicted)
                {
                    continue;
                }

                bool symptomHit = entry.Symptoms.Any(s => KnowledgeText.SymptomMatches(s, errorText));
                double symptomScore = symptomHit ? 1.0 : 0.0;

                var entryTokens = KnowledgeText.Tokens(string.Join("\n", new[] { entry.Topic, entry.EffectiveRule, entry.Content, string.Join(" ", entry.AppliesWhen) }));
                double tokenScore = Math.Max(
                    Math.Max(KnowledgeText.Jaccard(taskTokens, entryTokens), KnowledgeText.Coverage(taskTokens, entryTokens)),
                    Math.Max(KnowledgeText.Jaccard(errorTokens, entryTokens), KnowledgeText.Coverage(errorTokens, entryTokens)));

                double categoryScore = categories != null && categories.Count > 0 &&
                                       categories.Any(c => string.Equals(c, entry.Category, StringComparison.OrdinalIgnoreCase))
                    ? 1.0
                    : 0.0;

                var entrySymbols = KnowledgeText.Symbols(string.Join("\n", new[] { entry.EffectiveRule, entry.Cause, entry.Content }));
                double symbolScore = errorSymbols.Count > 0 && entrySymbols.Overlaps(errorSymbols) ? 1.0 : 0.0;

                double recencyScore = Recency(entry.UpdatedAt);

                double score = (WSymptom * symptomScore) +
                               (WTokens * tokenScore) +
                               (WCategory * categoryScore) +
                               (WSymbols * symbolScore) +
                               (WRecency * recencyScore);

                scored.Add((entry, score, symptomHit));
            }

            double threshold = string.IsNullOrWhiteSpace(errorText) ? TaskThreshold : ErrorThreshold;
            var winners = scored
                .Where(s => s.SymptomHit || s.Score >= threshold)
                .OrderByDescending(s => s.SymptomHit)
                .ThenByDescending(s => s.Score)
                .Take(Math.Max(1, limit))
                .ToList();

            int chars = 0;

            string canon = _manager.RenderCanon(CanonCharBudget, targetRevitVersion);
            if (!string.IsNullOrWhiteSpace(canon))
            {
                foreach (string line in canon.Split('\n'))
                {
                    string trimmed = line.TrimEnd();
                    Match m = Regex.Match(trimmed, @"^- \*\*(.+?)\*\*: (.*)$");
                    if (!m.Success)
                    {
                        continue;
                    }

                    if (chars + trimmed.Length + 1 > maxChars)
                    {
                        break;
                    }

                    envelope.Canon.Add(new CanonRecord
                    {
                        Key = Slug(m.Groups[1].Value),
                        Topic = m.Groups[1].Value,
                        Rule = m.Groups[2].Value
                    });
                    chars += trimmed.Length + 1;
                }
            }

            if (winners.Count == 0)
            {
                FillGap(envelope, task, errorText, hasMatch: false);
                envelope.InjectedChars = chars;
                return injection;
            }

            foreach (var item in winners)
            {
                if (envelope.Lessons.Count >= limit)
                {
                    break;
                }

                string rule = Compact(item.Entry.EffectiveRule, includeBody ? LessonCharBudget : 240);
                if (chars + rule.Length + 80 > Math.Min(maxChars, TotalCharBudget))
                {
                    continue;
                }

                var record = new LessonRecord
                {
                    Id = item.Entry.Id,
                    Topic = item.Entry.Topic,
                    Rule = rule,
                    Symptoms = item.Entry.Symptoms.Count > 0 ? item.Entry.Symptoms : null,
                    Status = item.Entry.Status,
                    Score = Math.Round(item.Score, 3),
                    Body = includeBody ? item.Entry.Content : null
                };

                envelope.Lessons.Add(record);
                injection.InjectedIds.Add(item.Entry.Id);
                chars += rule.Length + 80;
            }

            var conflicted = all
                .Where(e => e.Status == KnowledgeStatus.Conflicted)
                .Take(3)
                .Select(e => e.Id)
                .ToList();

            if (conflicted.Count > 0)
            {
                envelope.Conflicts = conflicted;
            }

            FillGap(envelope, task, errorText, hasMatch: envelope.Lessons.Count > 0);
            envelope.InjectedChars = chars;
            return injection;
        }

        private static void FillGap(KnowledgeEnvelope envelope, string? task, string? errorText, bool hasMatch)
        {
            bool failure = !string.IsNullOrWhiteSpace(errorText);
            envelope.KnowledgeGap = failure && !hasMatch;
            if (envelope.KnowledgeGap)
            {
                envelope.GapTemplate = KnowledgeText.BuildGapTemplate(errorText, task);
            }
        }

        private static double Recency(DateTime updatedAt)
        {
            double days = Math.Max(0, (DateTime.UtcNow - updatedAt).TotalDays);
            return Math.Max(0, 1.0 - (days / 365.0));
        }

        private static string Compact(string text, int max)
        {
            string flat = Regex.Replace(text ?? string.Empty, @"\s+", " ").Trim();
            return flat.Length > max ? flat.Substring(0, Math.Max(0, max - 3)) + "..." : flat;
        }

        private static string Slug(string topic)
        {
            var sb = new StringBuilder(topic.Length);
            foreach (char ch in topic.ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(ch)) sb.Append(ch);
                else if (ch == ' ' || ch == '_' || ch == '-') sb.Append('-');
            }

            string slug = Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
            return slug.Length > 60 ? slug.Substring(0, 60) : slug;
        }
    }
}
