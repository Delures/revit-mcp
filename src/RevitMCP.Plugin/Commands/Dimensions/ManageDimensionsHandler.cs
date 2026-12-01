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
        {
            if (app == null) throw new ArgumentNullException(nameof(app));
            if (request == null) throw new ArgumentNullException(nameof(request));

            string action = (request.Action ?? "inspect").Trim().ToLowerInvariant();
            var result = new ManageDimensionsResult { Action = action };

            var doc = app.ActiveUIDocument?.Document;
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

                using (var tx = new Transaction(doc, txName))
                {
                    var failOpt = tx.GetFailureHandlingOptions();
                    failOpt.SetFailuresPreprocessor(new SmartFailuresPreprocessor(scriptContext));
                    tx.SetFailureHandlingOptions(failOpt);
                    tx.Start();

                    switch (action)
                    {
                        case "create_linear":
                            ExecuteCreateLinear(doc, targetView, request, result);
                            break;

                        case "create_spot_elevation":
                            ExecuteCreateSpotElevation(doc, targetView, request, result);
                            break;

                        case "adjust_text":
                            ExecuteAdjustText(doc, targetView, request, result);
                            break;

                        default:
                            tx.RollBack();
                            result.Success = false;
                            result.ErrorMessage = $"Unknown manage_dimensions action '{action}'. Supported: inspect, create_linear, create_spot_elevation, adjust_text.";
                            return result;
                    }

                    tx.Commit();
                }

                result.Warnings = scriptContext.GetWarnings().ToList();
                result.Success = true;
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

            if (request.IncludeDimensionTypes)
            {
                result.DimensionTypes = new FilteredElementCollector(doc)
                    .OfClass(typeof(DimensionType))
                    .Cast<DimensionType>()
                    .Where(dt => dt.StyleType == DimensionStyleType.Linear ||
                                 dt.StyleType == DimensionStyleType.LinearFixed ||
                                 dt.StyleType == DimensionStyleType.SpotElevation)
                    .OrderBy(dt => dt.StyleType.ToString())
                    .ThenBy(dt => dt.Name)
                    .Select(dt => BuildDimensionTypeInfo(dt, view.Scale))
                    .ToList();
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
                    Segments = d is SpotDimension ? new List<DimensionSegmentInfo>() : ExtractSegmentsInfo(d, view, frame)
                }).ToList();
            }

            result.Success = true;
            return result;
        }

        private static void ExecuteCreateLinear(
            Document doc,
            View view,
            ManageDimensionsRequest request,
            ManageDimensionsResult result)
        {
            if (request.Witnesses == null || request.Witnesses.Count == 0)
            {
                throw new InvalidOperationException("'witnesses' array is required for create_linear.");
            }

            var frame = DimensionReferenceResolver.BuildViewFrame(view);
            string dirStr = (request.Direction ?? "horizontal").Trim().ToLowerInvariant();
            bool hasExplicitLine = (request.LineStartUvMm != null && request.LineEndUvMm != null) ||
                                   (request.LineStartMm != null && request.LineEndMm != null);

            XYZ measureDir;
            if (hasExplicitLine)
            {
                XYZ pStart = ResolveLineEndpoint(request.LineStartUvMm, request.LineStartMm, frame);
                XYZ pEnd = ResolveLineEndpoint(request.LineEndUvMm, request.LineEndMm, frame);
                XYZ diff = pEnd - pStart;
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
                request.Witnesses, request.SortWitnesses, request.DeduplicateToleranceMm);

            Line dimLine;
            if (hasExplicitLine)
            {
                XYZ pStart = ResolveLineEndpoint(request.LineStartUvMm, request.LineStartMm, frame);
                XYZ pEnd = ResolveLineEndpoint(request.LineEndUvMm, request.LineEndMm, frame);
                dimLine = Line.CreateBound(pStart, pEnd);
            }
            else
            {
                if (!request.LineOffsetMm.HasValue)
                {
                    throw new InvalidOperationException(
                        "'lineOffsetMm' is required unless explicit 'lineStartUvMm'+'lineEndUvMm' or 'lineStartMm'+'lineEndMm' are provided.");
                }

                double offsetFeet = RevitUnitConverter.MmToFeet(request.LineOffsetMm.Value);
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
            var defaultBend = isSectionOrElev ? new UvOffsetMm(450, 0) : new UvOffsetMm(400, 400);
            var defaultEnd = isSectionOrElev ? new UvOffsetMm(1050, 0) : new UvOffsetMm(1000, 400);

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
            result.ShoulderUvMm = TryPointToUv(frame, () => spot.LeaderShoulderPosition);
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

        private static bool ApplyAutoStagger(
            Document doc,
            Dimension dim,
            View view,
            ViewCoordinateFrame frame,
            IReadOnlyList<DimensionTextAdjustmentSpec>? explicitAdjustments,
            bool resetBeforeStagger)
        {
            var excluded = new HashSet<int>();
            if (explicitAdjustments != null)
            {
                foreach (var adj in explicitAdjustments)
                {
                    if (adj != null) excluded.Add(adj.SegmentIndex ?? 0);
                }
            }

            if (resetBeforeStagger)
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

                if (anyReset)
                {
                    doc.Regenerate();
                }
            }

            var segInfos = ExtractSegmentsInfo(dim, view, frame);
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

        private static void ApplyAdjustments(
            Dimension dim,
            View view,
            ViewCoordinateFrame frame,
            IReadOnlyList<DimensionTextAdjustmentSpec> adjustments)
        {
            bool isChain = dim.NumberOfSegments > 0;
            bool anyPreReset = false;

            // Pass 1: Validate bounds/adjustability and reset segments that use fromOrigin: true
            // so Revit recomputes each segment's resting TextPosition (preserving TEXT_DIST_FROM_LINE * Scale).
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
                        dim.ResetTextPosition();
                        anyPreReset = true;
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
                        seg.ResetTextPosition();
                        anyPreReset = true;
                    }
                }
            }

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

        private static List<DimensionSegmentInfo> ExtractSegmentsInfo(Dimension dim, View view, ViewCoordinateFrame frame)
        {
            var dtInfo = dim.DimensionType != null
                ? BuildDimensionTypeInfo(dim.DimensionType, view.Scale)
                : new DimensionTypeInfo { TextHeightModelMm = DimensionTextMetrics.ComputeTextHeightModelMm(2.5, view.Scale), TextWidthScale = 1.0 };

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
    }
}
