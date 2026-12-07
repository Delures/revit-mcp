using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Client;
using RevitMCP.Cli.Mcp.Tools;
using RevitMCP.Shared.Introspection;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Cli.Diagnostics
{
    /// <summary>
    /// Deterministic post-mortem for a failed execute_csharp call.
    /// It combines the error text, the exception stack and the live Revit API catalog.
    /// It is advisory: nothing is written to memory and nothing is executed.
    /// </summary>
    public static class FailureDiagnoser
    {
        public static async Task<ExecutionDiagnosis?> TryBuildAsync(
            McpToolContext context,
            string code,
            ExecuteScriptResult result,
            CancellationToken cancellationToken)
        {
            try
            {
                string error = result.ErrorMessage ?? string.Empty;
                string? revitVersion = context.Router.TryGetTargetSession()?.RevitVersion;

                if (string.IsNullOrWhiteSpace(error))
                {
                    return new ExecutionDiagnosis
                    {
                        ErrorClass = Classify(error, result.ErrorCode),
                        RevitVersion = revitVersion
                    };
                }

                RevitMcpClient? client = null;
                try
                {
                    client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    // The plugin may be gone; local hints still help.
                }

                ApiLookupResult? lookup = null;
                var identifiers = ExtractApiMembers(error);
                if (client != null && identifiers.Count > 0)
                {
                    foreach (string identifier in identifiers.Take(3))
                    {
                        lookup = await LookupAsync(client, identifier, cancellationToken).ConfigureAwait(false);
                        if (lookup != null && lookup.Matches != null && lookup.Matches.Count > 0)
                        {
                            break;
                        }
                    }
                }

                _ = code; // Reserved for future code-aware member extraction.
                return AnalyzeError(error, result.ErrorCode, revitVersion, lookup);
            }
            catch
            {
                // Diagnosis must never hide the original failure.
                return null;
            }
        }

        /// <summary>
        /// Pure diagnosis step, separated so it can be tested without a Revit session.
        /// </summary>
        public static ExecutionDiagnosis AnalyzeError(
            string error,
            string? errorCode,
            string? revitVersion,
            ApiLookupResult? lookup)
        {
            error = error ?? string.Empty;

            var diagnosis = new ExecutionDiagnosis
            {
                ErrorClass = Classify(error, errorCode),
                RevitVersion = !string.IsNullOrWhiteSpace(lookup?.RevitVersion) ? lookup!.RevitVersion : revitVersion
            };

            var identifiers = ExtractApiMembers(error);
            diagnosis.ApiMember = identifiers.FirstOrDefault();

            if (lookup != null)
            {
                diagnosis.LookupAvailable = true;

                ApiEntry? entry = (lookup.Matches ?? new List<ApiEntry>())
                    .OrderByDescending(m => m.Documented)
                    .FirstOrDefault();

                if (entry != null)
                {
                    diagnosis.ApiMember = entry.Member == null
                        ? entry.Type
                        : entry.Type + "." + entry.Member;
                    diagnosis.ApiSignature = entry.Signature;
                    diagnosis.ApiSummary = entry.Summary;

                    if (entry.Exceptions != null && entry.Exceptions.Count > 0)
                    {
                        diagnosis.DocumentedExceptions = entry.Exceptions.Take(5).ToList();
                    }
                }

                if (lookup.Candidates != null && lookup.Candidates.Count > 0)
                {
                    diagnosis.Suggestions = lookup.Candidates.Take(5).ToList();
                }
            }

            if (!string.IsNullOrWhiteSpace(error))
            {
                diagnosis.Hints = BuildHints(error, diagnosis).Take(5).ToList();
                diagnosis.DraftLesson = BuildLessonDraft(error, diagnosis);
            }

            return diagnosis;
        }

        private static async Task<ApiLookupResult?> LookupAsync(
            RevitMcpClient client,
            string identifier,
            CancellationToken cancellationToken)
        {
            try
            {
                var request = new ApiLookupRequest
                {
                    Query = identifier,
                    Kind = "member",
                    IncludeInherited = true,
                    IncludeObsolete = true,
                    Limit = 5
                };

                ApiLookupResult result = await client.RevitApiLookupAsync(request, cancellationToken).ConfigureAwait(false);
                if (result.Matches != null && result.Matches.Count > 0)
                {
                    return result;
                }

                request.Kind = "any";
                return await client.RevitApiLookupAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                return null;
            }
        }

        private static string Classify(string error, string? errorCode)
        {
            if (string.Equals(errorCode, "SCRIPT_COMPILATION_ERROR", StringComparison.OrdinalIgnoreCase) ||
                Regex.IsMatch(error, @"\bCS\d{4}\b"))
            {
                return "compile";
            }

            if (Contains(error, "ModificationOutsideTransactionException") ||
                Contains(error, "no open transaction") ||
                Contains(error, "without an open transaction"))
            {
                return "transaction";
            }

            if (Contains(error, "failure mode") ||
                Contains(error, "ModificationForbiddenException"))
            {
                return "failure-mode";
            }

            if (Contains(error, "curve is not bound") ||
                Contains(error, "not bound") ||
                Contains(error, "geometry"))
            {
                return "geometry";
            }

            if (Contains(error, "ElementId") &&
                (Contains(error, "cannot implicitly convert") || Contains(error, "CS0266") || Contains(error, "CS1503")))
            {
                return "api-version";
            }

            if (Contains(error, "ArgumentException"))
            {
                return "argument";
            }

            if (Contains(error, "InvalidOperationException"))
            {
                return "invalid-operation";
            }

            return "runtime";
        }

        private static List<string> ExtractApiMembers(string error)
        {
            var result = new List<string>();

            // 'Wall' does not contain a definition for 'Createe'
            Match memberOnType = Regex.Match(
                error,
                @"'([A-Za-z_][A-Za-z0-9_]*)'\s+does not contain a definition for\s+'([A-Za-z_][A-Za-z0-9_]*)'");
            if (memberOnType.Success)
            {
                result.Add(memberOnType.Groups[1].Value + "." + memberOnType.Groups[2].Value);
            }

            // at Autodesk.Revit.DB.Wall.Create(...)
            foreach (Match match in Regex.Matches(error, @"\bat\s+(Autodesk\.Revit\.[A-Za-z0-9_.]+)\s*\("))
            {
                result.Add(match.Groups[1].Value);
            }

            // Any API member mentioned in the message.
            foreach (Match match in Regex.Matches(error, @"\b(Autodesk\.Revit\.[A-Za-z0-9_]+\.[A-Za-z0-9_]+)"))
            {
                result.Add(match.Groups[1].Value);
            }

            // Compile diagnostics: quoted identifiers.
            foreach (Match match in Regex.Matches(
                error,
                @"(?:type or namespace name|definition for|member|method)\s+'([A-Za-z_][A-Za-z0-9_]*)'",
                RegexOptions.IgnoreCase))
            {
                result.Add(match.Groups[1].Value);
            }

            return result
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static List<string> BuildHints(string error, ExecutionDiagnosis diagnosis)
        {
            var hints = new List<string>();

            if (Contains(error, "ModificationOutsideTransactionException") ||
                Contains(error, "no open transaction") ||
                Contains(error, "without an open transaction"))
            {
                Add(hints, "Wrap the modification in context.WithTransaction(\"name\", () => { ... }) or pass transactionName to execute_csharp.");
            }

            if (Contains(error, "curve is not bound") ||
                Contains(error, "The input curve is not bound"))
            {
                Add(hints, "Check Curve.IsBound before using it; create a bounded curve with Line.CreateBound(start, end) or Arc.Create(...). Unbound curves are rejected by Dimension, Profile and similar APIs.");
            }

            if (Contains(error, "failure mode") ||
                Contains(error, "ModificationForbiddenException"))
            {
                Add(hints, "Revit is in failure mode: finish or roll back the pending operation before starting a new transaction.");
            }

            if (Contains(error, "does not contain a definition for") ||
                Contains(error, "CS1061"))
            {
                Add(hints, "The member name is wrong or absent in this Revit version; call revit_api_lookup with 'Type.Member' and use the returned signature.");
            }

            if (Contains(error, "No overload for method") ||
                Contains(error, "CS1503") ||
                Contains(error, "CS1729"))
            {
                Add(hints, "The arguments do not match any overload; call revit_api_lookup('Type.Member') and compare parameter types, optional arguments and params arrays.");
            }

            if (Contains(error, "could not be found") ||
                Contains(error, "does not exist in the current context") ||
                Contains(error, "CS0246") ||
                Contains(error, "CS0103"))
            {
                Add(hints, "The type or identifier is not available in this Revit version or is missing a using directive; look it up before retrying.");
            }

            if (Contains(error, "ElementId") &&
                (Contains(error, "cannot implicitly convert") || Contains(error, "CS0266") || Contains(error, "CS1503")))
            {
                Add(hints, "ElementId changed between Revit versions; target the running version and use the matching constructor or ElementId.Value where supported.");
            }

            if (Contains(error, "not editable") ||
                Contains(error, "is not editable") ||
                Contains(error, "read-only"))
            {
                Add(hints, "The element is not editable in the current document state; check worksets, pinned elements, linked models and view ownership.");
            }

            if (Contains(error, "NullReferenceException") ||
                Contains(error, "Object reference not set"))
            {
                Add(hints, "A value was null; check ActiveUIDocument, Document, lookup results and optional API returns before dereferencing.");
            }

            if (Contains(error, "ArgumentException") && hints.Count == 0)
            {
                Add(hints, "Revit rejected an argument; read documentedExceptions for this API member and validate the input before retrying.");
            }

            if (diagnosis.DocumentedExceptions != null && diagnosis.DocumentedExceptions.Count > 0 && hints.Count < 3)
            {
                ApiExceptionDoc documented = diagnosis.DocumentedExceptions[0];
                Add(hints, documented.Type + ": " + documented.When);
            }

            if (hints.Count == 0)
            {
                Add(hints, !string.IsNullOrWhiteSpace(diagnosis.ApiMember)
                    ? "Call revit_api_lookup('" + diagnosis.ApiMember + "') and follow its signature and documented exceptions before retrying."
                    : "Read the full exception and call revit_api_lookup with the API type or member involved before retrying.");
            }

            return hints;
        }

        private static DiagnosisLessonDraft? BuildLessonDraft(string error, ExecutionDiagnosis diagnosis)
        {
            string firstLine = FirstLine(error);
            if (string.IsNullOrWhiteSpace(firstLine))
            {
                return null;
            }

            string symptom = firstLine.Length > 300 ? firstLine.Substring(0, 297) + "..." : firstLine;
            string? rule = diagnosis.Hints.Count > 0 ? diagnosis.Hints[0] : null;
            if (string.IsNullOrWhiteSpace(rule))
            {
                return null;
            }

            string subject = string.IsNullOrWhiteSpace(diagnosis.ApiMember)
                ? diagnosis.ErrorClass
                : diagnosis.ApiMember!;

            var draft = new DiagnosisLessonDraft
            {
                Topic = Truncate(subject + " fails: " + ShortError(firstLine), 90),
                Symptoms = new List<string> { symptom },
                Rule = rule!,
                Cause = diagnosis.DocumentedExceptions != null && diagnosis.DocumentedExceptions.Count > 0
                    ? diagnosis.DocumentedExceptions[0].When
                    : null
            };

            string category = GuessCategory(diagnosis.ApiMember);
            draft.AppliesWhen.Add(category);
            if (!string.IsNullOrWhiteSpace(diagnosis.RevitVersion))
            {
                draft.AppliesWhen.Add("Revit " + diagnosis.RevitVersion);
            }

            return draft;
        }

        private static string GuessCategory(string? apiMember)
        {
            if (string.IsNullOrWhiteSpace(apiMember))
            {
                return "Revit API";
            }

            if (apiMember!.StartsWith("Autodesk.Revit.DB.Annotations", StringComparison.OrdinalIgnoreCase) ||
                apiMember.IndexOf("Dimension", StringComparison.OrdinalIgnoreCase) >= 0 ||
                apiMember.IndexOf("TextNote", StringComparison.OrdinalIgnoreCase) >= 0 ||
                apiMember.IndexOf("Tag", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "Annotations";
            }

            if (apiMember.IndexOf("Structure", StringComparison.OrdinalIgnoreCase) >= 0 ||
                apiMember.IndexOf("Rebar", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "Structure";
            }

            if (apiMember.IndexOf("Mechanical", StringComparison.OrdinalIgnoreCase) >= 0 ||
                apiMember.IndexOf("Plumbing", StringComparison.OrdinalIgnoreCase) >= 0 ||
                apiMember.IndexOf("Electrical", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "MEP";
            }

            return "Revit API";
        }

        private static string FirstLine(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            return value.Replace("\r", string.Empty).Split('\n').FirstOrDefault()?.Trim() ?? string.Empty;
        }

        private static string ShortError(string value)
        {
            string result = Regex.Replace(value, @"^[A-Za-z0-9_.]+Exception:\s*", string.Empty);
            return Truncate(result, 60);
        }

        private static string Truncate(string? value, int max)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            return value!.Length <= max ? value : value.Substring(0, Math.Max(0, max - 3)) + "...";
        }

        private static bool Contains(string? value, string needle)
        {
            return !string.IsNullOrEmpty(value) && value!.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void Add(List<string> list, string value)
        {
            if (!string.IsNullOrWhiteSpace(value) &&
                !list.Any(existing => string.Equals(existing, value, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(value);
            }
        }
    }
}
