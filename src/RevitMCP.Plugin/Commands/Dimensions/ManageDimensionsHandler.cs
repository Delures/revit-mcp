using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Plugin.Failures;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Dimensions;
using RevitMCP.Shared.Scripting;
using RevitMCP.Shared.Units;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Plugin.Commands.Dimensions
{
    public class ManageDimensionsHandler
    {
        private class WarningCollectorContext : IScriptExecutionContext
        {
            private readonly List<WarningRecord> _warnings = new List<WarningRecord>();
            private readonly List<CapturedDialogRecord> _dialogs = new List<CapturedDialogRecord>();
            private readonly List<string> _logs = new List<string>();
            private readonly List<long> _affected = new List<long>();

            public void Log(object? message) => _logs.Add(message?.ToString() ?? string.Empty);
            public void Print(object? message) => _logs.Add(message?.ToString() ?? string.Empty);
            public void TrackElement(long elementId) => _affected.Add(elementId);
            public void AddAffectedElements(IEnumerable<long> ids) { if (ids != null) _affected.AddRange(ids); }
            public void AddWarning(WarningRecord warning) => _warnings.Add(warning);
            public IReadOnlyList<WarningRecord> GetWarnings() => _warnings;
            public void AddCapturedDialog(CapturedDialogRecord dialog) => _dialogs.Add(dialog);
            public IReadOnlyList<CapturedDialogRecord> GetCapturedDialogs() => _dialogs;
            public IReadOnlyList<string> GetLogs() => _logs;
            public IReadOnlyList<long> GetAffectedElementIds() => _affected;
        }

        public ManageDimensionsResult Execute(UIApplication app, ManageDimensionsRequest request)
            => Execute(app, request, null);

        public ManageDimensionsResult Execute(UIApplication app, ManageDimensionsRequest request, Document? docOverride)
        {
            if (app == null) throw new ArgumentNullException(nameof(app));
            if (request == null) throw new ArgumentNullException(nameof(request));

            string action = (request.Action ?? "inspect").Trim().ToLowerInvariant();
            var result = new ManageDimensionsResult { Action = action };

            var doc = docOverride ?? app.ActiveUIDocument?.Document;
            if (doc == null)
            {
                result.Success = false;
                result.ErrorMessage = "No active document open in Revit.";
                return result;
            }

            try
            {
                View targetView = ResolveTargetView(doc, request);
                DimensionReferenceResolver.ValidateDimensionableView(targetView);

                result.ViewId = targetView.Id.ToLongId();
                result.ViewName = targetView.Name;
                result.ViewType = targetView.ViewType.ToString();
                result.Scale = targetView.Scale;

                if (action == "inspect")
                {
                    return ExecuteInspect(doc, targetView, request, result);
                }

                var scriptContext = new WarningCollectorContext();
                string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, action, "dimensions");
                TransactionStatus commitStatus;

                using (var tx = RevitTransactionHandle.Start(doc, txName, scriptContext))
                {

                    switch (action)
                    {
                        case "create_linear":
                            ExecuteCreateLinear(doc, targetView, request, result);
                            break;

                        case "create_linear_batch":
                            ExecuteCreateLinearBatch(doc, targetView, request, result);
                            break;

                        case "create_spot_elevation":
                            ExecuteCreateSpotElevation(doc, targetView, request, result);
                            break;

                        case "adjust_text":
                            ExecuteAdjustText(doc, targetView, request, result);
                            break;

                        case "adjust_text_batch":
                            ExecuteAdjustTextBatch(doc, targetView, request, result);
                            break;

                        default:
                            tx.RollBack();
                            result.Success = false;
                            result.ErrorMessage =
                                $"Unknown manage_dimensions action '{action}'. Supported: inspect, create_linear, create_linear_batch, create_spot_elevation, adjust_text, adjust_text_batch.";
                            return result;
                    }

                    commitStatus = tx.Commit();
                }

                result.Warnings = scriptContext.GetWarnings().ToList();

                if (commitStatus != TransactionStatus.Committed)
                {
                    string commitError = RevitTransactionHandle.FormatCommitFailure(commitStatus, scriptContext);
                    result.Success = false;
                    result.ErrorMessage = commitError;
                    result.DimensionId = null;
                    result.TextOverlaps = null;
                    result.TotalOverlapCount = 0;

                    if (result.BatchResults != null)
                    {
                        foreach (var item in result.BatchResults)
                        {
                            if (item != null && item.Success)
                            {
                                item.Success = false;
                                item.DimensionId = null;
                                item.ErrorMessage = commitError;
                            }
                        }

                        result.SucceededCount = 0;
                        result.FailedCount = result.BatchResults.Count;
                    }

                    return result;
                }

                if (result.DimensionId.HasValue &&
                    doc.GetElement(ElementIdExtensions.FromLongId(result.DimensionId.Value)) == null)
                {
                    long deletedId = result.DimensionId.Value;
                    string reason = FindWarningReason(result.Warnings, deletedId);
                    result.DimensionId = null;
                    result.Success = false;
                    result.ErrorMessage = $"Dimension {deletedId} was deleted by Revit failure resolution during commit.{reason}";
                    return result;
                }

                if (result.BatchResults != null)
                {
                    bool anyDeleted = false;
                    foreach (var item in result.BatchResults)
                    {
                        if (item != null &&
                            item.Success &&
                            item.DimensionId.HasValue &&
                            doc.GetElement(ElementIdExtensions.FromLongId(item.DimensionId.Value)) == null)
                        {
                            long deletedId = item.DimensionId.Value;
                            string reason = FindWarningReason(result.Warnings, deletedId);
                            item.Success = false;
                            item.DimensionId = null;
                            item.ErrorMessage = $"Dimension {deletedId} was deleted by Revit failure resolution during commit.{reason}";
                            anyDeleted = true;
                        }
                    }

                    if (anyDeleted)
                    {
                        result.SucceededCount = result.BatchResults.Count(b => b != null && b.Success);
                        result.FailedCount = result.BatchResults.Count(b => b == null || !b.Success);
                        if (result.SucceededCount == 0 && result.BatchResults.Count > 0)
                        {
                            result.Success = false;
                            result.ErrorMessage = "All created dimensions were deleted by Revit failure resolution during commit.";
                        }
                    }
                }

                if (string.IsNullOrEmpty(result.ErrorMessage))
                {
                    result.Success = true;
                }
                return result;
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorMessage = $"manage_dimensions ({action}) failed: {ex.Message}";
                return result;
            }
        }

        private static View ResolveTargetView(Document doc, ManageDimensionsRequest request)
        {
            if (request.ViewId.HasValue && request.ViewId.Value > 0)
            {
                var v = doc.GetElement(ElementIdExtensions.FromLongId(request.ViewId.Value)) as View
                    ?? throw new InvalidOperationException($"View {request.ViewId.Value} not found.");
                return v;
            }

            if (string.Equals(request.Action, "adjust_text", StringComparison.OrdinalIgnoreCase) &&
                request.DimensionId.HasValue && request.DimensionId.Value > 0)
            {
                var dim = doc.GetElement(ElementIdExtensions.FromLongId(request.DimensionId.Value)) as Dimension;
                if (dim != null && dim.OwnerViewId != ElementId.InvalidElementId)
                {
                    if (doc.GetElement(dim.OwnerViewId) is View ownerView)
                    {
                        return ownerView;
                    }
                }
            }

            if (string.Equals(request.Action, "adjust_text_batch", StringComparison.OrdinalIgnoreCase) &&
                request.AdjustItems != null)
            {
                foreach (var item in request.AdjustItems)
                {
                    if (item != null && item.DimensionId > 0)
                    {
                        var dim = doc.GetElement(ElementIdExtensions.FromLongId(item.DimensionId)) as Dimension;
                        if (dim != null && dim.OwnerViewId != ElementId.InvalidElementId &&
                            doc.GetElement(dim.OwnerViewId) is View ownerView)
                        {
                            return ownerView;
                        }
                    }
                }
            }

            return doc.ActiveView ?? throw new InvalidOperationException("No active view found in Revit document.");
        }

        private static ManageDimensionsResult ExecuteInspect(
            Document doc,
            View view,
            ManageDimensionsRequest request,
            ManageDimensionsResult result)
        {
            var frame = DimensionReferenceResolver.BuildViewFrame(view);
            var cropUv = DimensionReferenceResolver.TryGetViewCropUvMm(view, frame);
            result.ViewFrame = frame.ToInfo(cropUv);

            result.DimensionsCategoryHidden = SafeGetCategoryHidden(view, BuiltInCategory.OST_Dimensions);
            result.SpotElevationsCategoryHidden = SafeGetCategoryHidden(view, BuiltInCategory.OST_SpotElevations);
            if (view.ViewTemplateId != null && view.ViewTemplateId != ElementId.InvalidElementId &&
                doc.GetElement(view.ViewTemplateId) is View templateView)
            {
                result.ViewTemplateName = templateView.Name;
            }
            if (view is ViewPlan viewPlan)
            {
                result.ViewRangeMm = TryExtractViewRangeMm(doc, viewPlan);
            }

            var typeCache = new Dictionary<long, DimensionTypeInfo>();

            if (request.IncludeDimensionTypes)
            {
                var usageCounts = CountDimensionTypesInProject(doc);
                var allTypes = new FilteredElementCollector(doc)
                    .OfClass(typeof(DimensionType))
                    .Cast<DimensionType>()
                    .Where(dt => dt.StyleType == DimensionStyleType.Linear ||
                                 dt.StyleType == DimensionStyleType.LinearFixed ||
                                 dt.StyleType == DimensionStyleType.SpotElevation)
                    .Select(dt =>
                    {
                        var info = BuildDimensionTypeInfo(dt, view.Scale);
                        info.UsedInProjectCount = usageCounts.TryGetValue(info.Id, out int cnt) ? cnt : 0;
                        typeCache[info.Id] = info;
                        return info;
                    })
                    .ToList();

                result.DimensionTypes = DimensionTextMetrics.FilterDimensionTypesForInspect(
                    allTypes, request.IncludeUnusedDimensionTypes);
            }

            if (request.IncludeExistingDimensions)
            {
                int limit = request.MaxExistingDimensions > 0 ? request.MaxExistingDimensions : 100;
                var dims = new FilteredElementCollector(doc, view.Id)
                    .OfClass(typeof(Dimension))
                    .Cast<Dimension>()
                    .Take(limit)
                    .ToList();

                result.ExistingDimensions = dims.Select(d => new ExistingDimensionInfo
                {
                    Id = d.Id.ToLongId(),
                    StyleType = d.DimensionType?.StyleType.ToString() ?? string.Empty,
                    TypeName = d.DimensionType?.Name ?? string.Empty,
                    NumberOfSegments = d.NumberOfSegments,
                    ValueString = SafeGetValueString(d),
                    BboxUvMm = GetBboxUvMm(d, view, frame),
                    Segments = d is SpotDimension ? new List<DimensionSegmentInfo>() : ExtractSegmentsInfo(d, view, frame, typeCache)
                }).ToList();
            }

            if (request.IncludeDatums)
            {
                PopulateViewDatums(doc, view, result);
            }

            if (request.IncludeLinks)
            {
                PopulateLinksInfo(doc, view, result);
            }

            if (request.DetectOverlaps)
            {
                var labelBoxes = CollectViewLabelBoxes(doc, view, frame, typeCache);
                var (overlaps, totalOverlapCount) = DimensionTextOverlapDetector.DetectOverlaps(
                    labelBoxes, focusDimensionIds: null, maxOverlaps: request.MaxOverlaps);
                result.TextOverlaps = overlaps;
                result.TotalOverlapCount = totalOverlapCount;
            }

            result.Success = true;
            return result;
        }

        private static bool? SafeGetCategoryHidden(View view, BuiltInCategory bic)
        {
            try
            {
                return view.GetCategoryHidden(new ElementId(bic));
            }
            catch
            {
                return null;
            }
        }

        private static ViewRangeInfo? TryExtractViewRangeMm(Document doc, ViewPlan viewPlan)
        {
            try
            {
                var vr = viewPlan.GetViewRange();
                if (vr == null) return null;

                return new ViewRangeInfo
                {
                    TopMm = TryGetPlanPlaneElevationMm(doc, viewPlan, vr, PlanViewPlane.TopClipPlane),
                    CutPlaneMm = TryGetPlanPlaneElevationMm(doc, viewPlan, vr, PlanViewPlane.CutPlane),
                    BottomMm = TryGetPlanPlaneElevationMm(doc, viewPlan, vr, PlanViewPlane.BottomClipPlane),
                    ViewDepthMm = TryGetPlanPlaneElevationMm(doc, viewPlan, vr, PlanViewPlane.ViewDepthPlane)
                };
            }
            catch
            {
                return null;
            }
        }

        private static double? TryGetPlanPlaneElevationMm(Document doc, ViewPlan viewPlan, PlanViewRange vr, PlanViewPlane plane)
        {
            try
            {
                ElementId lvlId = vr.GetLevelId(plane);
                if (lvlId == null || lvlId == ElementId.InvalidElementId || lvlId == PlanViewRange.Unlimited)
                {
                    return null;
                }

                Level? lvl = lvlId == PlanViewRange.Current
                    ? viewPlan.GenLevel
                    : doc.GetElement(lvlId) as Level;

                if (lvl == null) return null;

                double elevFt = lvl.Elevation + vr.GetOffset(plane);
                return Math.Round(RevitUnitConverter.FeetToMm(elevFt), 2);
            }
            catch
            {
                return null;
            }
        }

        private static Dictionary<long, int> CountDimensionTypesInProject(Document doc)
        {
            var counts = new Dictionary<long, int>();
            var allDims = new FilteredElementCollector(doc)
                .OfClass(typeof(Dimension))
                .WhereElementIsNotElementType();

            foreach (var elem in allDims)
            {
                ElementId tid = elem.GetTypeId();
                if (tid == null || tid == ElementId.InvalidElementId) continue;
                long key = tid.ToLongId();
                counts[key] = counts.TryGetValue(key, out int existing) ? existing + 1 : 1;
            }

            return counts;
        }

        private static void PopulateViewDatums(Document doc, View view, ManageDimensionsResult result)
        {
            XYZ viewOrigin = view.Origin;
            XYZ rightDir = view.RightDirection.Normalize();
            XYZ upDir = view.UpDirection.Normalize();
            XYZ viewDir = view.ViewDirection.Normalize();

            // Grids
            var grids = new FilteredElementCollector(doc, view.Id)
                .OfClass(typeof(Grid))
                .Cast<Grid>()
                .Select(g =>
                {
                    string orientation = "curved";
                    string? coordAxis = null;
                    double? coordUvMm = null;

                    if (g.Curve is Line gl)
                    {
                        XYZ normal = gl.Direction.CrossProduct(XYZ.BasisZ);
                        if (normal.GetLength() > 1e-6)
                        {
                            normal = normal.Normalize();
                            (orientation, coordAxis) = ViewCoordinateFrame.ClassifyPlaneOrientation(
                                normal.DotProduct(rightDir), normal.DotProduct(upDir));

                            if (coordAxis != null)
                            {
                                XYZ axisVec = coordAxis == "U" ? rightDir : upDir;
                                double coordFt = (gl.GetEndPoint(0) - viewOrigin).DotProduct(axisVec);
                                coordUvMm = Math.Round(RevitUnitConverter.FeetToMm(coordFt), 2);
                            }
                        }
                    }

                    return new ViewDatumInfo
                    {
                        Id = g.Id.ToLongId(),
                        Name = g.Name ?? string.Empty,
                        Orientation = orientation,
                        CoordAxis = coordAxis,
                        CoordUvMm = coordUvMm
                    };
                })
                .OrderBy(d => d.Orientation)
                .ThenBy(d => d.CoordUvMm ?? double.MaxValue)
                .ThenBy(d => d.Name)
                .ToList();

            if (grids.Count > 0)
            {
                result.Grids = grids;
            }

            // Levels (relevant on views whose vertical axis is aligned with world Z: sections, elevations, vertical details)
            bool hasVerticalZAxis = view.ViewType == ViewType.Section ||
                                    view.ViewType == ViewType.Elevation ||
                                    (view.ViewType == ViewType.Detail && Math.Abs(XYZ.BasisZ.DotProduct(upDir)) > 0.98);
            if (hasVerticalZAxis)
            {
                var levels = new FilteredElementCollector(doc, view.Id)
                    .OfClass(typeof(Level))
                    .Cast<Level>()
                    .Select(lvl =>
                    {
                        double elevMm = Math.Round(RevitUnitConverter.FeetToMm(lvl.Elevation), 2);
                        XYZ pt = new XYZ(viewOrigin.X, viewOrigin.Y, lvl.Elevation);
                        double coordV = Math.Round(RevitUnitConverter.FeetToMm((pt - viewOrigin).DotProduct(upDir)), 2);
                        return new ViewDatumInfo
                        {
                            Id = lvl.Id.ToLongId(),
                            Name = lvl.Name ?? string.Empty,
                            Orientation = "horizontal",
                            CoordAxis = "V",
                            CoordUvMm = coordV,
                            ElevationMm = elevMm
                        };
                    })
                    .OrderBy(l => l.ElevationMm ?? 0)
                    .ToList();

                if (levels.Count > 0)
                {
                    result.Levels = levels;
                }
            }

            // Reference planes visible in view (excluding planes parallel to view plane)
            var refPlanes = new FilteredElementCollector(doc, view.Id)
                .OfClass(typeof(ReferencePlane))
                .Cast<ReferencePlane>()
                .Select(rp =>
                {
                    XYZ normal = rp.Normal;
                    if (normal.GetLength() < 1e-6) return null;
                    normal = normal.Normalize();

                    if (Math.Abs(normal.DotProduct(viewDir)) > 0.98)
                    {
                        return null;
                    }

                    var (orientation, coordAxis) = ViewCoordinateFrame.ClassifyPlaneOrientation(
                        normal.DotProduct(rightDir), normal.DotProduct(upDir));

                    double? coordUvMm = null;
                    if (coordAxis != null)
                    {
                        XYZ mid = 0.5 * (rp.BubbleEnd + rp.FreeEnd);
                        XYZ axisVec = coordAxis == "U" ? rightDir : upDir;
                        coordUvMm = Math.Round(RevitUnitConverter.FeetToMm((mid - viewOrigin).DotProduct(axisVec)), 2);
                    }

                    return new ViewDatumInfo
                    {
                        Id = rp.Id.ToLongId(),
                        Name = rp.Name ?? string.Empty,
                        Orientation = orientation,
                        CoordAxis = coordAxis,
                        CoordUvMm = coordUvMm
                    };
                })
                .Where(x => x != null)
                .Cast<ViewDatumInfo>()
                .OrderByDescending(r => !string.IsNullOrWhiteSpace(r.Name))
                .ThenBy(r => r.Orientation)
                .ThenBy(r => r.CoordUvMm ?? double.MaxValue)
                .ThenBy(r => r.Name)
                .Take(50)
                .ToList();

            if (refPlanes.Count > 0)
            {
                result.ReferencePlanes = refPlanes;
            }
        }

        private static void PopulateLinksInfo(Document doc, View view, ManageDimensionsResult result)
        {
            var allLinks = new FilteredElementCollector(doc)
                .OfClass(typeof(RevitLinkInstance))
                .Cast<RevitLinkInstance>()
                .ToList();

            if (allLinks.Count == 0)
            {
                return;
            }

            var visibleIds = new HashSet<long>(
                new FilteredElementCollector(doc, view.Id)
                    .OfClass(typeof(RevitLinkInstance))
                    .ToElementIds()
                    .Select(id => id.ToLongId()));

            result.Links = allLinks
                .Select(link =>
                {
                    long id = link.Id.ToLongId();
                    TransformPoint3D? originMm = null;
                    try
                    {
                        originMm = DimensionReferenceResolver.ToPointMm(link.GetTotalTransform().Origin);
                        originMm = new TransformPoint3D(
                            Math.Round(originMm.X, 2),
                            Math.Round(originMm.Y, 2),
                            Math.Round(originMm.Z, 2));
                    }
                    catch
                    {
                        // ignore unloadable transform
                    }

                    return new ViewLinkInfo
                    {
                        LinkInstanceId = id,
                        Name = link.Name ?? string.Empty,
                        IsLoaded = link.GetLinkDocument() != null,
                        VisibleInView = visibleIds.Contains(id),
                        OriginMm = originMm
                    };
                })
                .OrderByDescending(l => l.VisibleInView)
                .ThenByDescending(l => l.IsLoaded)
                .ThenBy(l => l.Name)
                .ToList();
        }

        private static (List<ResolvedWitness> Resolved, Line DimLine) BuildLinearDimensionGeometry(
            Document doc,
            View view,
            ViewCoordinateFrame frame,
            string? direction,
            double? lineOffsetMm,
            UvPointMm? lineStartUvMm,
            UvPointMm? lineEndUvMm,
            TransformPoint3D? lineStartMm,
            TransformPoint3D? lineEndMm,
            List<DimensionWitnessSpec>? witnesses,
            bool sortWitnesses,
            double deduplicateToleranceMm)
        {
            if (witnesses == null || witnesses.Count == 0)
            {
                throw new InvalidOperationException("'witnesses' array is required for create_linear.");
            }

            string dirStr = (direction ?? "horizontal").Trim().ToLowerInvariant();
            bool hasExplicitLine = (lineStartUvMm != null && lineEndUvMm != null) ||
                                   (lineStartMm != null && lineEndMm != null);

            if (dirStr == "aligned" && !hasExplicitLine)
            {
                throw new InvalidOperationException(
                    "direction='aligned' requires explicit 'lineStartUvMm'+'lineEndUvMm' or 'lineStartMm'+'lineEndMm' defining the dimension line direction and position.");
            }

            XYZ measureDir;
            XYZ? explicitStart = null;
            XYZ? explicitEnd = null;
            if (hasExplicitLine)
            {
                explicitStart = ResolveLineEndpoint(lineStartUvMm, lineStartMm, frame);
                explicitEnd = ResolveLineEndpoint(lineEndUvMm, lineEndMm, frame);
                XYZ diff = explicitEnd - explicitStart;
                if (diff.GetLength() < RevitUnitConverter.MmToFeet(1.0))
                {
                    throw new InvalidOperationException("Explicit dimension line start and end points are identical.");
                }
                measureDir = diff.Normalize();
            }
            else if (dirStr == "vertical" || dirStr == "v" || dirStr == "y")
            {
                measureDir = view.UpDirection.Normalize();
            }
            else
            {
                measureDir = view.RightDirection.Normalize();
            }

            var resolved = DimensionReferenceResolver.ResolveWitnesses(
                doc, view, frame, measureDir,
                witnesses, sortWitnesses, deduplicateToleranceMm);

            Line dimLine;
            if (hasExplicitLine)
            {
                dimLine = Line.CreateBound(explicitStart!, explicitEnd!);
            }
            else
            {
                if (!lineOffsetMm.HasValue)
                {
                    throw new InvalidOperationException(
                        "'lineOffsetMm' is required unless explicit 'lineStartUvMm'+'lineEndUvMm' or 'lineStartMm'+'lineEndMm' are provided.");
                }

                double offsetFeet = RevitUnitConverter.MmToFeet(lineOffsetMm.Value);
                XYZ perpDir = (dirStr == "vertical" || dirStr == "v" || dirStr == "y")
                    ? view.RightDirection.Normalize()
                    : view.UpDirection.Normalize();

                double minCoord = resolved.Min(w => w.AxisCoordFeet);
                double maxCoord = resolved.Max(w => w.AxisCoordFeet);
                double tailFeet = RevitUnitConverter.MmToFeet(200.0);

                XYZ basePt = view.Origin + offsetFeet * perpDir;
                XYZ lineStart = basePt + (minCoord - tailFeet) * measureDir;
                XYZ lineEnd = basePt + (maxCoord + tailFeet) * measureDir;
                dimLine = Line.CreateBound(lineStart, lineEnd);
            }

            return (resolved, dimLine);
        }

        private static void ExecuteCreateLinear(
            Document doc,
            View view,
            ManageDimensionsRequest request,
            ManageDimensionsResult result)
        {
            var frame = DimensionReferenceResolver.BuildViewFrame(view);
            var (resolved, dimLine) = BuildLinearDimensionGeometry(
                doc, view, frame,
                request.Direction,
                request.LineOffsetMm,
                request.LineStartUvMm,
                request.LineEndUvMm,
                request.LineStartMm,
                request.LineEndMm,
                request.Witnesses,
                request.SortWitnesses,
                request.DeduplicateToleranceMm);

            var refArray = new ReferenceArray();
            foreach (var w in resolved)
            {
                refArray.Append(w.Reference);
            }

            DimensionType? dimType = ResolveDimensionType(doc, request.DimensionTypeId, request.DimensionTypeName, isSpot: false);
            Dimension dim = dimType != null
                ? doc.Create.NewDimension(view, dimLine, refArray, dimType)
                : doc.Create.NewDimension(view, dimLine, refArray);

            if (dim == null)
            {
                throw new InvalidOperationException("Revit returned null from Document.Create.NewDimension.");
            }

            doc.Regenerate();

            // Optional global text overrides
            bool hasGlobalOverrides = !string.IsNullOrEmpty(request.Prefix) || !string.IsNullOrEmpty(request.Suffix) ||
                                      !string.IsNullOrEmpty(request.Above) || !string.IsNullOrEmpty(request.Below);
            if (hasGlobalOverrides)
            {
                ApplyTextOverrides(dim, request.Prefix, request.Suffix, request.Above, request.Below);
                doc.Regenerate();
            }

            // Deterministic autoStagger (enabled by default for create_linear) + optional explicit adjustments
            bool useAutoStagger = request.AutoStagger ?? true;
            bool modifiedAfterCreate = false;
            if (useAutoStagger)
            {
                modifiedAfterCreate |= ApplyAutoStagger(doc, dim, view, frame, request.TextAdjustments, resetBeforeStagger: false);
            }

            if (request.TextAdjustments != null && request.TextAdjustments.Count > 0)
            {
                ApplyAdjustments(dim, view, frame, request.TextAdjustments);
                modifiedAfterCreate = true;
            }

            if (modifiedAfterCreate)
            {
                doc.Regenerate();
            }

            var startUv = frame.WorldToUvMm(DimensionReferenceResolver.ToPointMm(dimLine.GetEndPoint(0)));
            var endUv = frame.WorldToUvMm(DimensionReferenceResolver.ToPointMm(dimLine.GetEndPoint(1)));

            result.DimensionId = dim.Id.ToLongId();
            result.TypeName = dim.DimensionType?.Name;
            result.NumberOfSegments = dim.NumberOfSegments;
            result.IsChain = dim.NumberOfSegments > 0;
            result.ValueString = SafeGetValueString(dim);
            result.LineUvMm = new UvLineMm
            {
                StartU = startUv.U,
                StartV = startUv.V,
                EndU = endUv.U,
                EndV = endUv.V
            };
            result.BboxUvMm = GetBboxUvMm(dim, view, frame);
            result.Segments = ExtractSegmentsInfo(dim, view, frame);
            result.ResolvedWitnesses = resolved.Select((w, i) => new ResolvedWitnessInfo
            {
                Index = i,
                Label = w.Label,
                Source = w.Source,
                ElementId = w.ElementId,
                LinkInstanceId = w.LinkInstanceId,
                AxisPositionUvMm = w.AxisCoordMm,
                StableRepresentation = w.StableRepresentation
            }).ToList();
        }

        private static void ExecuteCreateLinearBatch(
            Document doc,
            View view,
            ManageDimensionsRequest request,
            ManageDimensionsResult result)
        {
            if (request.Items == null || request.Items.Count == 0)
            {
                throw new InvalidOperationException("'items' array is required and must be non-empty for create_linear_batch.");
            }

            var frame = DimensionReferenceResolver.BuildViewFrame(view);
            DimensionType? defaultDimType = ResolveDimensionType(doc, request.DimensionTypeId, request.DimensionTypeName, isSpot: false);
            var typeNameCache = new Dictionary<string, DimensionType?>(StringComparer.OrdinalIgnoreCase);
            var typeInfoCache = new Dictionary<long, DimensionTypeInfo>();

            var batchResults = new DimensionBatchItemResult?[request.Items.Count];
            var created = new List<(int Index, LinearDimensionBatchItemSpec Spec, Dimension Dim)>(request.Items.Count);
            var staggeredMap = new Dictionary<int, bool>();

            // Phase 1: Create all dimensions in the single transaction.
            for (int i = 0; i < request.Items.Count; i++)
            {
                var item = request.Items[i];
                if (item == null)
                {
                    var nullErr = "Batch item at index " + i + " is null.";
                    if (!request.ContinueOnError) throw new InvalidOperationException(nullErr);
                    batchResults[i] = new DimensionBatchItemResult
                    {
                        Index = i,
                        Success = false,
                        ErrorMessage = nullErr
                    };
                    continue;
                }

                try
                {
                    bool sortWitnesses = item.SortWitnesses ?? request.SortWitnesses;
                    double dedupTol = item.DeduplicateToleranceMm ?? request.DeduplicateToleranceMm;

                    DimensionType? itemType = defaultDimType;
                    if (item.DimensionTypeId.HasValue && item.DimensionTypeId.Value > 0)
                    {
                        itemType = ResolveDimensionType(doc, item.DimensionTypeId, null, isSpot: false);
                    }
                    else if (!string.IsNullOrWhiteSpace(item.DimensionTypeName))
                    {
                        string trimmedName = item.DimensionTypeName!.Trim();
                        if (!typeNameCache.TryGetValue(trimmedName, out itemType))
                        {
                            itemType = ResolveDimensionType(doc, null, trimmedName, isSpot: false);
                            typeNameCache[trimmedName] = itemType;
                        }
                    }

                    var (resolved, dimLine) = BuildLinearDimensionGeometry(
                        doc, view, frame,
                        item.Direction,
                        item.LineOffsetMm,
                        item.LineStartUvMm,
                        item.LineEndUvMm,
                        item.LineStartMm,
                        item.LineEndMm,
                        item.Witnesses,
                        sortWitnesses,
                        dedupTol);

                    var refArray = new ReferenceArray();
                    foreach (var w in resolved)
                    {
                        refArray.Append(w.Reference);
                    }

                    Dimension dim = itemType != null
                        ? doc.Create.NewDimension(view, dimLine, refArray, itemType)
                        : doc.Create.NewDimension(view, dimLine, refArray);

                    if (dim == null)
                    {
                        throw new InvalidOperationException("Revit returned null from Document.Create.NewDimension.");
                    }

                    string? prefix = item.Prefix ?? request.Prefix;
                    string? suffix = item.Suffix ?? request.Suffix;
                    string? above = item.Above ?? request.Above;
                    string? below = item.Below ?? request.Below;
                    if (!string.IsNullOrEmpty(prefix) || !string.IsNullOrEmpty(suffix) ||
                        !string.IsNullOrEmpty(above) || !string.IsNullOrEmpty(below))
                    {
                        ApplyTextOverrides(dim, prefix, suffix, above, below);
                    }

                    created.Add((i, item, dim));
                }
                catch (Exception ex)
                {
                    if (!request.ContinueOnError)
                    {
                        throw new InvalidOperationException($"Batch item [{i}] ({item.Label ?? "unnamed"}): {ex.Message}", ex);
                    }

                    batchResults[i] = new DimensionBatchItemResult
                    {
                        Index = i,
                        Label = item.Label,
                        Success = false,
                        ErrorMessage = ex.Message
                    };
                }
            }

            // Phase 2: Single doc.Regenerate() before computing resting bboxes and stagger positions.
            if (created.Count > 0)
            {
                doc.Regenerate();
            }

            // Phase 3: Apply deterministic autoStagger and explicit text adjustments.
            bool anyModified = false;
            foreach (var entry in created)
            {
                try
                {
                    bool useAutoStagger = entry.Spec.AutoStagger ?? request.AutoStagger ?? true;
                    bool staggered = false;
                    if (useAutoStagger)
                    {
                        staggered = ApplyAutoStagger(
                            doc, entry.Dim, view, frame, entry.Spec.TextAdjustments,
                            resetBeforeStagger: false, typeCache: typeInfoCache);
                        anyModified |= staggered;
                    }

                    if (entry.Spec.TextAdjustments != null && entry.Spec.TextAdjustments.Count > 0)
                    {
                        ApplyAdjustments(entry.Dim, view, frame, entry.Spec.TextAdjustments);
                        anyModified = true;
                    }

                    staggeredMap[entry.Index] = staggered;
                }
                catch (Exception ex)
                {
                    if (!request.ContinueOnError)
                    {
                        throw new InvalidOperationException($"Batch item [{entry.Index}] ({entry.Spec.Label ?? "unnamed"}) text adjustment failed: {ex.Message}", ex);
                    }

                    batchResults[entry.Index] = new DimensionBatchItemResult
                    {
                        Index = entry.Index,
                        Label = entry.Spec.Label,
                        Success = false,
                        DimensionId = entry.Dim.Id.ToLongId(),
                        NumberOfSegments = entry.Dim.NumberOfSegments,
                        ValueString = SafeGetValueString(entry.Dim),
                        ErrorMessage = $"Dimension created but text adjustment failed: {ex.Message}"
                    };
                }
            }

            // Phase 4: Final doc.Regenerate() if any text positions changed.
            if (anyModified)
            {
                doc.Regenerate();
            }

            // Phase 5: Assemble compact per-item results.
            var createdIds = new HashSet<long>();
            foreach (var entry in created)
            {
                long dimId = entry.Dim.Id.ToLongId();
                createdIds.Add(dimId);

                if (batchResults[entry.Index] != null)
                {
                    continue;
                }

                batchResults[entry.Index] = BuildCompactBatchItemResult(
                    entry.Index,
                    entry.Spec.Label,
                    entry.Dim,
                    staggeredMap.TryGetValue(entry.Index, out bool stag) && stag);
            }

            FinalizeBatchSummary(result, batchResults);

            // Phase 6: Detect 2D text-label overlaps involving the newly created dimensions.
            if (request.DetectOverlaps && createdIds.Count > 0)
            {
                var labelBoxes = CollectViewLabelBoxes(doc, view, frame, typeInfoCache);
                var (overlaps, totalOverlapCount) = DimensionTextOverlapDetector.DetectOverlaps(
                    labelBoxes, focusDimensionIds: createdIds, maxOverlaps: request.MaxOverlaps);
                result.TextOverlaps = overlaps;
                result.TotalOverlapCount = totalOverlapCount;
            }
        }

        private static void ExecuteCreateSpotElevation(
            Document doc,
            View view,
            ManageDimensionsRequest request,
            ManageDimensionsResult result)
        {
            if (!request.ElementId.HasValue || request.ElementId.Value <= 0)
            {
                throw new InvalidOperationException("'elementId' is required for create_spot_elevation.");
            }

            var frame = DimensionReferenceResolver.BuildViewFrame(view);
            var (faceInfo, originPt, _) = DimensionReferenceResolver.ResolveSpotTargetAndPoint(
                doc, view, frame,
                request.ElementId.Value,
                request.LinkInstanceId,
                request.Side ?? "top",
                request.NearPointMm,
                request.OriginUvMm,
                request.OriginMm);

            bool isSectionOrElev = view.ViewType == ViewType.Section || view.ViewType == ViewType.Elevation;
            var (defaultBend, defaultEnd) = DimensionTextMetrics.ComputeDefaultSpotOffsetsMm(view.Scale, isSectionOrElev);

            var bendOff = request.BendOffsetUvMm ?? defaultBend;
            var endOff = request.EndOffsetUvMm ?? defaultEnd;

            XYZ bendPt = request.HasLeader
                ? originPt + RevitUnitConverter.MmToFeet(bendOff.Du) * view.RightDirection + RevitUnitConverter.MmToFeet(bendOff.Dv) * view.UpDirection
                : originPt;
            XYZ endPt = request.HasLeader
                ? originPt + RevitUnitConverter.MmToFeet(endOff.Du) * view.RightDirection + RevitUnitConverter.MmToFeet(endOff.Dv) * view.UpDirection
                : originPt;

            SpotDimension spot = doc.Create.NewSpotElevation(
                view,
                faceInfo.Reference,
                originPt,
                bendPt,
                endPt,
                originPt,
                request.HasLeader);

            if (spot == null)
            {
                throw new InvalidOperationException("Revit returned null from Document.Create.NewSpotElevation.");
            }

            DimensionType? spotType = ResolveDimensionType(doc, request.DimensionTypeId, request.DimensionTypeName, isSpot: true);
            if (spotType != null && spot.GetTypeId() != spotType.Id)
            {
                spot.ChangeTypeId(spotType.Id);
            }

            doc.Regenerate();

            result.DimensionId = spot.Id.ToLongId();
            result.TypeName = spot.DimensionType?.Name;
            result.ValueString = SafeGetValueString(spot);
            result.OriginUvMm = TryPointToUv(frame, () => spot.Origin);
#if REVIT_2019 || REVIT_2020
            result.ShoulderUvMm = request.HasLeader ? TryPointToUv(frame, () => bendPt) : result.OriginUvMm;
#else
            result.ShoulderUvMm = TryPointToUv(frame, () => spot.LeaderShoulderPosition);
#endif
            result.EndUvMm = TryPointToUv(frame, () => spot.LeaderEndPosition);
            result.BboxUvMm = GetBboxUvMm(spot, view, frame);
        }

        private static void ExecuteAdjustText(
            Document doc,
            View view,
            ManageDimensionsRequest request,
            ManageDimensionsResult result)
        {
            if (!request.DimensionId.HasValue || request.DimensionId.Value <= 0)
            {
                throw new InvalidOperationException("'dimensionId' is required for adjust_text.");
            }

            bool useAutoStagger = request.AutoStagger ?? false;
            bool hasExplicit = request.Adjustments != null && request.Adjustments.Count > 0;

            if (!useAutoStagger && !hasExplicit)
            {
                throw new InvalidOperationException("Provide 'adjustments' array or set 'autoStagger: true' for adjust_text.");
            }

            var dim = doc.GetElement(ElementIdExtensions.FromLongId(request.DimensionId.Value)) as Dimension
                ?? throw new InvalidOperationException($"Dimension {request.DimensionId.Value} not found.");

            var frame = DimensionReferenceResolver.BuildViewFrame(view);
            bool anyApplied = false;

            if (useAutoStagger)
            {
                anyApplied |= ApplyAutoStagger(doc, dim, view, frame, request.Adjustments, resetBeforeStagger: true);
            }

            if (hasExplicit)
            {
                ApplyAdjustments(dim, view, frame, request.Adjustments!);
                anyApplied = true;
            }

            if (anyApplied)
            {
                doc.Regenerate();
            }

            result.DimensionId = dim.Id.ToLongId();
            result.TypeName = dim.DimensionType?.Name;
            result.NumberOfSegments = dim.NumberOfSegments;
            result.IsChain = dim.NumberOfSegments > 0;
            result.ValueString = SafeGetValueString(dim);
            result.BboxUvMm = GetBboxUvMm(dim, view, frame);
            result.Segments = ExtractSegmentsInfo(dim, view, frame);
        }

        private static void ExecuteAdjustTextBatch(
            Document doc,
            View defaultView,
            ManageDimensionsRequest request,
            ManageDimensionsResult result)
        {
            if (request.AdjustItems == null || request.AdjustItems.Count == 0)
            {
                throw new InvalidOperationException("'adjustItems' array is required and must be non-empty for adjust_text_batch.");
            }

            var defaultFrame = DimensionReferenceResolver.BuildViewFrame(defaultView);
            var viewCache = new Dictionary<long, (View View, ViewCoordinateFrame Frame)>
            {
                [defaultView.Id.ToLongId()] = (defaultView, defaultFrame)
            };
            var typeInfoCache = new Dictionary<long, DimensionTypeInfo>();

            var batchResults = new DimensionBatchItemResult?[request.AdjustItems.Count];
            var validated = new List<(int Index, AdjustDimensionBatchItemSpec Spec, Dimension Dim, View View, ViewCoordinateFrame Frame, bool UseAutoStagger, bool HasExplicit)>(request.AdjustItems.Count);
            bool anyPreReset = false;

            // Phase 1: Validate targets, adjustability, and perform all pre-resets before a single Regenerate().
            for (int i = 0; i < request.AdjustItems.Count; i++)
            {
                var item = request.AdjustItems[i];
                if (item == null)
                {
                    var nullErr = "Batch item at index " + i + " is null.";
                    if (!request.ContinueOnError) throw new InvalidOperationException(nullErr);
                    batchResults[i] = new DimensionBatchItemResult { Index = i, Success = false, ErrorMessage = nullErr };
                    continue;
                }

                try
                {
                    if (item.DimensionId <= 0)
                    {
                        throw new InvalidOperationException("'dimensionId' must be positive.");
                    }

                    bool useAutoStagger = item.AutoStagger ?? request.AutoStagger ?? false;
                    bool hasExplicit = item.Adjustments != null && item.Adjustments.Count > 0;
                    if (!useAutoStagger && !hasExplicit)
                    {
                        throw new InvalidOperationException("Provide 'adjustments' or set 'autoStagger: true'.");
                    }

                    var dim = doc.GetElement(ElementIdExtensions.FromLongId(item.DimensionId)) as Dimension
                        ?? throw new InvalidOperationException($"Dimension {item.DimensionId} not found.");

                    (View ownerView, ViewCoordinateFrame ownerFrame) = ResolveOwnerViewAndFrame(doc, dim, defaultView, defaultFrame, viewCache);

                    var explicitExcluded = new HashSet<int>();
                    if (hasExplicit)
                    {
                        ValidateAdjustmentsAndPreReset(dim, item.Adjustments!, performReset: false, out _);
                        foreach (var adj in item.Adjustments!)
                        {
                            if (adj != null) explicitExcluded.Add(adj.SegmentIndex ?? 0);
                        }
                    }

                    if (useAutoStagger)
                    {
                        anyPreReset |= ResetNonExcludedSegments(dim, explicitExcluded);
                    }

                    if (hasExplicit)
                    {
                        ValidateAdjustmentsAndPreReset(dim, item.Adjustments!, performReset: true, out bool explicitReset);
                        anyPreReset |= explicitReset;
                    }

                    validated.Add((i, item, dim, ownerView, ownerFrame, useAutoStagger, hasExplicit));
                }
                catch (Exception ex)
                {
                    if (!request.ContinueOnError)
                    {
                        throw new InvalidOperationException($"Adjust batch item [{i}] (Dim {item.DimensionId}): {ex.Message}", ex);
                    }

                    batchResults[i] = new DimensionBatchItemResult
                    {
                        Index = i,
                        Label = item.Label,
                        DimensionId = item.DimensionId > 0 ? item.DimensionId : (long?)null,
                        Success = false,
                        ErrorMessage = ex.Message
                    };
                }
            }

            // Phase 2: Single doc.Regenerate() after all pre-resets.
            if (anyPreReset)
            {
                doc.Regenerate();
            }

            // Phase 3: Apply autoStagger and explicit adjustments.
            bool anyModified = false;
            var staggeredMap = new Dictionary<int, bool>();
            foreach (var entry in validated)
            {
                try
                {
                    bool staggered = false;
                    if (entry.UseAutoStagger)
                    {
                        staggered = ApplyAutoStagger(
                            doc, entry.Dim, entry.View, entry.Frame, entry.Spec.Adjustments,
                            resetBeforeStagger: false, typeCache: typeInfoCache);
                        anyModified |= staggered;
                    }

                    if (entry.HasExplicit)
                    {
                        ApplyAdjustments(entry.Dim, entry.View, entry.Frame, entry.Spec.Adjustments!, skipPreReset: true);
                        anyModified = true;
                    }

                    staggeredMap[entry.Index] = staggered;
                }
                catch (Exception ex)
                {
                    if (!request.ContinueOnError)
                    {
                        throw new InvalidOperationException($"Adjust batch item [{entry.Index}] (Dim {entry.Spec.DimensionId}): {ex.Message}", ex);
                    }

                    batchResults[entry.Index] = new DimensionBatchItemResult
                    {
                        Index = entry.Index,
                        Label = entry.Spec.Label,
                        DimensionId = entry.Dim.Id.ToLongId(),
                        Success = false,
                        ErrorMessage = ex.Message
                    };
                }
            }

            // Phase 4: Final doc.Regenerate().
            if (anyModified)
            {
                doc.Regenerate();
            }

            // Phase 5: Assemble compact per-item results.
            var adjustedIds = new HashSet<long>();
            foreach (var entry in validated)
            {
                long dimId = entry.Dim.Id.ToLongId();
                adjustedIds.Add(dimId);

                if (batchResults[entry.Index] != null)
                {
                    continue;
                }

                batchResults[entry.Index] = BuildCompactBatchItemResult(
                    entry.Index,
                    entry.Spec.Label,
                    entry.Dim,
                    staggeredMap.TryGetValue(entry.Index, out bool stag) && stag);
            }

            FinalizeBatchSummary(result, batchResults);

            // Phase 6: Detect remaining 2D text-label overlaps involving the adjusted dimensions.
            if (request.DetectOverlaps && adjustedIds.Count > 0)
            {
                var labelBoxes = CollectViewLabelBoxes(doc, defaultView, defaultFrame, typeInfoCache);
                var (overlaps, totalOverlapCount) = DimensionTextOverlapDetector.DetectOverlaps(
                    labelBoxes, focusDimensionIds: adjustedIds, maxOverlaps: request.MaxOverlaps);
                result.TextOverlaps = overlaps;
                result.TotalOverlapCount = totalOverlapCount;
            }
        }

        private static (View View, ViewCoordinateFrame Frame) ResolveOwnerViewAndFrame(
            Document doc,
            Dimension dim,
            View fallbackView,
            ViewCoordinateFrame fallbackFrame,
            Dictionary<long, (View View, ViewCoordinateFrame Frame)> viewCache)
        {
            if (dim.OwnerViewId != ElementId.InvalidElementId)
            {
                long vid = dim.OwnerViewId.ToLongId();
                if (viewCache.TryGetValue(vid, out var cached))
                {
                    return cached;
                }

                if (doc.GetElement(dim.OwnerViewId) is View ownerView)
                {
                    var entry = (ownerView, DimensionReferenceResolver.BuildViewFrame(ownerView));
                    viewCache[vid] = entry;
                    return entry;
                }
            }

            return (fallbackView, fallbackFrame);
        }

        private static DimensionBatchItemResult BuildCompactBatchItemResult(
            int index,
            string? label,
            Dimension dim,
            bool autoStaggered)
        {
            List<string>? segVals = null;
            if (dim.NumberOfSegments > 0)
            {
                segVals = new List<string>(dim.NumberOfSegments);
                foreach (DimensionSegment seg in dim.Segments)
                {
                    segVals.Add(SafeGetSegmentValueString(seg) ?? string.Empty);
                }
            }

            return new DimensionBatchItemResult
            {
                Index = index,
                Label = label,
                Success = true,
                DimensionId = dim.Id.ToLongId(),
                NumberOfSegments = dim.NumberOfSegments,
                ValueString = SafeGetValueString(dim),
                SegmentValues = segVals,
                AutoStaggered = autoStaggered
            };
        }

        private static void FinalizeBatchSummary(ManageDimensionsResult result, DimensionBatchItemResult?[] batchResults)
        {
            var list = new List<DimensionBatchItemResult>(batchResults.Length);
            int succeeded = 0;
            int failed = 0;

            for (int i = 0; i < batchResults.Length; i++)
            {
                var item = batchResults[i] ?? new DimensionBatchItemResult
                {
                    Index = i,
                    Success = false,
                    ErrorMessage = "Unknown batch processing error."
                };
                list.Add(item);
                if (item.Success) succeeded++;
                else failed++;
            }

            result.TotalRequested = list.Count;
            result.SucceededCount = succeeded;
            result.FailedCount = failed;
            result.BatchResults = list;

            if (list.Count > 0 && succeeded == 0)
            {
                result.Success = false;
                result.ErrorMessage = "All batch items failed. See batchResults for details.";
            }
        }

        private static bool ResetNonExcludedSegments(Dimension dim, HashSet<int> excluded)
        {
            bool anyReset = false;
            if (dim.NumberOfSegments == 0)
            {
                if (!excluded.Contains(0) && SafeIsAdjustable(() => dim.IsTextPositionAdjustable()))
                {
                    dim.ResetTextPosition();
                    anyReset = true;
                }
            }
            else
            {
                for (int i = 0; i < dim.NumberOfSegments; i++)
                {
                    if (excluded.Contains(i)) continue;
                    var seg = dim.Segments.get_Item(i);
                    if (SafeIsAdjustable(() => seg.IsTextPositionAdjustable()))
                    {
                        seg.ResetTextPosition();
                        anyReset = true;
                    }
                }
            }
            return anyReset;
        }

        private static bool ApplyAutoStagger(
            Document doc,
            Dimension dim,
            View view,
            ViewCoordinateFrame frame,
            IReadOnlyList<DimensionTextAdjustmentSpec>? explicitAdjustments,
            bool resetBeforeStagger,
            Dictionary<long, DimensionTypeInfo>? typeCache = null)
        {
            var excluded = new HashSet<int>();
            if (explicitAdjustments != null)
            {
                foreach (var adj in explicitAdjustments)
                {
                    if (adj != null) excluded.Add(adj.SegmentIndex ?? 0);
                }
            }

            if (resetBeforeStagger && ResetNonExcludedSegments(dim, excluded))
            {
                doc.Regenerate();
            }

            var segInfos = ExtractSegmentsInfo(dim, view, frame, typeCache);
            var inputs = segInfos
                .Where(s => s.OriginUvMm != null)
                .Select(s => new StaggerSegmentInput
                {
                    SegmentIndex = s.Index,
                    OriginUvMm = s.OriginUvMm!,
                    ValueMm = s.ValueMm,
                    EstimatedTextWidthMm = s.EstimatedTextWidthMm,
                    TextHeightModelMm = s.TextHeightModelMm,
                    FitsInSegment = s.FitsInSegment,
                    IsTextAdjustable = s.IsTextAdjustable
                })
                .ToList();

            if (inputs.Count == 0)
            {
                return false;
            }

            var (dirU, dirV) = GetDimensionLineDirectionUv(dim, view);
            var unstaggeredBbox = GetBboxUvMm(dim, view, frame);
            double refH = inputs.Max(x => x.TextHeightModelMm);
            int preferredPerpSign = DimensionTextStaggerPlanner.ComputePreferredPerpSign(
                unstaggeredBbox, inputs[0].OriginUvMm, dirU, dirV, refH);

            var autoAdjustments = DimensionTextStaggerPlanner.ComputeAdjustments(
                inputs, dirU, dirV, fromOrigin: false, excludedSegmentIndices: excluded, preferredPerpSign: preferredPerpSign);

            if (autoAdjustments.Count == 0)
            {
                return false;
            }

            ApplyAdjustments(dim, view, frame, autoAdjustments);
            return true;
        }

        private static (double dirU, double dirV) GetDimensionLineDirectionUv(Dimension dim, View view)
        {
            try
            {
                if (dim.Curve is Line line)
                {
                    XYZ d = line.Direction;
                    return (d.DotProduct(view.RightDirection), d.DotProduct(view.UpDirection));
                }
            }
            catch
            {
                // Fallback to horizontal view direction
            }
            return (1.0, 0.0);
        }

        private static void ValidateAdjustmentsAndPreReset(
            Dimension dim,
            IReadOnlyList<DimensionTextAdjustmentSpec> adjustments,
            bool performReset,
            out bool anyPreReset)
        {
            bool isChain = dim.NumberOfSegments > 0;
            anyPreReset = false;

            foreach (var adj in adjustments)
            {
                if (adj == null) continue;

                if (!isChain)
                {
                    if (!adj.Reset && adj.FromOrigin && adj.OffsetUvMm != null && adj.PositionMm == null && adj.PositionUvMm == null)
                    {
                        if (!dim.IsTextPositionAdjustable())
                        {
                            throw new InvalidOperationException("Dimension text position is not adjustable for this segment/dimension.");
                        }
                        if (performReset)
                        {
                            dim.ResetTextPosition();
                            anyPreReset = true;
                        }
                    }
                }
                else
                {
                    int segIdx = adj.SegmentIndex ?? 0;
                    if (segIdx < 0 || segIdx >= dim.NumberOfSegments)
                    {
                        throw new InvalidOperationException(
                            $"segmentIndex {segIdx} is out of range for dimension {dim.Id.ToLongId()} (0..{dim.NumberOfSegments - 1}).");
                    }

                    if (!adj.Reset && adj.FromOrigin && adj.OffsetUvMm != null && adj.PositionMm == null && adj.PositionUvMm == null)
                    {
                        DimensionSegment seg = dim.Segments.get_Item(segIdx);
                        if (!seg.IsTextPositionAdjustable())
                        {
                            throw new InvalidOperationException("Dimension text position is not adjustable for this segment/dimension.");
                        }
                        if (performReset)
                        {
                            seg.ResetTextPosition();
                            anyPreReset = true;
                        }
                    }
                }
            }
        }

        private static void ApplyAdjustments(
            Dimension dim,
            View view,
            ViewCoordinateFrame frame,
            IReadOnlyList<DimensionTextAdjustmentSpec> adjustments,
            bool skipPreReset = false)
        {
            bool isChain = dim.NumberOfSegments > 0;

            // Pass 1: Validate bounds/adjustability and reset segments that use fromOrigin: true
            // so Revit recomputes each segment's resting TextPosition (preserving TEXT_DIST_FROM_LINE * Scale).
            ValidateAdjustmentsAndPreReset(dim, adjustments, performReset: !skipPreReset, out bool anyPreReset);

            if (anyPreReset)
            {
                dim.Document.Regenerate();
            }

            // Pass 2: Apply resets, absolute positions, relative offsets (from regenerated resting TextPosition), and text labels.
            foreach (var adj in adjustments)
            {
                if (adj == null) continue;

                if (!isChain)
                {
                    if (adj.Reset)
                    {
                        dim.ResetTextPosition();
                    }
                    else
                    {
                        XYZ? newPos = ComputeNewTextPosition(
                            () => dim.TextPosition,
                            () => dim.IsTextPositionAdjustable(),
                            adj, view, frame);
                        if (newPos != null)
                        {
                            dim.TextPosition = newPos;
                        }
                    }

                    ApplySegmentTextLabels(dim, adj);
                }
                else
                {
                    int segIdx = adj.SegmentIndex ?? 0;
                    DimensionSegment seg = dim.Segments.get_Item(segIdx);
                    if (adj.Reset)
                    {
                        seg.ResetTextPosition();
                    }
                    else
                    {
                        XYZ? newPos = ComputeNewTextPosition(
                            () => seg.TextPosition,
                            () => seg.IsTextPositionAdjustable(),
                            adj, view, frame);
                        if (newPos != null)
                        {
                            seg.TextPosition = newPos;
                        }
                    }

                    ApplySegmentTextLabels(seg, adj);
                }
            }
        }

        private static XYZ? ComputeNewTextPosition(
            Func<XYZ> getCurrentTextPos,
            Func<bool> isAdjustable,
            DimensionTextAdjustmentSpec adj,
            View view,
            ViewCoordinateFrame frame)
        {
            if (adj.OffsetUvMm == null && adj.PositionUvMm == null && adj.PositionMm == null)
            {
                return null;
            }

            if (!isAdjustable())
            {
                throw new InvalidOperationException("Dimension text position is not adjustable for this segment/dimension.");
            }

            if (adj.PositionMm != null)
            {
                var proj = frame.ProjectToViewPlaneMm(adj.PositionMm);
                return DimensionReferenceResolver.ToXyzFeet(proj);
            }

            if (adj.PositionUvMm != null)
            {
                var worldMm = frame.UvToWorldMm(adj.PositionUvMm);
                return DimensionReferenceResolver.ToXyzFeet(worldMm);
            }

            XYZ basePt = getCurrentTextPos();
            return basePt
                + RevitUnitConverter.MmToFeet(adj.OffsetUvMm!.Du) * view.RightDirection
                + RevitUnitConverter.MmToFeet(adj.OffsetUvMm!.Dv) * view.UpDirection;
        }

        private static void ApplyTextOverrides(Dimension dim, string? prefix, string? suffix, string? above, string? below)
        {
            if (prefix == null && suffix == null && above == null && below == null) return;

            if (dim.NumberOfSegments == 0)
            {
                if (prefix != null) dim.Prefix = prefix;
                if (suffix != null) dim.Suffix = suffix;
                if (above != null) dim.Above = above;
                if (below != null) dim.Below = below;
            }
            else
            {
                foreach (DimensionSegment seg in dim.Segments)
                {
                    if (prefix != null) seg.Prefix = prefix;
                    if (suffix != null) seg.Suffix = suffix;
                    if (above != null) seg.Above = above;
                    if (below != null) seg.Below = below;
                }
            }
        }

        private static void ApplySegmentTextLabels(Dimension dim, DimensionTextAdjustmentSpec adj)
        {
            if (adj.Prefix != null) dim.Prefix = adj.Prefix;
            if (adj.Suffix != null) dim.Suffix = adj.Suffix;
            if (adj.Above != null) dim.Above = adj.Above;
            if (adj.Below != null) dim.Below = adj.Below;
        }

        private static void ApplySegmentTextLabels(DimensionSegment seg, DimensionTextAdjustmentSpec adj)
        {
            if (adj.Prefix != null) seg.Prefix = adj.Prefix;
            if (adj.Suffix != null) seg.Suffix = adj.Suffix;
            if (adj.Above != null) seg.Above = adj.Above;
            if (adj.Below != null) seg.Below = adj.Below;
        }

        private static XYZ ResolveLineEndpoint(UvPointMm? uvMm, TransformPoint3D? worldMm, ViewCoordinateFrame frame)
        {
            if (uvMm != null)
            {
                return DimensionReferenceResolver.ToXyzFeet(frame.UvToWorldMm(uvMm));
            }
            if (worldMm != null)
            {
                return DimensionReferenceResolver.ToXyzFeet(frame.ProjectToViewPlaneMm(worldMm));
            }
            throw new InvalidOperationException("Missing line endpoint coordinates.");
        }

        private static DimensionType? ResolveDimensionType(
            Document doc,
            long? typeId,
            string? typeName,
            bool isSpot)
        {
            if (typeId.HasValue && typeId.Value > 0)
            {
                var dt = doc.GetElement(ElementIdExtensions.FromLongId(typeId.Value)) as DimensionType
                    ?? throw new InvalidOperationException($"DimensionType {typeId.Value} not found.");
                return dt;
            }

            if (!string.IsNullOrWhiteSpace(typeName))
            {
                string trimmed = typeName!.Trim();
                var candidates = new FilteredElementCollector(doc)
                    .OfClass(typeof(DimensionType))
                    .Cast<DimensionType>()
                    .Where(dt => isSpot
                        ? dt.StyleType == DimensionStyleType.SpotElevation
                        : (dt.StyleType == DimensionStyleType.Linear || dt.StyleType == DimensionStyleType.LinearFixed))
                    .ToList();

                var exact = candidates.FirstOrDefault(dt => string.Equals(dt.Name, trimmed, StringComparison.OrdinalIgnoreCase));
                if (exact != null) return exact;

                var partial = candidates.FirstOrDefault(dt => dt.Name.IndexOf(trimmed, StringComparison.OrdinalIgnoreCase) >= 0);
                if (partial != null) return partial;

                throw new InvalidOperationException($"DimensionType '{trimmed}' not found.");
            }

            return null;
        }

        private static DimensionTypeInfo BuildDimensionTypeInfo(DimensionType dt, int viewScale)
        {
            double textSizeFt = dt.get_Parameter(BuiltInParameter.TEXT_SIZE)?.AsDouble() ?? 0;
            double textSizePaperMm = textSizeFt > 0 ? Math.Round(RevitUnitConverter.FeetToMm(textSizeFt), 2) : 2.5;
            double widthScale = dt.get_Parameter(BuiltInParameter.TEXT_WIDTH_SCALE)?.AsDouble() ?? 1.0;
            string? fontName = dt.get_Parameter(BuiltInParameter.TEXT_FONT)?.AsString();

            return new DimensionTypeInfo
            {
                Id = dt.Id.ToLongId(),
                Name = dt.Name,
                StyleType = dt.StyleType.ToString(),
                TextSizePaperMm = textSizePaperMm,
                TextHeightModelMm = DimensionTextMetrics.ComputeTextHeightModelMm(textSizePaperMm, viewScale),
                TextWidthScale = Math.Round(widthScale, 3),
                FontName = fontName
            };
        }

        private static List<DimensionLabelBoxInput> CollectViewLabelBoxes(
            Document doc,
            View view,
            ViewCoordinateFrame frame,
            Dictionary<long, DimensionTypeInfo>? typeCache = null)
        {
            var boxes = new List<DimensionLabelBoxInput>();
            var dims = new FilteredElementCollector(doc, view.Id)
                .OfClass(typeof(Dimension))
                .Cast<Dimension>();

            foreach (var d in dims)
            {
                if (d is SpotDimension) continue;

                Line? curveLine = null;
                try { curveLine = d.Curve as Line; }
                catch { /* some non-linear/multi-planar dims may throw */ }

                if (curveLine == null) continue;

                XYZ dir = curveLine.Direction;
                double dirU = dir.DotProduct(view.RightDirection);
                double dirV = dir.DotProduct(view.UpDirection);
                long dimId = d.Id.ToLongId();

                var segs = ExtractSegmentsInfo(d, view, frame, typeCache);
                foreach (var seg in segs)
                {
                    var pos = seg.TextPositionUvMm ?? seg.OriginUvMm;
                    if (pos == null) continue;

                    boxes.Add(new DimensionLabelBoxInput
                    {
                        DimensionId = dimId,
                        SegmentIndex = seg.Index,
                        ValueString = seg.ValueString,
                        TextPositionUvMm = pos,
                        EstimatedTextWidthMm = seg.EstimatedTextWidthMm,
                        TextHeightModelMm = seg.TextHeightModelMm,
                        LineDirU = dirU,
                        LineDirV = dirV
                    });
                }
            }

            return boxes;
        }

        private static List<DimensionSegmentInfo> ExtractSegmentsInfo(
            Dimension dim,
            View view,
            ViewCoordinateFrame frame,
            Dictionary<long, DimensionTypeInfo>? typeCache = null)
        {
            DimensionTypeInfo dtInfo;
            if (dim.DimensionType != null)
            {
                long dtId = dim.DimensionType.Id.ToLongId();
                if (typeCache != null && typeCache.TryGetValue(dtId, out var cachedDt))
                {
                    dtInfo = cachedDt;
                }
                else
                {
                    dtInfo = BuildDimensionTypeInfo(dim.DimensionType, view.Scale);
                    if (typeCache != null)
                    {
                        typeCache[dtId] = dtInfo;
                    }
                }
            }
            else
            {
                dtInfo = new DimensionTypeInfo
                {
                    TextHeightModelMm = DimensionTextMetrics.ComputeTextHeightModelMm(2.5, view.Scale),
                    TextWidthScale = 1.0
                };
            }

            double staggerStep = DimensionTextMetrics.RecommendedStaggerStepMm(dtInfo.TextHeightModelMm);
            var list = new List<DimensionSegmentInfo>();

            if (dim.NumberOfSegments == 0)
            {
                double valMm = dim.Value.HasValue ? Math.Round(RevitUnitConverter.FeetToMm(dim.Value.Value), 2) : 0;
                string valStr = SafeGetValueString(dim) ?? $"{valMm:F0}";
                double estW = DimensionTextMetrics.EstimateTextWidthMm(valStr, dtInfo.TextHeightModelMm, dtInfo.TextWidthScale);

                list.Add(new DimensionSegmentInfo
                {
                    Index = 0,
                    ValueMm = valMm,
                    ValueString = valStr,
                    OriginUvMm = TryPointToUv(frame, () => dim.Origin),
                    TextPositionUvMm = TryPointToUv(frame, () => dim.TextPosition),
                    LeaderEndUvMm = TryPointToUv(frame, () => dim.LeaderEndPosition),
                    IsTextAdjustable = SafeIsAdjustable(() => dim.IsTextPositionAdjustable()),
                    EstimatedTextWidthMm = estW,
                    TextHeightModelMm = dtInfo.TextHeightModelMm,
                    FitsInSegment = DimensionTextMetrics.FitsInSegment(valMm, estW),
                    RecommendedStaggerStepMm = staggerStep
                });
            }
            else
            {
                int i = 0;
                foreach (DimensionSegment seg in dim.Segments)
                {
                    double valMm = seg.Value.HasValue ? Math.Round(RevitUnitConverter.FeetToMm(seg.Value.Value), 2) : 0;
                    string valStr = SafeGetSegmentValueString(seg) ?? $"{valMm:F0}";
                    double estW = DimensionTextMetrics.EstimateTextWidthMm(valStr, dtInfo.TextHeightModelMm, dtInfo.TextWidthScale);

                    list.Add(new DimensionSegmentInfo
                    {
                        Index = i++,
                        ValueMm = valMm,
                        ValueString = valStr,
                        OriginUvMm = TryPointToUv(frame, () => seg.Origin),
                        TextPositionUvMm = TryPointToUv(frame, () => seg.TextPosition),
                        LeaderEndUvMm = TryPointToUv(frame, () => seg.LeaderEndPosition),
                        IsTextAdjustable = SafeIsAdjustable(() => seg.IsTextPositionAdjustable()),
                        EstimatedTextWidthMm = estW,
                        TextHeightModelMm = dtInfo.TextHeightModelMm,
                        FitsInSegment = DimensionTextMetrics.FitsInSegment(valMm, estW),
                        RecommendedStaggerStepMm = staggerStep
                    });
                }
            }

            return list;
        }

        private static UvBoxMm? GetBboxUvMm(Element elem, View view, ViewCoordinateFrame frame)
        {
            try
            {
                var bb = elem.get_BoundingBox(view);
                if (bb == null) return null;
                return frame.WorldAabbToUvBoxMm(
                    DimensionReferenceResolver.ToPointMm(bb.Min),
                    DimensionReferenceResolver.ToPointMm(bb.Max));
            }
            catch
            {
                return null;
            }
        }

        private static UvPointMm? TryPointToUv(ViewCoordinateFrame frame, Func<XYZ> getter)
        {
            try
            {
                XYZ pt = getter();
                if (pt == null) return null;
                return frame.WorldToUvMm(DimensionReferenceResolver.ToPointMm(pt));
            }
            catch
            {
                return null;
            }
        }

        private static bool SafeIsAdjustable(Func<bool> getter)
        {
            try { return getter(); }
            catch { return false; }
        }

        private static string? SafeGetValueString(Dimension d)
        {
            try { return d.ValueString; }
            catch { return null; }
        }

        private static string? SafeGetSegmentValueString(DimensionSegment seg)
        {
            try { return seg.ValueString; }
            catch { return null; }
        }

        private static string FindWarningReason(List<WarningRecord>? warnings, long elementId)
        {
            if (warnings == null || warnings.Count == 0)
            {
                return string.Empty;
            }

            WarningRecord? match = warnings.FirstOrDefault(w =>
                w.ElementIds != null &&
                w.ElementIds.Contains(elementId) &&
                !string.IsNullOrWhiteSpace(w.Message));

            match ??= warnings.FirstOrDefault(w =>
                string.Equals(w.Severity, "Error", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(w.Message));

            return match != null ? " " + match.Message : string.Empty;
        }
    }
}
