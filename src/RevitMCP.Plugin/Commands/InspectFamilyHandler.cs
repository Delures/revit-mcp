using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Units;

namespace RevitMCP.Plugin.Commands
{
    /// <summary>
    /// Read-only structured snapshot of a family document.
    /// Everything here is available through the public Revit API, but assembling it by hand
    /// (dump scripts) costs many round trips and invites API guessing: CurveByPoints cannot be
    /// passed to OfClass, Dimension.FamilyLabel throws for unlabelled dimensions, and so on.
    /// </summary>
    public static class InspectFamilyHandler
    {
        private static readonly string[] AllSections =
        {
            "info", "parameters", "types", "dimensions", "ref_planes", "ref_points", "curve_elements", "forms"
        };

        public static InspectFamilyResult Execute(UIApplication app, Document doc, InspectFamilyRequest request)
        {
            if (doc == null)
            {
                throw new InvalidOperationException("No active document.");
            }

            var result = new InspectFamilyResult();
            if (!doc.IsFamilyDocument)
            {
                result.Success = false;
                result.Message = "The active document is not a family document. Open a .rfa in the Family Editor first.";
                return result;
            }

            var sections = ResolveSections(request.Sections);
            var counts = new Dictionary<string, int>();
            var truncated = new List<string>();
            int limit = request.Limit <= 0 ? 500 : Math.Min(request.Limit, 5000);
            int offset = Math.Max(0, request.Offset);
            var idFilter = request.ElementIds != null && request.ElementIds.Count > 0
                ? new HashSet<long>(request.ElementIds)
                : null;

            var familyManager = doc.FamilyManager;

            result.Sections = AllSections.Where(s => s == "info" || sections.Contains(s)).ToList();
            result.Document = BuildDocumentInfo(app, doc, familyManager);
            result.Document.TypeCount = CountFamilyTypes(familyManager);
            result.Document.ParameterCount = CountFamilyParameters(familyManager);

            if (sections.Contains("parameters"))
            {
                List<FamilyParameterInfo> items = BuildParameters(familyManager, request.IncludeTypeValues);
                counts["parameters"] = items.Count;
                result.Parameters = Slice(items, offset, limit, "parameters", truncated);
            }

            if (sections.Contains("types"))
            {
                List<FamilyTypeInfo> items = BuildTypes(familyManager, request.IncludeTypeValues);
                counts["types"] = items.Count;
                result.Types = Slice(items, offset, limit, "types", truncated);
            }

            if (sections.Contains("dimensions"))
            {
                List<FamilyDimensionInfo> items = BuildDimensions(doc, idFilter);
                counts["dimensions"] = items.Count;
                result.Dimensions = Slice(items, offset, limit, "dimensions", truncated);
            }

            if (sections.Contains("ref_planes"))
            {
                List<FamilyRefPlaneInfo> items = BuildReferencePlanes(doc, idFilter);
                counts["refPlanes"] = items.Count;
                result.RefPlanes = Slice(items, offset, limit, "refPlanes", truncated);
            }

            if (sections.Contains("ref_points"))
            {
                List<FamilyRefPointInfo> items = BuildReferencePoints(doc, idFilter);
                counts["refPoints"] = items.Count;
                result.RefPoints = Slice(items, offset, limit, "refPoints", truncated);
            }

            if (sections.Contains("curve_elements"))
            {
                List<FamilyCurveElementInfo> items = BuildCurveElements(doc, idFilter);
                counts["curveElements"] = items.Count;
                result.CurveElements = Slice(items, offset, limit, "curveElements", truncated);
            }

            if (sections.Contains("forms"))
            {
                List<FamilyFormInfo> items = BuildForms(doc, idFilter);
                counts["forms"] = items.Count;
                result.Forms = Slice(items, offset, limit, "forms", truncated);
            }

            result.Counts = counts;
            if (truncated.Count > 0)
            {
                result.Truncated = truncated;
            }

            return result;
        }

        private static HashSet<string> ResolveSections(List<string>? requested)
        {
            if (requested == null || requested.Count == 0)
            {
                return new HashSet<string>(AllSections);
            }

            var set = new HashSet<string>(requested.Select(s => (s ?? string.Empty).Trim().ToLowerInvariant()));
            if (set.Contains("all"))
            {
                return new HashSet<string>(AllSections);
            }

            set.Remove("info");
            return set;
        }

        private static List<T> Slice<T>(List<T> items, int offset, int limit, string section, List<string> truncated)
        {
            if (offset == 0 && items.Count <= limit)
            {
                return items;
            }

            if (offset + limit < items.Count)
            {
                truncated.Add(section);
            }

            return items.Skip(offset).Take(limit).ToList();
        }

        private static FamilyDocumentInfo BuildDocumentInfo(UIApplication app, Document doc, FamilyManager? familyManager)
        {
            Family? family = null;
            try { family = doc.OwnerFamily; } catch { }

            string? currentType = null;
            try { currentType = familyManager?.CurrentType?.Name; } catch { }

            return new FamilyDocumentInfo
            {
                Title = doc.Title,
                PathName = string.IsNullOrWhiteSpace(doc.PathName) ? null : doc.PathName,
                IsFamily = doc.IsFamilyDocument,
                FamilyName = family?.Name,
                Category = family?.FamilyCategory?.Name,
                PlacementType = SafePlacementType(family),
                CurrentType = currentType,
                RevitVersion = SafeVersion(app)
            };
        }

        private static string? SafePlacementType(Family? family)
        {
            try { return family?.FamilyPlacementType.ToString(); }
            catch { return null; }
        }

        private static string? SafeVersion(UIApplication app)
        {
            try { return app.Application.VersionNumber; }
            catch { return null; }
        }

        private static int CountFamilyTypes(FamilyManager? familyManager)
        {
            if (familyManager == null) return 0;
            try
            {
                int count = 0;
                foreach (FamilyType _ in familyManager.Types) count++;
                return count;
            }
            catch { return 0; }
        }

        private static int CountFamilyParameters(FamilyManager? familyManager)
        {
            if (familyManager == null) return 0;
            try
            {
                int count = 0;
                foreach (FamilyParameter _ in familyManager.Parameters) count++;
                return count;
            }
            catch { return 0; }
        }

        internal static List<FamilyParameterInfo> BuildParameters(FamilyManager? familyManager, bool includeValues)
        {
            var list = new List<FamilyParameterInfo>();
            if (familyManager == null) return list;

            FamilyType? currentType = null;
            try { currentType = familyManager.CurrentType; } catch { }

            foreach (FamilyParameter fp in familyManager.Parameters)
            {
                DescribeDataType(fp, out string? dataType, out string? dataTypeId);

                var info = new FamilyParameterInfo
                {
                    Id = fp.Id.ToLongId(),
                    Name = fp.Definition?.Name ?? string.Empty,
                    DataType = dataType,
                    DataTypeId = dataTypeId,
                    StorageType = SafeStorageType(fp),
                    Instance = fp.IsInstance,
                    Reporting = SafeReporting(fp),
                    Formula = SafeFormula(fp),
                    Group = SafeGroup(fp),
                    Shared = SafeShared(fp),
                    Guid = SafeGuid(fp),
                    UserModifiable = SafeUserModifiable(fp),
                    CanAssignFormula = SafeCanAssignFormula(fp),
                    DeterminedByFormula = SafeDeterminedByFormula(fp),
                    CurrentValue = includeValues ? SafeValueString(currentType, fp) : null
                };

                list.Add(info);
            }

            return list.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static List<FamilyTypeInfo> BuildTypes(FamilyManager? familyManager, bool includeValues)
        {
            var list = new List<FamilyTypeInfo>();
            if (familyManager == null) return list;

            FamilyType? currentType = null;
            try { currentType = familyManager.CurrentType; } catch { }

            foreach (FamilyType type in familyManager.Types)
            {
                string typeName = SafeTypeName(type) ?? string.Empty;
                bool isCurrent = currentType != null &&
                                 string.Equals(typeName, SafeTypeName(currentType), StringComparison.Ordinal);
                var info = new FamilyTypeInfo
                {
                    Name = typeName,
                    IsCurrent = isCurrent
                };

                if (includeValues && isCurrent)
                {
                    var values = new Dictionary<string, string>();
                    foreach (FamilyParameter fp in familyManager.Parameters)
                    {
                        string? value = SafeValueString(type, fp);
                        if (value != null)
                        {
                            values[fp.Definition?.Name ?? string.Empty] = value;
                        }
                    }
                    info.Values = values;
                }

                list.Add(info);
            }

            return list.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static List<FamilyDimensionInfo> BuildDimensions(Document doc, HashSet<long>? idFilter)
        {
            var list = new List<FamilyDimensionInfo>();

            var views = new FilteredElementCollector(doc)
                .OfClass(typeof(View))
                .Cast<View>()
                .Where(v => !v.IsTemplate)
                .OrderBy(v => v.Id.ToLongId())
                .ToList();

            foreach (View view in views)
            {
                List<Element> elements;
                try
                {
                    elements = new FilteredElementCollector(doc, view.Id)
                        .OfClass(typeof(Dimension))
                        .ToElements()
                        .ToList();
                }
                catch
                {
                    continue;
                }

                foreach (Dimension dim in elements.Cast<Dimension>())
                {
                    long id = dim.Id.ToLongId();
                    if (idFilter != null && !idFilter.Contains(id)) continue;

                    var info = new FamilyDimensionInfo
                    {
                        Id = id,
                        ViewId = view.Id.ToLongId(),
                        ViewName = view.Name,
                        Shape = SafeShape(dim),
                        ValueString = SafeValueString(dim),
                        Segments = SafeSegments(dim),
                        References = BuildDimensionReferences(doc, dim)
                    };

                    ReadDimensionValue(dim, info);
                    ReadDimensionLabel(dim, info);

                    info.LabelableHeuristic = info.Segments == 1
                        && info.References.Count >= 2
                        && info.References.All(r => r.IsGeometric);

                    list.Add(info);
                }
            }

            return list.OrderBy(d => d.Id).ToList();
        }

        private static void ReadDimensionValue(Dimension dim, FamilyDimensionInfo info)
        {
            double? value = null;
            try { value = dim.Value; } catch { }

            if (!value.HasValue) return;

            info.ValueInternal = value.Value;
            switch (info.Shape)
            {
                case "Angular":
                    info.ValueDeg = Math.Round(RevitUnitConverter.RadiansToDegrees(value.Value), 4);
                    break;
                case "Linear":
                case "Radial":
                case "Diameter":
                case "ArcLength":
                case "Spot":
                    info.ValueMm = Math.Round(RevitUnitConverter.FeetToMm(value.Value), 3);
                    break;
            }
        }

        private static void ReadDimensionLabel(Dimension dim, FamilyDimensionInfo info)
        {
            try
            {
                FamilyParameter? label = dim.FamilyLabel;
                if (label == null) return;

                info.LabelParamName = label.Definition?.Name;
                info.LabelReporting = label.IsReporting;
            }
            catch
            {
                // Dimension.FamilyLabel throws for dimensions that cannot be labelled; that is a
                // normal state, not an error (see session history: "This dimension can not be labeled").
            }
        }

        private static List<FamilyDimensionReferenceInfo> BuildDimensionReferences(Document doc, Dimension dim)
        {
            var list = new List<FamilyDimensionReferenceInfo>();

            IEnumerable? refs = null;
            try
            {
                if (dim.AreReferencesAvailable)
                {
                    refs = dim.References;
                }
            }
            catch
            {
                return list;
            }

            if (refs == null) return list;

            int index = 0;
            foreach (object item in refs)
            {
                Reference? reference = item as Reference;
                if (reference == null) continue;

                var info = new FamilyDimensionReferenceInfo
                {
                    Index = index++,
                    ElementId = reference.ElementId.ToLongId()
                };

                try
                {
                    string refType = reference.ElementReferenceType.ToString();
                    info.RefType = refType.Replace("REFERENCE_TYPE_", string.Empty);
                    info.IsGeometric = reference.ElementReferenceType != ElementReferenceType.REFERENCE_TYPE_NONE;
                }
                catch
                {
                    info.RefType = "UNKNOWN";
                }

                Element? element = null;
                try { element = doc.GetElement(reference.ElementId); } catch { }

                if (element != null)
                {
                    info.ElementClass = element.GetType().Name;
                    info.ElementName = SafeElementName(element);
                    info.IsPoint = element is ReferencePoint;
                }

                try
                {
                    info.Stable = reference.ConvertToStableRepresentation(doc);
                }
                catch
                {
                    info.Stable = null;
                }

                list.Add(info);
            }

            return list;
        }

        private static List<FamilyRefPlaneInfo> BuildReferencePlanes(Document doc, HashSet<long>? idFilter)
        {
            var list = new List<FamilyRefPlaneInfo>();

            var planes = new FilteredElementCollector(doc)
                .OfClass(typeof(ReferencePlane))
                .Cast<ReferencePlane>()
                .OrderBy(p => p.Id.ToLongId());

            foreach (ReferencePlane plane in planes)
            {
                long id = plane.Id.ToLongId();
                if (idFilter != null && !idFilter.Contains(id)) continue;

                var info = new FamilyRefPlaneInfo
                {
                    Id = id,
                    Name = plane.Name,
                    Direction = ToVector(plane.Direction),
                    Normal = ToVector(plane.Normal),
                    BubbleEndMm = ToMm(plane.BubbleEnd),
                    FreeEndMm = ToMm(plane.FreeEnd)
                };

                try
                {
                    Plane? geometryPlane = plane.GetPlane();
                    info.OriginMm = geometryPlane == null ? null : ToMm(geometryPlane.Origin);
                }
                catch
                {
                    info.OriginMm = null;
                }

                list.Add(info);
            }

            return list;
        }

        private static List<FamilyRefPointInfo> BuildReferencePoints(Document doc, HashSet<long>? idFilter)
        {
            var list = new List<FamilyRefPointInfo>();

            var points = new FilteredElementCollector(doc)
                .OfClass(typeof(ReferencePoint))
                .Cast<ReferencePoint>()
                .OrderBy(p => p.Id.ToLongId());

            foreach (ReferencePoint point in points)
            {
                long id = point.Id.ToLongId();
                if (idFilter != null && !idFilter.Contains(id)) continue;

                var info = new FamilyRefPointInfo
                {
                    Id = id,
                    Name = point.Name,
                    PositionMm = ToMm(point.Position),
                    Visible = SafeVisible(point),
                    Adaptive = SafeAdaptive(doc, id, AdaptivePointProbe.IsAdaptivePoint),
                    PlacementPoint = SafeAdaptive(doc, id, AdaptivePointProbe.IsPlacementPoint),
                    ShapeHandle = SafeAdaptive(doc, id, AdaptivePointProbe.IsShapeHandlePoint)
                };

                list.Add(info);
            }

            return list;
        }

        private static List<FamilyCurveElementInfo> BuildCurveElements(Document doc, HashSet<long>? idFilter)
        {
            var list = new List<FamilyCurveElementInfo>();

            // OfClass(typeof(CurveByPoints)) / OfClass(typeof(ModelCurve)) throw
            // "exists in the API, but not in Revit's native object model" - CurveElement is the way in.
            var curves = new FilteredElementCollector(doc)
                .OfClass(typeof(CurveElement))
                .Cast<CurveElement>()
                .OrderBy(c => c.Id.ToLongId());

            foreach (CurveElement curve in curves)
            {
                long id = curve.Id.ToLongId();
                if (idFilter != null && !idFilter.Contains(id)) continue;

                var info = new FamilyCurveElementInfo
                {
                    Id = id,
                    ClassName = curve.GetType().Name,
                    Name = SafeElementName(curve),
                    Category = curve.Category?.Name
                };

                ModelCurve? modelCurve = curve as ModelCurve;
                if (modelCurve != null)
                {
                    try { info.IsReferenceLine = modelCurve.IsReferenceLine; } catch { }
                }

                CurveByPoints? byPoints = curve as CurveByPoints;
                if (byPoints != null)
                {
                    try
                    {
                        var pointIds = new List<long>();
                        IEnumerable sequence = byPoints.GetPoints();
                        foreach (object item in sequence)
                        {
                            ReferencePoint? point = item as ReferencePoint;
                            if (point != null) pointIds.Add(point.Id.ToLongId());
                        }
                        info.PointIds = pointIds;
                    }
                    catch
                    {
                        info.PointIds = null;
                    }
                }

                try
                {
                    Curve? geometry = curve.GeometryCurve;
                    if (geometry != null)
                    {
                        info.CurveType = geometry.GetType().Name;
                        info.LengthMm = Math.Round(RevitUnitConverter.FeetToMm(geometry.Length), 3);
                        info.StartMm = ToMm(geometry.GetEndPoint(0));
                        info.EndMm = ToMm(geometry.GetEndPoint(1));

                        Arc? arc = geometry as Arc;
                        if (arc != null)
                        {
                            info.RadiusMm = Math.Round(RevitUnitConverter.FeetToMm(arc.Radius), 3);
                        }
                    }
                }
                catch
                {
                    // A curve element may be invalid after edits; keep the rest of the snapshot.
                }

                list.Add(info);
            }

            return list;
        }

        private static List<FamilyFormInfo> BuildForms(Document doc, HashSet<long>? idFilter)
        {
            var list = new List<FamilyFormInfo>();

            var forms = new FilteredElementCollector(doc)
                .OfClass(typeof(Form))
                .Cast<Form>()
                .OrderBy(f => f.Id.ToLongId());

            var options = new Options { ComputeReferences = false, IncludeNonVisibleObjects = true };

            foreach (Form form in forms)
            {
                long id = form.Id.ToLongId();
                if (idFilter != null && !idFilter.Contains(id)) continue;

                var info = new FamilyFormInfo
                {
                    Id = id,
                    Name = SafeElementName(form),
                    IsSolid = SafeIsSolid(form),
                    ProfileCount = SafeInt(() => form.ProfileCount),
                    PathCurveCount = SafeInt(() => form.PathCurveCount)
                };

                try
                {
                    double volume = 0;
                    double area = 0;
                    AccumulateSolidMetrics(form.get_Geometry(options), ref volume, ref area);
                    info.VolumeM3 = Math.Round(volume * RevitUnitConverter.CuFeetToCuMetersRatio, 6);
                    info.SurfaceAreaM2 = Math.Round(area * RevitUnitConverter.SqFeetToSqMetersRatio, 4);
                }
                catch
                {
                    // Geometry is optional for the snapshot.
                }

                list.Add(info);
            }

            return list;
        }

        private static void AccumulateSolidMetrics(IEnumerable<GeometryObject>? geometry, ref double volume, ref double area)
        {
            if (geometry == null) return;

            foreach (GeometryObject item in geometry)
            {
                Solid? solid = item as Solid;
                if (solid != null)
                {
                    if (solid.Volume > 0)
                    {
                        volume += solid.Volume;
                        area += solid.SurfaceArea;
                    }
                    continue;
                }

                GeometryInstance? instance = item as GeometryInstance;
                if (instance != null)
                {
                    AccumulateSolidMetrics(instance.GetInstanceGeometry(), ref volume, ref area);
                }
            }
        }

        // ---- parameter helpers (version-gated) ----

        internal static void DescribeDataType(FamilyParameter fp, out string? label, out string? raw)
        {
            label = null;
            raw = null;

            try
            {
                Definition? definition = fp.Definition;
                if (definition == null) return;

#if REVIT_2019 || REVIT_2020 || REVIT_2021
                ParameterType parameterType = definition.ParameterType;
                raw = parameterType.ToString();
                try { label = LabelUtils.GetLabelFor(parameterType); }
                catch { label = raw; }
#else
                ForgeTypeId typeId = definition.GetDataType();
                raw = typeId?.TypeId;
                try { label = LabelUtils.GetLabelForSpec(typeId); }
                catch { label = raw; }
#endif
            }
            catch
            {
                // Unknown data type is better than a failed snapshot.
            }
        }

        private static string? SafeGroup(FamilyParameter fp)
        {
            try
            {
                Definition? definition = fp.Definition;
                if (definition == null) return null;

#if REVIT_2019 || REVIT_2020 || REVIT_2021
                return definition.ParameterGroup.ToString();
#else
                ForgeTypeId groupId = definition.GetGroupTypeId();
                try { return LabelUtils.GetLabelForGroup(groupId); }
                catch { return groupId?.TypeId; }
#endif
            }
            catch
            {
                return null;
            }
        }

        private static string? SafeValueString(FamilyType? type, FamilyParameter fp)
        {
            if (type == null) return null;

            try
            {
                switch (fp.StorageType)
                {
                    case StorageType.Double:
                        return type.AsValueString(fp);
                    case StorageType.Integer:
                        return type.AsInteger(fp).ToString();
                    case StorageType.String:
                        return type.AsString(fp);
                    case StorageType.ElementId:
                        ElementId? id = type.AsElementId(fp);
                        return id == null || id == ElementId.InvalidElementId ? null : id.ToLongId().ToString();
                    default:
                        return null;
                }
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Current-type value of a family parameter as a display string. Shared with the dry-run
        /// recorder so before/after parameter values use exactly the same formatting as
        /// inspect_family.
        /// </summary>
        internal static string? ReadParameterValue(FamilyType? type, FamilyParameter parameter)
        {
            return SafeValueString(type, parameter);
        }

        private static string? SafeElementName(Element element)
        {
            try { return element.Name; }
            catch { return null; }
        }

        private static string? SafeStorageType(FamilyParameter fp)
        {
            try { return fp.StorageType.ToString(); }
            catch { return null; }
        }

        private static bool SafeReporting(FamilyParameter fp)
        {
            try { return fp.IsReporting; } catch { return false; }
        }

        private static string? SafeFormula(FamilyParameter fp)
        {
            try { return string.IsNullOrEmpty(fp.Formula) ? null : fp.Formula; } catch { return null; }
        }

        private static bool SafeShared(FamilyParameter fp)
        {
            try { return fp.IsShared; } catch { return false; }
        }

        private static string? SafeGuid(FamilyParameter fp)
        {
            try { return fp.IsShared ? fp.GUID.ToString() : null; } catch { return null; }
        }

        private static bool SafeUserModifiable(FamilyParameter fp)
        {
            try { return fp.UserModifiable; } catch { return false; }
        }

        private static bool SafeCanAssignFormula(FamilyParameter fp)
        {
            try { return fp.CanAssignFormula; } catch { return false; }
        }

        private static bool SafeDeterminedByFormula(FamilyParameter fp)
        {
            try { return fp.IsDeterminedByFormula; } catch { return false; }
        }

        private static string? SafeTypeName(FamilyType type)
        {
            try { return type.Name; } catch { return null; }
        }

        private static string? SafeShape(Dimension dim)
        {
            try { return dim.DimensionShape.ToString(); } catch { return null; }
        }

        private static string? SafeValueString(Dimension dim)
        {
            try { return dim.ValueString; } catch { return null; }
        }

        private static int SafeSegments(Dimension dim)
        {
            try { return dim.NumberOfSegments; } catch { return 0; }
        }

        private static bool SafeVisible(ReferencePoint point)
        {
            try { return point.Visible; } catch { return false; }
        }

        private static bool SafeIsSolid(Form form)
        {
            try
            {
                GenericForm? genericForm = form as GenericForm;
                return genericForm != null && genericForm.IsSolid;
            }
            catch { return false; }
        }

        private static int SafeInt(Func<int> getter)
        {
            try { return getter(); } catch { return 0; }
        }

        private static double[]? ToMm(XYZ? point)
        {
            if (point == null) return null;
            return new[]
            {
                Math.Round(RevitUnitConverter.FeetToMm(point.X), 3),
                Math.Round(RevitUnitConverter.FeetToMm(point.Y), 3),
                Math.Round(RevitUnitConverter.FeetToMm(point.Z), 3)
            };
        }

        private static double[]? ToVector(XYZ? vector)
        {
            if (vector == null) return null;
            return new[]
            {
                Math.Round(vector.X, 6),
                Math.Round(vector.Y, 6),
                Math.Round(vector.Z, 6)
            };
        }

        private enum AdaptivePointProbe
        {
            IsAdaptivePoint,
            IsPlacementPoint,
            IsShapeHandlePoint
        }

        private static bool SafeAdaptive(Document doc, long elementId, AdaptivePointProbe probe)
        {
            try
            {
                ElementId id = ElementIdExtensions.FromLongId(elementId);
                switch (probe)
                {
                    case AdaptivePointProbe.IsPlacementPoint:
                        return AdaptiveComponentFamilyUtils.IsAdaptivePlacementPoint(doc, id);
                    case AdaptivePointProbe.IsShapeHandlePoint:
                        return AdaptiveComponentFamilyUtils.IsAdaptiveShapeHandlePoint(doc, id);
                    default:
                        return AdaptiveComponentFamilyUtils.IsAdaptivePoint(doc, id);
                }
            }
            catch
            {
                return false;
            }
        }
    }
}
