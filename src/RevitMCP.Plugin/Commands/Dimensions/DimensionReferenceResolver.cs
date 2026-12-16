using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Dimensions;
using RevitMCP.Shared.Scripting;
using RevitMCP.Shared.Units;

namespace RevitMCP.Plugin.Commands.Dimensions
{
    public sealed class ResolvedWitness
    {
        public Reference Reference { get; set; } = null!;
        public string? Label { get; set; }
        public string Source { get; set; } = string.Empty;
        public long ElementId { get; set; }
        public long? LinkInstanceId { get; set; }
        public double AxisCoordFeet { get; set; }
        public double AxisCoordMm => Math.Round(RevitUnitConverter.FeetToMm(AxisCoordFeet), 2);
        public bool HasExactAxisCoord { get; set; } = true;
        public string StableRepresentation { get; set; } = string.Empty;
    }

    public sealed class ExtractedPlanarFace
    {
        public int Index { get; set; }
        public PlanarFace Face { get; set; } = null!;
        public Reference Reference { get; set; } = null!;
        public XYZ WorldOrigin { get; set; } = XYZ.Zero;
        public XYZ WorldNormal { get; set; } = XYZ.BasisZ;
        public Transform? LinkTransform { get; set; }
    }

    public sealed class ExtractedViewEdge
    {
        public int Index { get; set; }
        public Edge Edge { get; set; } = null!;
        public Reference Reference { get; set; } = null!;
        public XYZ WorldPoint { get; set; } = XYZ.Zero;
        public XYZ WorldDirection { get; set; } = XYZ.BasisZ;
        public Transform? LinkTransform { get; set; }
    }

    public static class DimensionReferenceResolver
    {
        public static void ValidateDimensionableView(View view)
        {
            if (view == null) throw new ArgumentNullException(nameof(view));

            switch (view.ViewType)
            {
                case ViewType.FloorPlan:
                case ViewType.CeilingPlan:
                case ViewType.EngineeringPlan:
                case ViewType.AreaPlan:
                case ViewType.Section:
                case ViewType.Elevation:
                case ViewType.Detail:
                case ViewType.DraftingView:
                case ViewType.Legend:
                    return;

                default:
                    throw new InvalidOperationException(
                        $"View [{view.Id.ToLongId()}] '{view.Name}' has unsupported ViewType '{view.ViewType}'. " +
                        "Supported view types: FloorPlan, CeilingPlan, EngineeringPlan, AreaPlan, Section, Elevation, Detail, DraftingView, Legend.");
            }
        }

        public static ViewCoordinateFrame BuildViewFrame(View view)
        {
            if (view == null) throw new ArgumentNullException(nameof(view));

            return new ViewCoordinateFrame(
                ToPointMm(view.Origin),
                ToUnitVector(view.RightDirection),
                ToUnitVector(view.UpDirection),
                ToUnitVector(view.ViewDirection));
        }

        public static UvBoxMm? TryGetViewCropUvMm(View view, ViewCoordinateFrame frame)
        {
            try
            {
                var crop = view.CropBox;
                if (crop == null) return null;

                var tf = crop.Transform ?? Transform.Identity;
                var min = crop.Min;
                var max = crop.Max;

                var worldCorners = new[]
                {
                    tf.OfPoint(new XYZ(min.X, min.Y, min.Z)),
                    tf.OfPoint(new XYZ(min.X, min.Y, max.Z)),
                    tf.OfPoint(new XYZ(min.X, max.Y, min.Z)),
                    tf.OfPoint(new XYZ(min.X, max.Y, max.Z)),
                    tf.OfPoint(new XYZ(max.X, min.Y, min.Z)),
                    tf.OfPoint(new XYZ(max.X, min.Y, max.Z)),
                    tf.OfPoint(new XYZ(max.X, max.Y, min.Z)),
                    tf.OfPoint(new XYZ(max.X, max.Y, max.Z))
                };

                return frame.WorldToUvBoxMm(worldCorners.Select(ToPointMm));
            }
            catch
            {
                return null;
            }
        }

        public static List<ResolvedWitness> ResolveWitnesses(
            Document hostDoc,
            View view,
            ViewCoordinateFrame frame,
            XYZ measureDir,
            IReadOnlyList<DimensionWitnessSpec> specs,
            bool sortWitnesses,
            double deduplicateToleranceMm)
        {
            if (specs == null || specs.Count == 0)
            {
                throw new InvalidOperationException("Witnesses list is empty. At least 2 witnesses are required.");
            }

            var resolved = new List<ResolvedWitness>();
            XYZ origin = view.Origin;

            foreach (var spec in specs)
            {
                if (spec == null) continue;
                string src = (spec.Source ?? "face").Trim().ToLowerInvariant();

                switch (src)
                {
                    case "grid":
                    {
                        var grid = hostDoc.GetElement(ElementIdExtensions.FromLongId(spec.ElementId)) as Grid
                            ?? throw new InvalidOperationException($"Grid element {spec.ElementId} not found.");
                        double axisCoord = GetGridAxisCoordFeet(grid, origin, measureDir);
                        var r = new Reference(grid);
                        resolved.Add(new ResolvedWitness
                        {
                            Reference = r,
                            Label = spec.Label ?? grid.Name,
                            Source = "grid",
                            ElementId = spec.ElementId,
                            AxisCoordFeet = axisCoord,
                            StableRepresentation = SafeStable(hostDoc, r)
                        });
                        break;
                    }

                    case "level":
                    {
                        var level = ResolveElement(hostDoc, spec.ElementId, spec.LinkInstanceId, out var targetDoc, out var linkInst, out var linkTf) as Level
                            ?? throw new InvalidOperationException($"Level element {spec.ElementId} not found.");
                        Reference rawRef = level.GetPlaneReference() ?? new Reference(level);
                        Reference hostRef = linkInst != null
                            ? NormalizeLinkReference(hostDoc, targetDoc, rawRef, linkInst)
                            : rawRef;
                        XYZ levelPt = linkTf != null
                            ? linkTf.OfPoint(new XYZ(0, 0, level.Elevation))
                            : new XYZ(origin.X, origin.Y, level.Elevation);
                        double axisCoord = (levelPt - origin).DotProduct(measureDir);
                        resolved.Add(new ResolvedWitness
                        {
                            Reference = hostRef,
                            Label = spec.Label ?? level.Name,
                            Source = "level",
                            ElementId = spec.ElementId,
                            LinkInstanceId = spec.LinkInstanceId,
                            AxisCoordFeet = axisCoord,
                            StableRepresentation = SafeStable(hostDoc, hostRef)
                        });
                        break;
                    }

                    case "reference_plane":
                    {
                        var rp = hostDoc.GetElement(ElementIdExtensions.FromLongId(spec.ElementId)) as ReferencePlane
                            ?? throw new InvalidOperationException($"ReferencePlane element {spec.ElementId} not found.");
                        if (rp.IsHidden(view))
                        {
                            throw new InvalidOperationException(
                                $"ReferencePlane {spec.ElementId} ('{rp.Name}') is hidden in view '{view.Name}' and cannot be used as a dimension witness. " +
                                "Unhide it before dimensioning, or use source='edge' on the target wall/element instead of a helper ReferencePlane.");
                        }

                        XYZ rpNormal = rp.Normal;
                        double normalDot = rpNormal != null && rpNormal.GetLength() > 1e-6
                            ? Math.Abs(rpNormal.Normalize().DotProduct(measureDir))
                            : 0.0;
                        if (normalDot < 0.98)
                        {
                            string normText = rpNormal != null
                                ? $"({rpNormal.X:F2}, {rpNormal.Y:F2}, {rpNormal.Z:F2})"
                                : "(null)";
                            throw new InvalidOperationException(
                                $"ReferencePlane {spec.ElementId} ('{rp.Name}') is not perpendicular to the measurement axis " +
                                $"(|Normal·measureDir| = {normalDot:F3}, Normal={normText}). " +
                                "On a floor plan, a vertical ReferencePlane must be created with cutVec = (0, 0, 1).");
                        }

                        var r = rp.GetReference()
                            ?? throw new InvalidOperationException($"ReferencePlane {spec.ElementId} returned null Reference.");
                        XYZ mid = 0.5 * (rp.BubbleEnd + rp.FreeEnd);
                        double axisCoord = (mid - origin).DotProduct(measureDir);
                        resolved.Add(new ResolvedWitness
                        {
                            Reference = r,
                            Label = spec.Label ?? rp.Name,
                            Source = "reference_plane",
                            ElementId = spec.ElementId,
                            AxisCoordFeet = axisCoord,
                            StableRepresentation = SafeStable(hostDoc, r)
                        });
                        break;
                    }

                    case "family_ref":
                    {
                        var fi = ResolveElement(hostDoc, spec.ElementId, spec.LinkInstanceId, out var targetDoc, out var linkInst, out var linkTf) as FamilyInstance
                            ?? throw new InvalidOperationException($"FamilyInstance {spec.ElementId} not found.");

                        if (string.IsNullOrWhiteSpace(spec.FamilyRefType) ||
                            !Enum.TryParse<FamilyInstanceReferenceType>(spec.FamilyRefType!.Trim(), true, out var refType))
                        {
                            throw new InvalidOperationException(
                                $"Invalid or missing familyRefType '{spec.FamilyRefType}'. " +
                                "Valid values: Left, Right, Front, Back, CenterLeftRight, CenterFrontBack, Top, Bottom, CenterElevation.");
                        }

                        var refs = fi.GetReferences(refType);
                        if (refs == null || refs.Count == 0)
                        {
                            throw new InvalidOperationException(
                                $"FamilyInstance {spec.ElementId} has no references of type '{refType}'.");
                        }

                        Reference rawRef = refs[0];
                        Reference hostRef = linkInst != null
                            ? NormalizeLinkReference(hostDoc, targetDoc, rawRef, linkInst)
                            : rawRef;

                        var (axisCoord, isExact) = EstimateFamilyRefAxisCoordFeet(fi, targetDoc, rawRef, refType, linkTf, origin, measureDir);
                        resolved.Add(new ResolvedWitness
                        {
                            Reference = hostRef,
                            Label = spec.Label ?? $"{fi.Name}:{refType}",
                            Source = "family_ref",
                            ElementId = spec.ElementId,
                            LinkInstanceId = spec.LinkInstanceId,
                            AxisCoordFeet = axisCoord,
                            HasExactAxisCoord = isExact,
                            StableRepresentation = SafeStable(hostDoc, hostRef)
                        });
                        break;
                    }

                    case "face":
                    {
                        var elem = ResolveElement(hostDoc, spec.ElementId, spec.LinkInstanceId, out var targetDoc, out var linkInst, out var linkTf);
                        var allFaces = ExtractPlanarFaces(hostDoc, targetDoc, elem, linkInst, linkTf, view);
                        var matching = allFaces
                            .Where(f => Math.Abs(Math.Abs(f.WorldNormal.DotProduct(measureDir)) - 1.0) < 0.02)
                            .Select(f => (face: f, coordFeet: (f.WorldOrigin - origin).DotProduct(measureDir)))
                            .OrderBy(x => x.coordFeet)
                            .ToList();

                        if (matching.Count == 0)
                        {
                            throw new InvalidOperationException(
                                $"Element {spec.ElementId} has no planar faces perpendicular to the measurement axis (total planar faces inspected: {allFaces.Count}). " +
                                "Tip: For miter-joined walls, use the outer side faces of perpendicular adjacent walls or source='edge' (side='min'/'max'/'both') to snap to vertical corner edges. " +
                                "For angled walls, use direction='aligned' with lineStartUvMm+lineEndUvMm or source='edge'.");
                        }

                        var picked = SelectFacesFromCandidates(spec, allFaces, matching, origin, measureDir, frame);
                        foreach (var item in picked)
                        {
                            resolved.Add(new ResolvedWitness
                            {
                                Reference = item.face.Reference,
                                Label = spec.Label,
                                Source = "face",
                                ElementId = spec.ElementId,
                                LinkInstanceId = spec.LinkInstanceId,
                                AxisCoordFeet = item.coordFeet,
                                StableRepresentation = SafeStable(hostDoc, item.face.Reference)
                            });
                        }
                        break;
                    }

                    case "edge":
                    {
                        var elem = ResolveElement(hostDoc, spec.ElementId, spec.LinkInstanceId, out var targetDoc, out var linkInst, out var linkTf);
                        var allEdges = ExtractViewPerpendicularEdges(hostDoc, targetDoc, elem, linkInst, linkTf, view);
                        var matching = allEdges
                            .Select(e => (edge: e, coordFeet: (e.WorldPoint - origin).DotProduct(measureDir)))
                            .OrderBy(x => x.coordFeet)
                            .ToList();

                        if (matching.Count == 0)
                        {
                            throw new InvalidOperationException(
                                $"Element {spec.ElementId} has no linear edges perpendicular to the view plane (suitable for source='edge').");
                        }

                        var picked = SelectEdgesFromCandidates(spec, matching, origin, measureDir, view.ViewDirection.Normalize());
                        foreach (var item in picked)
                        {
                            resolved.Add(new ResolvedWitness
                            {
                                Reference = item.edge.Reference,
                                Label = spec.Label,
                                Source = "edge",
                                ElementId = spec.ElementId,
                                LinkInstanceId = spec.LinkInstanceId,
                                AxisCoordFeet = item.coordFeet,
                                StableRepresentation = SafeStable(hostDoc, item.edge.Reference)
                            });
                        }
                        break;
                    }

                    default:
                        throw new InvalidOperationException($"Unsupported witness source '{spec.Source}'. Use 'grid', 'level', 'reference_plane', 'face', 'edge', or 'family_ref'.");
                }
            }

            if (sortWitnesses)
            {
                resolved = resolved.OrderBy(w => w.AxisCoordFeet).ToList();
            }

            // Deduplicate coincident planes along the measurement axis
            double dedupTolFeet = RevitUnitConverter.MmToFeet(Math.Max(0, deduplicateToleranceMm));
            if (resolved.Count > 1)
            {
                var unique = new List<ResolvedWitness>();
                foreach (var w in resolved)
                {
                    bool duplicate = unique.Any(u =>
                    {
                        if (!u.HasExactAxisCoord || !w.HasExactAxisCoord)
                        {
                            return !string.IsNullOrEmpty(w.StableRepresentation) &&
                                   string.Equals(u.StableRepresentation, w.StableRepresentation, StringComparison.Ordinal);
                        }
                        return dedupTolFeet > 0 && Math.Abs(u.AxisCoordFeet - w.AxisCoordFeet) <= dedupTolFeet;
                    });
                    if (!duplicate)
                    {
                        unique.Add(w);
                    }
                }
                resolved = unique;
            }

            if (resolved.Count < 2)
            {
                throw new InvalidOperationException(
                    $"Need at least 2 distinct witness planes along the measurement axis, but resolved only {resolved.Count} after deduplication. " +
                    "Tip: For a single wall whose ends are miter-joined with adjacent walls, dimension between the outer side faces of the two perpendicular adjacent walls, or use source='edge' with side='both'.");
            }

            return resolved;
        }

        public static (ExtractedPlanarFace face, XYZ snappedHostPoint, Transform? linkTransform) ResolveSpotTargetAndPoint(
            Document hostDoc,
            View view,
            ViewCoordinateFrame frame,
            long elementId,
            long? linkInstanceId,
            string side,
            TransformPoint3D? nearPointMm,
            UvPointMm? explicitOriginUvMm,
            TransformPoint3D? explicitOriginMm)
        {
            var elem = ResolveElement(hostDoc, elementId, linkInstanceId, out var targetDoc, out var linkInst, out var linkTf);
            var allFaces = ExtractPlanarFaces(hostDoc, targetDoc, elem, linkInst, linkTf, view);

            // Spot elevation on Section/Elevation targets horizontal faces (normal parallel to UpDirection).
            // On Plan views it targets faces normal to ViewDirection (Z-normal).
            XYZ targetNormalAxis = (view.ViewType == ViewType.Section || view.ViewType == ViewType.Elevation)
                ? view.UpDirection
                : view.ViewDirection;

            var candidates = allFaces
                .Where(f => Math.Abs(Math.Abs(f.WorldNormal.DotProduct(targetNormalAxis)) - 1.0) < 0.05)
                .ToList();

            if (candidates.Count == 0)
            {
                // Fallback to any face normal to global Z
                candidates = allFaces
                    .Where(f => Math.Abs(Math.Abs(f.WorldNormal.DotProduct(XYZ.BasisZ)) - 1.0) < 0.05)
                    .ToList();
            }

            if (candidates.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Element {elementId} has no suitable planar face for spot elevation (total planar faces: {allFaces.Count}).");
            }

            ExtractedPlanarFace chosen;
            if (nearPointMm != null)
            {
                XYZ nearHost = ToXyzFeet(nearPointMm);
                chosen = candidates
                    .OrderBy(f => Math.Abs((nearHost - f.WorldOrigin).DotProduct(f.WorldNormal)))
                    .ThenBy(f => f.WorldOrigin.DistanceTo(nearHost))
                    .First();
            }
            else
            {
                bool pickBottom = string.Equals(side, "bottom", StringComparison.OrdinalIgnoreCase);
                chosen = pickBottom
                    ? candidates.OrderBy(f => (f.WorldOrigin - view.Origin).DotProduct(targetNormalAxis)).First()
                    : candidates.OrderByDescending(f => (f.WorldOrigin - view.Origin).DotProduct(targetNormalAxis)).First();
            }

            XYZ? explicitHostPt = null;
            if (explicitOriginMm != null)
            {
                explicitHostPt = ToXyzFeet(explicitOriginMm);
            }
            else if (explicitOriginUvMm != null)
            {
                var wMm = frame.UvToWorldMm(explicitOriginUvMm);
                explicitHostPt = ToXyzFeet(wMm);
            }

            XYZ snappedHostPt = FindValidPointOnFace(chosen, explicitHostPt, view, frame, linkTf);
            return (chosen, snappedHostPt, linkTf);
        }

        public static List<ExtractedPlanarFace> ExtractPlanarFaces(
            Document hostDoc,
            Document targetDoc,
            Element elem,
            RevitLinkInstance? linkInst,
            Transform? linkTf,
            View view)
        {
            // Empirical Revit 2023 rule: ALWAYS prefer DetailLevel.Fine without Options.View!
            var fineOpt = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine };
            var faces = ExtractPlanarFacesWithOptions(hostDoc, targetDoc, elem, linkInst, linkTf, fineOpt, normalizeHostRefs: false);

            // Curtain walls hold their solid geometry in mullions and panels rather than the host Wall element.
            if (faces.Count == 0 && elem is Wall curtainWall && curtainWall.CurtainGrid != null)
            {
                Options? viewOpt = linkInst == null ? new Options { ComputeReferences = true, View = view } : null;
                foreach (Element subElem in CollectCurtainGridSubElements(targetDoc, curtainWall))
                {
                    var subFaces = ExtractPlanarFacesWithOptions(hostDoc, targetDoc, subElem, linkInst, linkTf, fineOpt, normalizeHostRefs: false);
                    if (subFaces.Count == 0 && viewOpt != null)
                    {
                        subFaces = ExtractPlanarFacesWithOptions(hostDoc, targetDoc, subElem, null, null, viewOpt, normalizeHostRefs: true);
                    }
                    faces.AddRange(subFaces);
                }

                for (int i = 0; i < faces.Count; i++)
                {
                    faces[i].Index = i;
                }

                if (faces.Count > 0)
                {
                    return faces;
                }
            }

            if (faces.Count > 0)
            {
                return faces;
            }

            // Fallback only for host elements when DetailLevel.Fine yields nothing
            if (linkInst == null)
            {
                var viewOpt = new Options { ComputeReferences = true, View = view };
                faces = ExtractPlanarFacesWithOptions(hostDoc, targetDoc, elem, null, null, viewOpt, normalizeHostRefs: true);
            }

            return faces;
        }

        private static List<Element> CollectCurtainGridSubElements(Document targetDoc, Wall curtainWall)
        {
            var grid = curtainWall.CurtainGrid;
            if (grid == null)
            {
                return new List<Element>();
            }

            var subIds = new List<ElementId>();
            var seen = new HashSet<long>();
            foreach (ElementId id in grid.GetMullionIds())
            {
                if (seen.Add(id.ToLongId())) subIds.Add(id);
            }
            foreach (ElementId id in grid.GetPanelIds())
            {
                if (seen.Add(id.ToLongId())) subIds.Add(id);
            }

            var elements = new List<Element>(subIds.Count);
            foreach (ElementId id in subIds)
            {
                Element? subElem = targetDoc.GetElement(id);
                if (subElem != null)
                {
                    elements.Add(subElem);
                }
            }
            return elements;
        }

        public static List<ExtractedViewEdge> ExtractViewPerpendicularEdges(
            Document hostDoc,
            Document targetDoc,
            Element elem,
            RevitLinkInstance? linkInst,
            Transform? linkTf,
            View view)
        {
            XYZ viewDir = view.ViewDirection.Normalize();
            var fineOpt = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine };
            var edges = ExtractViewPerpendicularEdgesWithOptions(hostDoc, targetDoc, elem, linkInst, linkTf, fineOpt, viewDir, normalizeHostRefs: false);

            if (edges.Count == 0 && elem is Wall curtainWall && curtainWall.CurtainGrid != null)
            {
                Options? viewOpt = linkInst == null ? new Options { ComputeReferences = true, View = view } : null;
                foreach (Element subElem in CollectCurtainGridSubElements(targetDoc, curtainWall))
                {
                    var subEdges = ExtractViewPerpendicularEdgesWithOptions(hostDoc, targetDoc, subElem, linkInst, linkTf, fineOpt, viewDir, normalizeHostRefs: false);
                    if (subEdges.Count == 0 && viewOpt != null)
                    {
                        subEdges = ExtractViewPerpendicularEdgesWithOptions(hostDoc, targetDoc, subElem, null, null, viewOpt, viewDir, normalizeHostRefs: true);
                    }
                    edges.AddRange(subEdges);
                }

                for (int i = 0; i < edges.Count; i++)
                {
                    edges[i].Index = i;
                }

                if (edges.Count > 0)
                {
                    return edges;
                }
            }

            if (edges.Count > 0)
            {
                return edges;
            }

            if (linkInst == null)
            {
                var viewOpt = new Options { ComputeReferences = true, View = view };
                edges = ExtractViewPerpendicularEdgesWithOptions(hostDoc, targetDoc, elem, null, null, viewOpt, viewDir, normalizeHostRefs: true);
            }

            return edges;
        }

        private static List<ExtractedViewEdge> ExtractViewPerpendicularEdgesWithOptions(
            Document hostDoc,
            Document targetDoc,
            Element elem,
            RevitLinkInstance? linkInst,
            Transform? linkTf,
            Options opt,
            XYZ viewDir,
            bool normalizeHostRefs)
        {
            var result = new List<ExtractedViewEdge>();
            GeometryElement? geom = elem.get_Geometry(opt);
            if (geom == null) return result;

            int idx = 0;

            void AddSolidEdges(Solid solid, Transform? extraTf)
            {
                if (solid == null || solid.Edges.Size == 0) return;
                foreach (Edge e in solid.Edges)
                {
                    if (e.Reference == null) continue;

                    Curve? curve = null;
                    try { curve = e.AsCurve(); } catch { }
                    if (curve is not Line line) continue;

                    XYZ localDir = extraTf != null ? extraTf.OfVector(line.Direction) : line.Direction;
                    XYZ worldDir = linkTf != null ? linkTf.OfVector(localDir) : localDir;
                    if (worldDir.GetLength() < 1e-6) continue;
                    worldDir = worldDir.Normalize();

                    if (Math.Abs(Math.Abs(worldDir.DotProduct(viewDir)) - 1.0) >= 0.02)
                    {
                        continue;
                    }

                    XYZ localMid = 0.5 * (line.GetEndPoint(0) + line.GetEndPoint(1));
                    XYZ extraMid = extraTf != null ? extraTf.OfPoint(localMid) : localMid;
                    XYZ worldMid = linkTf != null ? linkTf.OfPoint(extraMid) : extraMid;

                    Reference r = e.Reference;
                    if (linkInst != null)
                    {
                        r = NormalizeLinkReference(hostDoc, targetDoc, r, linkInst);
                    }
                    else if (normalizeHostRefs)
                    {
                        string st = SafeStable(hostDoc, r);
                        if (!string.IsNullOrEmpty(st))
                        {
                            try { r = Reference.ParseFromStableRepresentation(hostDoc, st); } catch { }
                        }
                    }

                    result.Add(new ExtractedViewEdge
                    {
                        Index = idx++,
                        Edge = e,
                        Reference = r,
                        WorldPoint = worldMid,
                        WorldDirection = worldDir,
                        LinkTransform = linkTf
                    });
                }
            }

            foreach (GeometryObject obj in geom)
            {
                if (obj is Solid solid)
                {
                    AddSolidEdges(solid, null);
                }
                else if (obj is GeometryInstance gi)
                {
                    int before = result.Count;
                    var instGeom = gi.GetInstanceGeometry();
                    if (instGeom != null)
                    {
                        foreach (GeometryObject iObj in instGeom)
                        {
                            if (iObj is Solid iSolid) AddSolidEdges(iSolid, null);
                        }
                    }

                    if (result.Count == before)
                    {
                        var symGeom = gi.GetSymbolGeometry();
                        if (symGeom != null)
                        {
                            foreach (GeometryObject sObj in symGeom)
                            {
                                if (sObj is Solid sSolid) AddSolidEdges(sSolid, gi.Transform);
                            }
                        }
                    }
                }
            }

            return result;
        }

        private static List<ExtractedPlanarFace> ExtractPlanarFacesWithOptions(
            Document hostDoc,
            Document targetDoc,
            Element elem,
            RevitLinkInstance? linkInst,
            Transform? linkTf,
            Options opt,
            bool normalizeHostRefs)
        {
            var result = new List<ExtractedPlanarFace>();
            GeometryElement? geom = elem.get_Geometry(opt);
            if (geom == null) return result;

            int idx = 0;

            void AddSolidFaces(Solid solid, Transform? extraTf)
            {
                if (solid == null || solid.Faces.Size == 0) return;
                foreach (Face f in solid.Faces)
                {
                    if (f is PlanarFace pf && pf.Reference != null)
                    {
                        XYZ localOrig = extraTf != null ? extraTf.OfPoint(pf.Origin) : pf.Origin;
                        XYZ localNorm = extraTf != null ? extraTf.OfVector(pf.FaceNormal) : pf.FaceNormal;

                        XYZ worldOrig = linkTf != null ? linkTf.OfPoint(localOrig) : localOrig;
                        XYZ worldNorm = (linkTf != null ? linkTf.OfVector(localNorm) : localNorm).Normalize();

                        Reference r = pf.Reference;
                        if (linkInst != null)
                        {
                            r = NormalizeLinkReference(hostDoc, targetDoc, r, linkInst);
                        }
                        else if (normalizeHostRefs)
                        {
                            string st = SafeStable(hostDoc, r);
                            if (!string.IsNullOrEmpty(st))
                            {
                                try { r = Reference.ParseFromStableRepresentation(hostDoc, st); } catch { }
                            }
                        }

                        result.Add(new ExtractedPlanarFace
                        {
                            Index = idx++,
                            Face = pf,
                            Reference = r,
                            WorldOrigin = worldOrig,
                            WorldNormal = worldNorm,
                            LinkTransform = linkTf
                        });
                    }
                }
            }

            foreach (GeometryObject obj in geom)
            {
                if (obj is Solid solid)
                {
                    AddSolidFaces(solid, null);
                }
                else if (obj is GeometryInstance gi)
                {
                    int before = result.Count;
                    var instGeom = gi.GetInstanceGeometry();
                    if (instGeom != null)
                    {
                        foreach (GeometryObject iObj in instGeom)
                        {
                            if (iObj is Solid iSolid) AddSolidFaces(iSolid, null);
                        }
                    }

                    // Fallback to symbol geometry if instance geometry contained no planar faces
                    if (result.Count == before)
                    {
                        var symGeom = gi.GetSymbolGeometry();
                        if (symGeom != null)
                        {
                            foreach (GeometryObject sObj in symGeom)
                            {
                                if (sObj is Solid sSolid) AddSolidFaces(sSolid, gi.Transform);
                            }
                        }
                    }
                }
            }

            return result;
        }

        private static List<(ExtractedPlanarFace face, double coordFeet)> SelectFacesFromCandidates(
            DimensionWitnessSpec spec,
            List<ExtractedPlanarFace> allFaces,
            List<(ExtractedPlanarFace face, double coordFeet)> matching,
            XYZ origin,
            XYZ measureDir,
            ViewCoordinateFrame frame)
        {
            if (spec.FaceIndex.HasValue)
            {
                var byIdx = allFaces.FirstOrDefault(f => f.Index == spec.FaceIndex.Value)
                    ?? throw new InvalidOperationException(
                        $"FaceIndex {spec.FaceIndex.Value} out of range for element {spec.ElementId} (0..{Math.Max(0, allFaces.Count - 1)}).");

                if (Math.Abs(Math.Abs(byIdx.WorldNormal.DotProduct(measureDir)) - 1.0) >= 0.05)
                {
                    throw new InvalidOperationException(
                        $"FaceIndex {spec.FaceIndex.Value} on element {spec.ElementId} is not perpendicular to the measurement axis.");
                }

                double coord = (byIdx.WorldOrigin - origin).DotProduct(measureDir);
                return new List<(ExtractedPlanarFace, double)> { (byIdx, coord) };
            }

            if (!string.IsNullOrWhiteSpace(spec.Side))
            {
                string side = spec.Side!.Trim().ToLowerInvariant();
                if (side == "min")
                {
                    return new List<(ExtractedPlanarFace, double)> { matching.First() };
                }
                if (side == "max")
                {
                    return new List<(ExtractedPlanarFace, double)> { matching.Last() };
                }
                if (side == "both")
                {
                    var first = matching.First();
                    var last = matching.Last();
                    if (Math.Abs(last.coordFeet - first.coordFeet) < RevitUnitConverter.MmToFeet(0.5))
                    {
                        return new List<(ExtractedPlanarFace, double)> { first };
                    }
                    return new List<(ExtractedPlanarFace, double)> { first, last };
                }
                throw new InvalidOperationException($"Unsupported face side '{spec.Side}'. Use 'min', 'max', or 'both'.");
            }

            if (spec.NearUvMm.HasValue || spec.NearPointMm != null)
            {
                double targetCoordFeet;
                if (spec.NearPointMm != null)
                {
                    XYZ nearPt = ToXyzFeet(spec.NearPointMm);
                    targetCoordFeet = (nearPt - origin).DotProduct(measureDir);
                }
                else
                {
                    // NearUvMm is measured along the measurement axis relative to view.Origin (same as U or V)
                    targetCoordFeet = RevitUnitConverter.MmToFeet(spec.NearUvMm!.Value);
                }

                var best = matching.OrderBy(m => Math.Abs(m.coordFeet - targetCoordFeet)).First();
                double diffMm = RevitUnitConverter.FeetToMm(Math.Abs(best.coordFeet - targetCoordFeet));
                double tolMm = spec.ToleranceMm > 0 ? spec.ToleranceMm : 60.0;
                if (diffMm > tolMm)
                {
                    string available = string.Join(", ", matching.Select(m => $"{RevitUnitConverter.FeetToMm(m.coordFeet):F1}"));
                    throw new InvalidOperationException(
                        $"No face found on element {spec.ElementId} within {tolMm:F1} mm of {RevitUnitConverter.FeetToMm(targetCoordFeet):F1} mm. " +
                        $"Nearest face is at {RevitUnitConverter.FeetToMm(best.coordFeet):F1} mm (delta {diffMm:F1} mm). Available axis positions (mm): [{available}].");
                }

                return new List<(ExtractedPlanarFace, double)> { best };
            }

            string positions = string.Join(", ", matching.Select(m => $"{RevitUnitConverter.FeetToMm(m.coordFeet):F1}"));
            throw new InvalidOperationException(
                $"Witness for element {spec.ElementId} with source='face' must specify 'side' ('min'|'max'|'both'), 'nearUvMm', 'nearPointMm', or 'faceIndex'. " +
                $"Available face positions along axis (mm): [{positions}].");
        }

        private static List<(ExtractedViewEdge edge, double coordFeet)> SelectEdgesFromCandidates(
            DimensionWitnessSpec spec,
            List<(ExtractedViewEdge edge, double coordFeet)> matching,
            XYZ origin,
            XYZ measureDir,
            XYZ viewDir)
        {
            if (!string.IsNullOrWhiteSpace(spec.Side))
            {
                string side = spec.Side!.Trim().ToLowerInvariant();
                if (side == "min")
                {
                    return new List<(ExtractedViewEdge, double)> { matching.First() };
                }
                if (side == "max")
                {
                    return new List<(ExtractedViewEdge, double)> { matching.Last() };
                }
                if (side == "both")
                {
                    var first = matching.First();
                    var last = matching.Last();
                    if (Math.Abs(last.coordFeet - first.coordFeet) < RevitUnitConverter.MmToFeet(0.5))
                    {
                        return new List<(ExtractedViewEdge, double)> { first };
                    }
                    return new List<(ExtractedViewEdge, double)> { first, last };
                }
                throw new InvalidOperationException($"Unsupported edge side '{spec.Side}'. Use 'min', 'max', or 'both'.");
            }

            if (spec.NearPointMm != null)
            {
                XYZ nearPt = ToXyzFeet(spec.NearPointMm);
                double DistanceInViewPlane(XYZ worldPoint)
                {
                    XYZ delta = worldPoint - nearPt;
                    XYZ planarDelta = delta - delta.DotProduct(viewDir) * viewDir;
                    return planarDelta.GetLength();
                }

                var best = matching.OrderBy(m => DistanceInViewPlane(m.edge.WorldPoint)).First();
                double diffMm = RevitUnitConverter.FeetToMm(DistanceInViewPlane(best.edge.WorldPoint));
                double tolMm = spec.ToleranceMm > 0 ? spec.ToleranceMm : 60.0;
                if (diffMm > tolMm)
                {
                    string available = string.Join(", ", matching.Select(m => $"{RevitUnitConverter.FeetToMm(m.coordFeet):F1}"));
                    throw new InvalidOperationException(
                        $"No edge found on element {spec.ElementId} within {tolMm:F1} mm of nearPointMm in view plane. " +
                        $"Nearest edge is {diffMm:F1} mm away (axis coord {RevitUnitConverter.FeetToMm(best.coordFeet):F1} mm). Available axis positions (mm): [{available}].");
                }

                return new List<(ExtractedViewEdge, double)> { best };
            }

            if (spec.NearUvMm.HasValue)
            {
                double targetCoordFeet = RevitUnitConverter.MmToFeet(spec.NearUvMm.Value);
                var best = matching.OrderBy(m => Math.Abs(m.coordFeet - targetCoordFeet)).First();
                double diffMm = RevitUnitConverter.FeetToMm(Math.Abs(best.coordFeet - targetCoordFeet));
                double tolMm = spec.ToleranceMm > 0 ? spec.ToleranceMm : 60.0;
                if (diffMm > tolMm)
                {
                    string available = string.Join(", ", matching.Select(m => $"{RevitUnitConverter.FeetToMm(m.coordFeet):F1}"));
                    throw new InvalidOperationException(
                        $"No edge found on element {spec.ElementId} within {tolMm:F1} mm of {RevitUnitConverter.FeetToMm(targetCoordFeet):F1} mm. " +
                        $"Nearest edge is at {RevitUnitConverter.FeetToMm(best.coordFeet):F1} mm (delta {diffMm:F1} mm). Available axis positions (mm): [{available}].");
                }

                return new List<(ExtractedViewEdge, double)> { best };
            }

            string availablePositions = string.Join(", ", matching.Select(m => $"{RevitUnitConverter.FeetToMm(m.coordFeet):F1}"));
            throw new InvalidOperationException(
                $"Witness for element {spec.ElementId} with source='edge' must specify 'side' ('min'|'max'|'both'), 'nearUvMm', or 'nearPointMm'. " +
                $"Available edge positions along axis (mm): [{availablePositions}].");
        }

        private static XYZ FindValidPointOnFace(
            ExtractedPlanarFace faceInfo,
            XYZ? explicitHostPt,
            View view,
            ViewCoordinateFrame frame,
            Transform? linkTf)
        {
            Transform invLink = linkTf != null ? linkTf.Inverse : Transform.Identity;
            double tolFeet = RevitUnitConverter.MmToFeet(1.0);

            XYZ? TrySnap(XYZ candidateHost)
            {
                XYZ localPt = linkTf != null ? invLink.OfPoint(candidateHost) : candidateHost;
                // On section views, project onto the face plane along the face normal so depth matches the face polygon
                XYZ onPlaneLocal = localPt - (localPt - faceInfo.Face.Origin).DotProduct(faceInfo.Face.FaceNormal) * faceInfo.Face.FaceNormal;
                IntersectionResult? proj = faceInfo.Face.Project(onPlaneLocal);
                if (proj != null && proj.Distance <= tolFeet)
                {
                    XYZ worldSnapped = linkTf != null ? linkTf.OfPoint(proj.XYZPoint) : proj.XYZPoint;
                    // For Section/Elevation views, ensure the point is also projected onto the view plane if depth matches,
                    // keeping exact face elevation/plane coordinates.
                    if (view.ViewType == ViewType.Section || view.ViewType == ViewType.Elevation)
                    {
                        // Verify whether the view plane actually passes through the face polygon at this UV
                        XYZ viewProjectedHost = ToXyzFeet(frame.ProjectToViewPlaneMm(ToPointMm(worldSnapped)));
                        XYZ viewProjLocal = linkTf != null ? invLink.OfPoint(viewProjectedHost) : viewProjectedHost;
                        IntersectionResult? vpProj = faceInfo.Face.Project(viewProjLocal);
                        if (vpProj != null && vpProj.Distance <= tolFeet)
                        {
                            return linkTf != null ? linkTf.OfPoint(vpProj.XYZPoint) : vpProj.XYZPoint;
                        }
                    }
                    return worldSnapped;
                }
                return null;
            }

            if (explicitHostPt != null)
            {
                XYZ? snapped = TrySnap(explicitHostPt);
                if (snapped != null) return snapped;

                var uv = frame.WorldToUvMm(ToPointMm(explicitHostPt));
                var faceBox = EstimateFaceUvBounds(faceInfo, frame, linkTf);
                throw new InvalidOperationException(
                    $"Requested spot elevation point UV=({uv.U:F1}, {uv.V:F1}) mm does not lie on the target face polygon. " +
                    (faceBox != null ? $"Face UV bounds (mm): U=[{faceBox.MinU:F1}..{faceBox.MaxU:F1}], V=[{faceBox.MinV:F1}..{faceBox.MaxV:F1}]." : string.Empty));
            }

            // Auto-pick a safe interior point on the face
            var edgeLoops = faceInfo.Face.GetEdgesAsCurveLoops();
            var sampleLocalPts = new List<XYZ>();
            if (edgeLoops != null && edgeLoops.Count > 0)
            {
                var outerPts = new List<XYZ>();
                foreach (Curve c in edgeLoops[0])
                {
                    outerPts.Add(c.GetEndPoint(0));
                    outerPts.Add(c.Evaluate(0.5, true));
                }

                if (outerPts.Count > 0)
                {
                    XYZ centroid = new XYZ(
                        outerPts.Average(p => p.X),
                        outerPts.Average(p => p.Y),
                        outerPts.Average(p => p.Z));
                    sampleLocalPts.Add(centroid);
                    // Also add points slightly inset from edge midpoints
                    foreach (var p in outerPts)
                    {
                        sampleLocalPts.Add(p + 0.1 * (centroid - p));
                        sampleLocalPts.Add(p);
                    }
                }
            }
            sampleLocalPts.Add(faceInfo.Face.Origin);

            foreach (var lp in sampleLocalPts)
            {
                XYZ hp = linkTf != null ? linkTf.OfPoint(lp) : lp;
                XYZ? snapped = TrySnap(hp);
                if (snapped != null) return snapped;
            }

            throw new InvalidOperationException("Failed to locate a valid interior point on the target planar face for SpotElevation.");
        }

        private static UvBoxMm? EstimateFaceUvBounds(ExtractedPlanarFace faceInfo, ViewCoordinateFrame frame, Transform? linkTf)
        {
            try
            {
                var loops = faceInfo.Face.GetEdgesAsCurveLoops();
                if (loops == null || loops.Count == 0) return null;

                var pts = new List<TransformPoint3D>();
                foreach (Curve c in loops[0])
                {
                    foreach (XYZ p in c.Tessellate())
                    {
                        XYZ wp = linkTf != null ? linkTf.OfPoint(p) : p;
                        pts.Add(ToPointMm(wp));
                    }
                }
                return frame.WorldToUvBoxMm(pts);
            }
            catch
            {
                return null;
            }
        }

        private static Element ResolveElement(
            Document hostDoc,
            long elementId,
            long? linkInstanceId,
            out Document targetDoc,
            out RevitLinkInstance? linkInst,
            out Transform? linkTf)
        {
            if (linkInstanceId.HasValue && linkInstanceId.Value > 0)
            {
                linkInst = hostDoc.GetElement(ElementIdExtensions.FromLongId(linkInstanceId.Value)) as RevitLinkInstance
                    ?? throw new InvalidOperationException($"RevitLinkInstance {linkInstanceId.Value} not found in host document.");
                targetDoc = linkInst.GetLinkDocument()
                    ?? throw new InvalidOperationException($"RevitLinkInstance {linkInstanceId.Value} ('{linkInst.Name}') is not loaded.");
                linkTf = linkInst.GetTotalTransform();
            }
            else
            {
                linkInst = null;
                targetDoc = hostDoc;
                linkTf = null;
            }

            Element elem = targetDoc.GetElement(ElementIdExtensions.FromLongId(elementId))
                ?? throw new InvalidOperationException(
                    linkInst != null
                        ? $"Element {elementId} not found in linked document '{targetDoc.Title}' (linkInstanceId={linkInstanceId})."
                        : $"Element {elementId} not found in host document.");
            return elem;
        }

        private static Reference NormalizeLinkReference(
            Document hostDoc,
            Document linkDoc,
            Reference rawInLinkDoc,
            RevitLinkInstance linkInst)
        {
            Reference linkRef = rawInLinkDoc.CreateLinkReference(linkInst);
            string rawStable = SafeStable(hostDoc, linkRef);
            string normalized = LinkReferenceNormalizer.NormalizeStableRepresentation(rawStable);
            if (!string.IsNullOrEmpty(normalized) && !string.Equals(normalized, rawStable, StringComparison.Ordinal))
            {
                try
                {
                    return Reference.ParseFromStableRepresentation(hostDoc, normalized);
                }
                catch
                {
                    // Fallback to raw linkRef if ParseFromStableRepresentation rejects in future Revit versions
                }
            }
            return linkRef;
        }

        private static double GetGridAxisCoordFeet(Grid grid, XYZ viewOrigin, XYZ measureDir)
        {
            Curve? curve = grid.Curve;
            if (curve == null) return 0;
            XYZ p = curve.GetEndPoint(0);
            return (p - viewOrigin).DotProduct(measureDir);
        }

        private static (double coordFeet, bool isExact) EstimateFamilyRefAxisCoordFeet(
            FamilyInstance fi,
            Document targetDoc,
            Reference rawRef,
            FamilyInstanceReferenceType refType,
            Transform? linkTf,
            XYZ viewOrigin,
            XYZ measureDir)
        {
            // Try matching stable representation against Fine geometry faces (top-level, instance, and symbol)
            string targetStable = SafeStable(targetDoc, rawRef);
            if (!string.IsNullOrEmpty(targetStable))
            {
                var opt = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine };
                var ge = fi.get_Geometry(opt);
                if (ge != null)
                {
                    (double coord, bool found) ScanGeometry(GeometryElement elemGeom, Transform? extraTf)
                    {
                        foreach (GeometryObject obj in elemGeom)
                        {
                            if (obj is Solid s && s.Faces.Size > 0)
                            {
                                foreach (Face f in s.Faces)
                                {
                                    if (f is PlanarFace pf && pf.Reference != null &&
                                        string.Equals(SafeStable(targetDoc, pf.Reference), targetStable, StringComparison.Ordinal))
                                    {
                                        XYZ lo = extraTf != null ? extraTf.OfPoint(pf.Origin) : pf.Origin;
                                        XYZ wo = linkTf != null ? linkTf.OfPoint(lo) : lo;
                                        return ((wo - viewOrigin).DotProduct(measureDir), true);
                                    }
                                }
                            }
                            else if (obj is GeometryInstance gi)
                            {
                                var instGeom = gi.GetInstanceGeometry();
                                if (instGeom != null)
                                {
                                    var rInst = ScanGeometry(instGeom, null);
                                    if (rInst.found) return rInst;
                                }

                                var symGeom = gi.GetSymbolGeometry();
                                if (symGeom != null)
                                {
                                    var rSym = ScanGeometry(symGeom, gi.Transform);
                                    if (rSym.found) return rSym;
                                }
                            }
                        }
                        return (0, false);
                    }

                    var matched = ScanGeometry(ge, null);
                    if (matched.found) return (matched.coord, true);
                }
            }

            // Fallback: project bounding box corners along measureDir using family transform orientation
            var bb = fi.get_BoundingBox(null);
            if (bb != null)
            {
                var corners = new[]
                {
                    new XYZ(bb.Min.X, bb.Min.Y, bb.Min.Z),
                    new XYZ(bb.Min.X, bb.Min.Y, bb.Max.Z),
                    new XYZ(bb.Min.X, bb.Max.Y, bb.Min.Z),
                    new XYZ(bb.Min.X, bb.Max.Y, bb.Max.Z),
                    new XYZ(bb.Max.X, bb.Min.Y, bb.Min.Z),
                    new XYZ(bb.Max.X, bb.Min.Y, bb.Max.Z),
                    new XYZ(bb.Max.X, bb.Max.Y, bb.Min.Z),
                    new XYZ(bb.Max.X, bb.Max.Y, bb.Max.Z)
                };

                double minProj = double.MaxValue;
                double maxProj = double.MinValue;
                foreach (var c in corners)
                {
                    XYZ wp = linkTf != null ? linkTf.OfPoint(c) : c;
                    double p = (wp - viewOrigin).DotProduct(measureDir);
                    if (p < minProj) minProj = p;
                    if (p > maxProj) maxProj = p;
                }
                double midProj = 0.5 * (minProj + maxProj);

                Transform famTf = fi.GetTransform();
                Transform worldTf = linkTf != null ? linkTf.Multiply(famTf) : famTf;

                XYZ? localDir = refType switch
                {
                    FamilyInstanceReferenceType.Left => -worldTf.BasisX,
                    FamilyInstanceReferenceType.Right => worldTf.BasisX,
                    FamilyInstanceReferenceType.Front => -worldTf.BasisY,
                    FamilyInstanceReferenceType.Back => worldTf.BasisY,
                    FamilyInstanceReferenceType.Bottom => -worldTf.BasisZ,
                    FamilyInstanceReferenceType.Top => worldTf.BasisZ,
                    _ => null
                };

                if (localDir != null)
                {
                    double align = localDir.Normalize().DotProduct(measureDir);
                    if (align < -0.5) return (minProj, false);
                    if (align > 0.5) return (maxProj, false);
                }

                return (midProj, false);
            }

            if (fi.Location is LocationPoint lp && lp.Point != null)
            {
                XYZ wp = linkTf != null ? linkTf.OfPoint(lp.Point) : lp.Point;
                return ((wp - viewOrigin).DotProduct(measureDir), false);
            }

            return (0, false);
        }

        public static string SafeStable(Document doc, Reference r)
        {
            try { return r.ConvertToStableRepresentation(doc); }
            catch { return string.Empty; }
        }

        public static TransformPoint3D ToPointMm(XYZ p)
            => new TransformPoint3D(
                RevitUnitConverter.FeetToMm(p.X),
                RevitUnitConverter.FeetToMm(p.Y),
                RevitUnitConverter.FeetToMm(p.Z));

        public static TransformPoint3D ToUnitVector(XYZ v)
            => new TransformPoint3D(v.X, v.Y, v.Z);

        public static XYZ ToXyzFeet(TransformPoint3D pMm)
            => new XYZ(
                RevitUnitConverter.MmToFeet(pMm.X),
                RevitUnitConverter.MmToFeet(pMm.Y),
                RevitUnitConverter.MmToFeet(pMm.Z));
    }
}
