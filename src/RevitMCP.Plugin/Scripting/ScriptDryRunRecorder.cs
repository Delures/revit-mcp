using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Commands;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Scripting;
using RevitMCP.Shared.Units;

namespace RevitMCP.Plugin.Scripting
{
    internal sealed class ScriptDryRunSnapshot
    {
        public HashSet<long> ElementIds { get; } = new HashSet<long>();
        public Dictionary<long, ElementBrief> Descriptions { get; } = new Dictionary<long, ElementBrief>();
        public Dictionary<string, string?> ParameterValues { get; } = new Dictionary<string, string?>(StringComparer.Ordinal);
        public Dictionary<string, string?> ParameterFormulas { get; } = new Dictionary<string, string?>(StringComparer.Ordinal);
        public double? FormVolume { get; set; }
        public double? PathLength { get; set; }

        /// <summary>Elements visited by the id scan; 0 with a non-empty document means the scan failed.</summary>
        public int ScannedElements { get; set; }

        /// <summary>Why the id scan stopped early, if it did. Surfaced as a dry-run measurement.</summary>
        public string? CaptureError { get; set; }
    }

    internal sealed class ElementBrief
    {
        public string? ElementClass { get; set; }
        public string? Name { get; set; }
        public string? Category { get; set; }
    }

    /// <summary>
    /// Read-only before/after probe for execute_csharp dry runs. Everything here is captured while
    /// the transaction is still open (deleted elements are gone by the time the transaction is
    /// rolled back), and the resulting records are plain DTOs that survive the rollback.
    /// </summary>
    internal static class ScriptDryRunRecorder
    {
        private const int MaxChanges = 200;
        private const int MaxDescriptions = 50000;
        private const int MaxDecimals = 6;

        public static ScriptDryRunSnapshot Capture(Document doc)
        {
            var snapshot = new ScriptDryRunSnapshot();
            if (doc == null) return snapshot;

            try
            {
                // Revit 2019-2023 reject iteration over an unfiltered collector, so ask for the
                // two complementary halves of the document explicitly: instances and element types.
                var collectors = new[]
                {
                    new FilteredElementCollector(doc).WhereElementIsNotElementType(),
                    new FilteredElementCollector(doc).WhereElementIsElementType()
                };

                foreach (FilteredElementCollector collector in collectors)
                {
                    foreach (Element element in collector)
                    {
                        snapshot.ScannedElements++;
                        long id = element.Id.ToLongId();
                        if (id <= 0) continue;

                        snapshot.ElementIds.Add(id);

                        // Large project models can contain hundreds of thousands of elements; ids are
                        // cheap, names are not. Keep names for the first 50k and report ids beyond that.
                        if (snapshot.Descriptions.Count < MaxDescriptions)
                        {
                            snapshot.Descriptions[id] = Describe(element);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // A partial snapshot is better than a failed dry run, but a silent zero must not
                // be mistaken for "nothing changed": the error is reported as a measurement.
                snapshot.CaptureError = ex.GetType().Name + ": " + ex.Message;
            }

            if (IsFamilyDocument(doc))
            {
                snapshot.FormVolume = SumFormVolume(doc);
                snapshot.PathLength = SumPathLength(doc);
                FillFamilyParameters(doc, snapshot);
            }

            return snapshot;
        }

        public static List<ScriptChangeRecord> BuildChanges(
            ScriptDryRunSnapshot before,
            ScriptDryRunSnapshot after,
            IReadOnlyCollection<long> reported,
            out int truncated)
        {
            var candidates = new List<(long Id, string Change)>();

            foreach (long id in after.ElementIds)
            {
                if (!before.ElementIds.Contains(id)) candidates.Add((id, "added"));
            }

            if (reported != null)
            {
                foreach (long id in reported)
                {
                    if (id > 0 && before.ElementIds.Contains(id) && after.ElementIds.Contains(id))
                    {
                        candidates.Add((id, "modified"));
                    }
                }
            }

            foreach (long id in before.ElementIds)
            {
                if (!after.ElementIds.Contains(id)) candidates.Add((id, "deleted"));
            }

            var seen = new HashSet<long>();
            var unique = new List<(long Id, string Change)>(candidates.Count);
            foreach ((long id, string change) in candidates)
            {
                if (seen.Add(id)) unique.Add((id, change));
            }

            truncated = Math.Max(0, unique.Count - MaxChanges);

            var changes = new List<ScriptChangeRecord>(Math.Min(unique.Count, MaxChanges));
            foreach ((long id, string change) in unique.Take(MaxChanges))
            {
                var record = new ScriptChangeRecord
                {
                    ElementId = id,
                    Change = change
                };

                ElementBrief? brief = null;
                if (change == "deleted")
                {
                    before.Descriptions.TryGetValue(id, out brief);
                }
                else
                {
                    after.Descriptions.TryGetValue(id, out brief);
                }

                if (brief != null)
                {
                    record.ElementClass = brief.ElementClass;
                    record.Name = brief.Name;
                    record.Category = brief.Category;
                }

                changes.Add(record);
            }

            return changes;
        }

        public static List<ScriptMeasurement> BuildMeasurements(
            ScriptDryRunSnapshot before,
            ScriptDryRunSnapshot after)
        {
            var measurements = new List<ScriptMeasurement>();

            AddNumber(measurements, "elementCount", "count", before.ElementIds.Count, after.ElementIds.Count);
            AddNumber(measurements, "formVolume", "m3", before.FormVolume, after.FormVolume);
            AddNumber(measurements, "pathLength", "mm", before.PathLength, after.PathLength);

            if (!string.IsNullOrEmpty(before.CaptureError) || !string.IsNullOrEmpty(after.CaptureError) ||
                (after.ElementIds.Count == 0 && after.ScannedElements > 0))
            {
                string description = after.CaptureError ?? before.CaptureError ??
                    $"scanned {after.ScannedElements} elements but recorded no ids";
                measurements.Add(new ScriptMeasurement
                {
                    Key = "recorder",
                    BeforeText = before.CaptureError,
                    AfterText = description,
                    Changed = true
                });
            }

            var names = new SortedSet<string>(before.ParameterValues.Keys, StringComparer.OrdinalIgnoreCase);
            names.UnionWith(after.ParameterValues.Keys);

            foreach (string name in names)
            {
                before.ParameterValues.TryGetValue(name, out string? beforeValue);
                after.ParameterValues.TryGetValue(name, out string? afterValue);

                if (string.Equals(beforeValue, afterValue, StringComparison.Ordinal)) continue;

                measurements.Add(new ScriptMeasurement
                {
                    Key = "parameter:" + name,
                    BeforeText = beforeValue,
                    AfterText = afterValue,
                    Changed = true
                });
            }

            var formulaNames = new SortedSet<string>(before.ParameterFormulas.Keys, StringComparer.OrdinalIgnoreCase);
            formulaNames.UnionWith(after.ParameterFormulas.Keys);

            foreach (string name in formulaNames)
            {
                before.ParameterFormulas.TryGetValue(name, out string? beforeFormula);
                after.ParameterFormulas.TryGetValue(name, out string? afterFormula);

                if (string.Equals(beforeFormula, afterFormula, StringComparison.Ordinal)) continue;

                measurements.Add(new ScriptMeasurement
                {
                    Key = "formula:" + name,
                    // Empty string is meaningful here: it tells "formula cleared" apart from "not read".
                    BeforeText = beforeFormula ?? string.Empty,
                    AfterText = afterFormula ?? string.Empty,
                    Changed = true
                });
            }

            return measurements;
        }

        private static void AddNumber(
            List<ScriptMeasurement> measurements,
            string key,
            string unit,
            double? before,
            double? after)
        {
            if (before == null && after == null) return;

            bool changed;
            double? delta;

            if (before.HasValue && after.HasValue)
            {
                changed = Math.Abs(after.Value - before.Value) > 1e-9;
                delta = after.Value - before.Value;
            }
            else
            {
                changed = true;
                delta = null;
            }

            measurements.Add(new ScriptMeasurement
            {
                Key = key,
                Unit = unit,
                Before = Round(before),
                After = Round(after),
                Delta = Round(delta),
                Changed = changed
            });
        }

        private static double? Round(double? value)
        {
            return value.HasValue ? Math.Round(value.Value, MaxDecimals) : (double?)null;
        }

        private static bool IsFamilyDocument(Document doc)
        {
            try { return doc.IsFamilyDocument; } catch { return false; }
        }

        private static ElementBrief Describe(Element element)
        {
            var brief = new ElementBrief();

            try { brief.ElementClass = element.GetType().Name; } catch { }

            try
            {
                string? name = element.Name;
                brief.Name = string.IsNullOrWhiteSpace(name) ? null : name;
            }
            catch { }

            try { brief.Category = element.Category?.Name; } catch { }

            return brief;
        }

        private static double? SumFormVolume(Document doc)
        {
            double total = 0;
            bool any = false;

            try
            {
                var options = new Options
                {
                    ComputeReferences = false,
                    IncludeNonVisibleObjects = false,
                    DetailLevel = ViewDetailLevel.Fine
                };

                // GenericForm covers extrusions/blends/sweeps/revolutions; Form covers massing
                // forms. They do not share a base class, so collect both and dedupe by id.
                var forms = new Dictionary<long, Element>();

                foreach (Element element in new FilteredElementCollector(doc).OfClass(typeof(GenericForm)))
                {
                    forms[element.Id.ToLongId()] = element;
                }

                foreach (Element element in new FilteredElementCollector(doc).OfClass(typeof(Form)))
                {
                    forms[element.Id.ToLongId()] = element;
                }

                foreach (Element form in forms.Values)
                {
                    GeometryElement? geometry;
                    try { geometry = form.get_Geometry(options); } catch { continue; }
                    if (geometry == null) continue;

                    foreach (GeometryObject geometryObject in geometry)
                    {
                        Solid? solid = geometryObject as Solid;
                        if (solid == null || solid.Volume <= 0) continue;

                        total += solid.Volume;
                        any = true;
                    }
                }
            }
            catch
            {
                return null;
            }

            return any ? RevitUnitConverter.CuFeetToCuMeters(total) : (double?)null;
        }

        private static double? SumPathLength(Document doc)
        {
            double total = 0;
            bool any = false;

            try
            {
                foreach (CurveElement curveElement in new FilteredElementCollector(doc)
                             .OfClass(typeof(CurveElement))
                             .Cast<CurveElement>())
                {
                    try
                    {
                        Curve? curve = curveElement.GeometryCurve;
                        if (curve == null || curve.Length <= 0) continue;

                        total += curve.Length;
                        any = true;
                    }
                    catch
                    {
                        // Some curve elements do not expose geometry; skip them.
                    }
                }
            }
            catch
            {
                return null;
            }

            return any ? RevitUnitConverter.FeetToMm(total) : (double?)null;
        }

        private static void FillFamilyParameters(Document doc, ScriptDryRunSnapshot snapshot)
        {
            try
            {
                FamilyManager? familyManager = doc.FamilyManager;
                if (familyManager == null) return;

                FamilyType? currentType = null;
                try { currentType = familyManager.CurrentType; } catch { }
                if (currentType == null) return;

                foreach (FamilyParameter parameter in familyManager.Parameters)
                {
                    string? name = null;
                    try { name = parameter.Definition?.Name; } catch { }
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    snapshot.ParameterValues[name!] = InspectFamilyHandler.ReadParameterValue(currentType, parameter);

                    string? formula = null;
                    try { formula = parameter.Formula; } catch { }
                    snapshot.ParameterFormulas[name!] = string.IsNullOrEmpty(formula) ? null : formula;
                }
            }
            catch
            {
                // Parameter snapshots are optional; geometry measurements still work without them.
            }
        }
    }
}
