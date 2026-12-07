using System.Collections.Generic;
using System.Linq;
using RevitMCP.Cli.Diagnostics;
using RevitMCP.Shared.Introspection;
using RevitMCP.Shared.Scripting;
using Xunit;

namespace RevitMCP.Tests
{
    public class FailureDiagnoserTests
    {
        [Fact]
        public void AnalyzeError_TransactionFailure_ProducesTransactionHint()
        {
            var diagnosis = FailureDiagnoser.AnalyzeError(
                "Autodesk.Revit.Exceptions.ModificationOutsideTransactionException: The document has no open transaction.",
                "SCRIPT_EXECUTION_ERROR",
                "2024",
                null);

            Assert.Equal("transaction", diagnosis.ErrorClass);
            Assert.Contains(diagnosis.Hints, h => h.Contains("WithTransaction"));
            Assert.NotNull(diagnosis.DraftLesson);
            Assert.Contains("no open transaction", diagnosis.DraftLesson!.Symptoms[0]);
            Assert.Contains("Revit 2024", diagnosis.DraftLesson.AppliesWhen);
        }

        [Fact]
        public void AnalyzeError_UnboundCurve_ExtractsApiMemberAndHint()
        {
            string error =
                "ArgumentException: The input curve is not bound.\n" +
                "   at Autodesk.Revit.DB.Dimension.set_Curve(Curve curve)";

            var diagnosis = FailureDiagnoser.AnalyzeError(error, "SCRIPT_EXECUTION_ERROR", "2023", null);

            Assert.Equal("geometry", diagnosis.ErrorClass);
            Assert.Equal("Autodesk.Revit.DB.Dimension.set_Curve", diagnosis.ApiMember);
            Assert.Contains(diagnosis.Hints, h => h.Contains("Curve.IsBound"));
            Assert.NotNull(diagnosis.DraftLesson);
            Assert.Contains("Curve.IsBound", diagnosis.DraftLesson!.Rule);
        }

        [Fact]
        public void AnalyzeError_CompileError_IsClassifiedAndNamesMember()
        {
            const string error =
                "error CS1061: 'Wall' does not contain a definition for 'Createe' and no accessible extension method 'Createe' accepting a first argument of type 'Wall' could be found.";

            var diagnosis = FailureDiagnoser.AnalyzeError(error, "SCRIPT_COMPILATION_ERROR", "2025", null);

            Assert.Equal("compile", diagnosis.ErrorClass);
            Assert.Equal("Wall.Createe", diagnosis.ApiMember);
            Assert.Contains(diagnosis.Hints, h => h.Contains("revit_api_lookup"));
        }

        [Fact]
        public void AnalyzeError_WithLookup_AttachesSignatureAndDocumentedExceptions()
        {
            var lookup = new ApiLookupResult
            {
                RevitVersion = "2024",
                XmlDocs = true,
                Matches = new List<ApiEntry>
                {
                    new ApiEntry
                    {
                        Type = "Autodesk.Revit.DB.Wall",
                        Member = "Create",
                        Kind = "method",
                        Signature = "public static Wall Create(Document document, IList<Curve> profile, ElementId levelId)",
                        Summary = "Creates a wall.",
                        Documented = true,
                        Exceptions = new List<ApiExceptionDoc>
                        {
                            new ApiExceptionDoc
                            {
                                Type = "ArgumentException",
                                When = "The input profile contains at least one helical curve."
                            }
                        }
                    }
                },
                Candidates = new List<ApiCandidate>
                {
                    new ApiCandidate { Name = "Autodesk.Revit.DB.Wall.Create", Kind = "method", Reason = "similar" }
                }
            };

            var diagnosis = FailureDiagnoser.AnalyzeError(
                "ArgumentException: Failed to create the wall.",
                "SCRIPT_EXECUTION_ERROR",
                "2024",
                lookup);

            Assert.True(diagnosis.LookupAvailable);
            Assert.Equal("Autodesk.Revit.DB.Wall.Create", diagnosis.ApiMember);
            Assert.Contains("public static Wall Create", diagnosis.ApiSignature);
            Assert.Equal("Creates a wall.", diagnosis.ApiSummary);
            Assert.NotNull(diagnosis.DocumentedExceptions);
            Assert.Single(diagnosis.DocumentedExceptions!);
            Assert.NotNull(diagnosis.Suggestions);
            Assert.Single(diagnosis.Suggestions!);
            Assert.Contains(diagnosis.Hints, h => h.Contains("helical curve"));
        }

        [Fact]
        public void AnalyzeError_UnknownFailure_StillSuggestsLookup()
        {
            var diagnosis = FailureDiagnoser.AnalyzeError(
                "Something unexpected happened.",
                "SCRIPT_INTERNAL_ERROR",
                null,
                null);

            Assert.Equal("runtime", diagnosis.ErrorClass);
            Assert.False(diagnosis.LookupAvailable);
            Assert.NotNull(diagnosis.DraftLesson);
        }
    }
}
