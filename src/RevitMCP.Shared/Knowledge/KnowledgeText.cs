using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace RevitMCP.Shared.Knowledge
{
    /// <summary>
    /// Pure text helpers shared by the write gate, retrieval and consolidation.
    /// No state, no clock, no I/O: the same inputs always produce the same output.
    /// </summary>
    public static class KnowledgeText
    {
        private static readonly Regex SymbolRegex = new(@"[A-Za-z_][A-Za-z0-9_]*\.[A-Za-z_][A-Za-z0-9_]*", RegexOptions.Compiled);
        private static readonly Regex ExceptionTypeRegex = new(@"\b([A-Za-z_][A-Za-z0-9_]*(?:Exception|Error))\b", RegexOptions.Compiled);
        private static readonly Regex TokenSplit = new(@"[^\p{L}\p{N}_.]+", RegexOptions.Compiled);
        private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);
        private static readonly Regex ElementIdRegex = new(@"\b\d{6,8}\b", RegexOptions.Compiled);
        private static readonly Regex GuidRegex = new(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b", RegexOptions.Compiled);
        private static readonly Regex CoordinateRegex = new(@"(?<!offset\s)(?<!offset)\b\d+\.\d+\s*(mm|ft|м)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "the", "and", "for", "with", "that", "this", "from", "when", "then", "than", "into",
            "are", "was", "were", "not", "but", "you", "use", "using", "used", "can", "may",
            "и", "в", "на", "не", "с", "по", "для", "что", "как", "это", "или", "при", "из"
        };

        public static string Normalize(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return string.Empty;
            }

            string value = text!;
            var sb = new StringBuilder(value.Length);
            foreach (char ch in value.ToLowerInvariant())
            {
                sb.Append(char.IsLetterOrDigit(ch) || ch == '.' || ch == '_' ? ch : ' ');
            }

            return Whitespace.Replace(sb.ToString(), " ").Trim();
        }

        public static HashSet<string> Tokens(string? text)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            string normalized = Normalize(text);
            if (normalized.Length == 0)
            {
                return set;
            }

            foreach (string token in TokenSplit.Split(normalized))
            {
                if (token.Length < 3 || StopWords.Contains(token))
                {
                    continue;
                }

                set.Add(token);
            }

            return set;
        }

        public static HashSet<string> Symbols(string? text)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(text))
            {
                return set;
            }

            foreach (Match m in SymbolRegex.Matches(text))
            {
                set.Add(m.Value);
            }

            foreach (Match m in ExceptionTypeRegex.Matches(text))
            {
                set.Add(m.Groups[1].Value);
            }

            return set;
        }

        public static double Jaccard(HashSet<string> a, HashSet<string> b)
        {
            if (a.Count == 0 || b.Count == 0)
            {
                return 0;
            }

            int intersection = a.Count(x => b.Contains(x));
            int union = a.Count + b.Count - intersection;
            return union == 0 ? 0 : (double)intersection / union;
        }

        /// <summary>
        /// How much of the short query is covered by the entry. A three-word task against a long
        /// lesson scores 1.0 here, while Jaccard would drown it in the lesson's own vocabulary.
        /// </summary>
        public static double Coverage(HashSet<string> query, HashSet<string> entry)
        {
            if (query.Count == 0 || entry.Count == 0)
            {
                return 0;
            }

            int intersection = query.Count(x => entry.Contains(x));
            return (double)intersection / query.Count;
        }

        /// <summary>Entry-to-entry similarity: token Jaccard plus a symbol bonus, clamped to 1.</summary>
        public static double Similarity(KnowledgeLesson a, KnowledgeLesson b)
        {
            string aText = string.Join("\n", new[] { a.Topic, string.Join(" ", a.Symptoms), a.Cause, a.Content });
            string bText = string.Join("\n", new[] { b.Topic, string.Join(" ", b.Symptoms), b.Cause, b.Content });

            double score = Jaccard(Tokens(aText), Tokens(bText));
            if (Symbols(aText).Overlaps(Symbols(bText)))
            {
                score += 0.2;
            }

            return Math.Min(1.0, score);
        }

        public static double RuleSimilarity(KnowledgeLesson a, KnowledgeLesson b)
        {
            return Jaccard(Tokens(a.EffectiveRule), Tokens(b.EffectiveRule));
        }

        /// <summary>True when <paramref name="symptom"/> appears literally in the error text.</summary>
        public static bool SymptomMatches(string symptom, string? errorText)
        {
            if (string.IsNullOrWhiteSpace(errorText) || string.IsNullOrWhiteSpace(symptom))
            {
                return false;
            }

            string normalizedError = Whitespace.Replace(errorText, " ");
            string normalizedSymptom = Whitespace.Replace(symptom.Trim(), " ");

            return normalizedError.IndexOf(normalizedSymptom, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>Hard check used to keep one-off project data out of Canon.</summary>
        public static bool LooksProjectSpecific(string? rule)
        {
            if (string.IsNullOrWhiteSpace(rule))
            {
                return false;
            }

            return ElementIdRegex.IsMatch(rule) || GuidRegex.IsMatch(rule) || CoordinateRegex.IsMatch(rule);
        }

        public static string FirstParagraph(string? content)
        {
            if (string.IsNullOrWhiteSpace(content))
            {
                return string.Empty;
            }

            string body = content!.Trim();
            int cut = body.IndexOf("\n\n", StringComparison.Ordinal);
            string first = cut > 0 ? body.Substring(0, cut) : body;
            first = first.Trim();
            return first.Length > 400 ? first.Substring(0, 400) : first;
        }

        /// <summary>Extracts exception type and API member candidates from a failure message.</summary>
        public static GapTemplate BuildGapTemplate(string? errorText, string? code)
        {
            var template = new GapTemplate
            {
                Hint = "No lesson matched this failure. Record one with record_lesson: symptoms = the exact exception text, appliesWhen = the scope (category, view, scale, Revit version), rule = what to do instead."
            };

            if (!string.IsNullOrWhiteSpace(errorText))
            {
                var ex = ExceptionTypeRegex.Match(errorText);
                if (ex.Success)
                {
                    template.ExceptionType = ex.Groups[1].Value;
                }

                var msgLine = errorText!.Split('\n').FirstOrDefault(l => l.Contains("Exception", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(msgLine))
                {
                    string trimmed = msgLine.Trim();
                    template.SuggestedSymptoms.Add(trimmed.Length > 200 ? trimmed.Substring(0, 200) : trimmed);
                }
            }

            IEnumerable<string> symbols = Symbols(code);
            if (!symbols.Any() && !string.IsNullOrWhiteSpace(errorText))
            {
                symbols = Symbols(errorText);
            }

            var symbolList = symbols
                .Where(s => !s.EndsWith("Exception", StringComparison.OrdinalIgnoreCase))
                .Where(s => !s.EndsWith("Error", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (symbolList.Count > 0)
            {
                template.Member = symbolList.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).First();
                foreach (string s in symbolList.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).Take(3))
                {
                    template.SuggestedSymptoms.Add(s);
                }
            }

            return template;
        }
    }
}
