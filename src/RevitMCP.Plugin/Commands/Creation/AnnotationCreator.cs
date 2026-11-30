using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Units;

namespace RevitMCP.Plugin.Commands.Creation
{
    /// <summary>
    /// Creates annotations (dimension chains, tags, text notes) in a view.
    /// Replaces hand-written <c>execute_csharp</c> loops for the most common annotation task:
    /// a dimension chain along an axis across a set of elements and/or grids.
    /// </summary>
    public static class AnnotationCreator
    {
        private const double DedupeToleranceFt = 1.0 / 304.8; // 1 mm

        private sealed class Witness
        {
            public Reference Reference { get; set; } = null!;
            public long ElementId { get; set; }
            public double SortKey { get; set; }
        }

        public static (long id, string summary) CreateDimensionChain(
            Document doc,
            View view,
            CreateAnnotationsRequest request,
            List<AnnotationFailure> failures)
        {
            EnsureAnnotatableView(view);

            XYZ viewDir = view.ViewDirection;
            XYZ axis = GetAxisVector(request.Axis);
            XYZ axisInView = axis - viewDir * axis.DotProduct(viewDir);
            if (axisInView.GetLength() < 1e-6)
            {
                throw new InvalidOperationException(
                    $"The '{request.Axis}' axis is perpendicular to the view plane; pick another axis or another view.");
            }

            axisInView = axisInView.Normalize();
            XYZ perpendicular = axisInView.CrossProduct(viewDir).Normalize();
            bool positiveSide = !string.Equals(request.Side, "min", StringComparison.OrdinalIgnoreCase);

            var witnesses = new List<Witness>();
            double perpMin = double.MaxValue;
            double perpMax = double.MinValue;
            bool hasElementExtents = false;

            foreach (long elementId in request.ElementIds ?? new List<long>())
            {
                Element element = doc.GetElement(ElementIdExtensions.FromLongId(elementId));
                if (element == null)
                {
                    failures.Add(new AnnotationFailure { ElementId = elementId, Reason = "Element not found in the document." });
                    continue;
                }

                var references = ResolveReferences(element, view, axisInView, request.ReferenceMode, out string? failureReason);
                if (references.Count == 0)
                {
                    failures.Add(new AnnotationFailure
                    {
                        ElementId = elementId,
                        Reason = failureReason ?? "No usable witness reference found for this element."
                    });
                    continue;
                }

                foreach (var entry in references)
                {
                    witnesses.Add(new Witness
                    {
                        Reference = entry.reference,
                        ElementId = elementId,
                        SortKey = entry.point.DotProduct(axisInView)
                    });
                }

                if (TryGetExtents(element, view, perpendicular, out double localMin, out double localMax))
                {
                    perpMin = Math.Min(perpMin, localMin);
                    perpMax = Math.Max(perpMax, localMax);
                    hasElementExtents = true;
                }
            }

            foreach (long gridId in CollectGridIds(doc, request))
            {
                Element gridElement = doc.GetElement(ElementIdExtensions.FromLongId(gridId));
                if (!(gridElement is Grid grid))
                {
                    failures.Add(new AnnotationFailure { ElementId = gridId, Reason = "Element is not a grid." });
                    continue;
                }

                double sortKey = GetGridSortKey(grid, view, axisInView, perpendicular, hasElementExtents ? (perpMin + perpMax) / 2 : 0);
                witnesses.Add(new Witness { Reference = new Reference(grid), ElementId = gridId, SortKey = sortKey });
            }

            if (witnesses.Count == 0)
            {
                throw new InvalidOperationException("No witness references were produced; nothing to dimension.");
            }

            witnesses = witnesses
                .OrderBy(w => w.SortKey)
                .Aggregate(new List<Witness>(), (list, next) =>
                {
                    if (list.Count == 0 || Math.Abs(next.SortKey - list[list.Count - 1].SortKey) > DedupeToleranceFt)
                    {
                        list.Add(next);
                    }

                    return list;
                });

            if (witnesses.Count < 2)
            {
                throw new InvalidOperationException(
                    "A dimension chain needs at least two distinct references. Widen the element list or enable includeGrids.");
            }

            if (!hasElementExtents)
            {
                perpMin = view.Origin.DotProduct(perpendicular);
                perpMax = perpMin;
            }

            double basePerp = positiveSide ? perpMax : perpMin;
            double linePerp = basePerp + (positiveSide ? 1 : -1) * RevitUnitConverter.MmToFeet(request.OffsetMm);

            double firstKey = witnesses[0].SortKey;
            double lastKey = witnesses[witnesses.Count - 1].SortKey;

            XYZ start = PointInViewPlane(view, axisInView, perpendicular, firstKey, linePerp);
            XYZ end = PointInViewPlane(view, axisInView, perpendicular, lastKey, linePerp);

            Line dimensionLine = Line.CreateBound(start, end);

            var referenceArray = new ReferenceArray();
            foreach (Witness witness in witnesses)
            {
                referenceArray.Append(witness.Reference);
            }

            Dimension dimension;
            try
            {
                dimension = doc.Create.NewDimension(view, dimensionLine, referenceArray);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "Revit rejected the dimension chain. Check that all references lie on the view plane and that " +
                    "referenceMode matches the elements (use 'face' for elements whose reference is not dimensionable). " +
                    "Details: " + ex.Message, ex);
            }

            if (request.DimensionTypeId.HasValue && request.DimensionTypeId.Value > 0)
            {
                ElementId typeId = ElementIdExtensions.FromLongId(request.DimensionTypeId.Value);
                Element? typeElement = doc.GetElement(typeId);
                if (typeElement is DimensionType)
                {
                    ElementId applied = dimension.ChangeTypeId(typeId);
                    if (applied == ElementId.InvalidElementId)
                    {
                        failures.Add(new AnnotationFailure
                        {
                            ElementId = request.DimensionTypeId.Value,
                            Reason = "Revit refused the requested dimension type; the view default was used."
                        });
                    }
                }
                else
                {
                    failures.Add(new AnnotationFailure
                    {
                        ElementId = request.DimensionTypeId.Value,
                        Reason = "Requested dimension type not found; the view default was used."
                    });
                }
            }

            long id = dimension.Id.ToLongId();
            string summary =
                $"Dimension chain along {request.Axis.ToLowerInvariant()} created with {witnesses.Count} references " +
                $"on '{view.Name}' (ID: {id}).";
            return (id, summary);
        }

        public static List<(long id, string summary)> CreateTags(
            Document doc,
            View view,
            CreateAnnotationsRequest request,
            List<AnnotationFailure> failures)
        {
            EnsureAnnotatableView(view);

            var created = new List<(long id, string summary)>();
            if (!(view is ViewPlan) && !(view is ViewSection) && !(view is ViewDrafting))
            {
                throw new InvalidOperationException($"Tags cannot be placed on view type '{view.ViewType}'.");
            }

            foreach (long elementId in request.ElementIds ?? new List<long>())
            {
                Element element = doc.GetElement(ElementIdExtensions.FromLongId(elementId));
                if (element == null)
                {
                    failures.Add(new AnnotationFailure { ElementId = elementId, Reason = "Element not found in the document." });
                    continue;
                }

                XYZ point = ResolveTagPoint(element, view, request.Position);
                try
                {
                    IndependentTag? tag = CreateTag(doc, view, element, point, request);
                    if (tag == null)
                    {
                        failures.Add(new AnnotationFailure
                        {
                            ElementId = elementId,
                            Reason = $"No tag type available for category '{element.Category?.Name ?? "unknown"}'."
                        });
                        continue;
                    }

                    long id = tag.Id.ToLongId();
                    created.Add((id, $"Tag for element {elementId} created (ID: {id})."));
                }
                catch (Exception ex)
                {
                    failures.Add(new AnnotationFailure
                    {
                        ElementId = elementId,
                        Reason = $"Revit rejected the tag: {ex.Message}"
                    });
                }
            }

            return created;
        }

        public static (long id, string summary) CreateTextNote(
            Document doc,
            View view,
            CreateAnnotationsRequest request)
        {
            EnsureAnnotatableView(view);

            if (request.Position == null)
            {
                throw new InvalidOperationException("text_note requires a position.");
            }

            XYZ point = new XYZ(
                RevitUnitConverter.MmToFeet(request.Position.X),
                RevitUnitConverter.MmToFeet(request.Position.Y),
                RevitUnitConverter.MmToFeet(request.Position.Z));
            point = ProjectIntoViewPlane(view, point);

            ElementId textTypeId = request.TextNoteTypeId.HasValue && request.TextNoteTypeId.Value > 0
                ? ElementIdExtensions.FromLongId(request.TextNoteTypeId.Value)
                : doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType);
            TextNote note = TextNote.Create(doc, view.Id, point, request.Text, textTypeId);

            long id = note.Id.ToLongId();
            return (id, $"Text note created on '{view.Name}' (ID: {id}).");
        }

        private static void EnsureAnnotatableView(View view)
        {
            if (view == null)
            {
                throw new InvalidOperationException("No view available for annotation.");
            }

            if (view.IsTemplate)
            {
                throw new InvalidOperationException($"View '{view.Name}' is a template; annotations cannot be created in it.");
            }

            if (!(view is ViewPlan) && !(view is ViewSection) && !(view is ViewDrafting))
            {
                throw new InvalidOperationException(
                    $"View '{view.Name}' of type '{view.ViewType}' does not accept annotations. " +
                    "Use a plan, section or drafting view.");
            }
        }

        private static XYZ GetAxisVector(string? axis)
        {
            return string.Equals(axis, "y", StringComparison.OrdinalIgnoreCase) ? XYZ.BasisY : XYZ.BasisX;
        }

        private static IEnumerable<long> CollectGridIds(Document doc, CreateAnnotationsRequest request)
        {
            var ids = new List<long>();
            if (request.GridIds != null)
            {
                ids.AddRange(request.GridIds.Where(id => id > 0));
            }

            if (request.IncludeGrids)
            {
                var allGrids = new FilteredElementCollector(doc)
                    .OfClass(typeof(Grid))
                    .ToElements()
                    .Select(g => g.Id.ToLongId());
                ids.AddRange(allGrids);
            }

            return ids.Distinct();
        }

        private static List<(Reference reference, XYZ point)> ResolveReferences(
            Element element,
            View view,
            XYZ axis,
            string? referenceMode,
            out string? failureReason)
        {
            failureReason = null;
            string mode = (referenceMode ?? AnnotationReferenceModes.Auto).Trim().ToLowerInvariant();
            var result = new List<(Reference, XYZ)>();

            if (mode == AnnotationReferenceModes.Element || mode == AnnotationReferenceModes.Auto)
            {
                try
                {
                    result.Add((new Reference(element), GetSortPoint(element, view)));
                    if (mode == AnnotationReferenceModes.Element)
                    {
                        return result;
                    }

                    if (result.Count > 0)
                    {
                        return result;
                    }
                }
                catch (Exception)
                {
                    if (mode == AnnotationReferenceModes.Element)
                    {
                        failureReason = "The element does not expose a dimensionable element reference.";
                        return result;
                    }
                }
            }

            bool wantBoth = mode == AnnotationReferenceModes.BothFaces;
            List<(Reference reference, XYZ point)> faces = FindPerpendicularFaces(element, view, axis, wantBoth);
            if (faces.Count == 0)
            {
                failureReason = "No planar face perpendicular to the dimension axis was found.";
                return result;
            }

            if (!wantBoth)
            {
                // Deterministic pick: the face furthest along the positive axis.
                var chosen = faces.OrderByDescending(f => f.point.DotProduct(axis)).First();
                return new List<(Reference, XYZ)> { chosen };
            }

            return faces.OrderBy(f => f.point.DotProduct(axis)).ToList();
        }

        private static List<(Reference reference, XYZ point)> FindPerpendicularFaces(
            Element element,
            View view,
            XYZ axis,
            bool both)
        {
            var found = new List<(Reference, XYZ)>();
            var options = new Options { ComputeReferences = true, View = view };
            GeometryElement? geometry = element.get_Geometry(options);
            if (geometry == null)
            {
                return found;
            }

            foreach (GeometryObject geometryObject in geometry)
            {
                if (!(geometryObject is Solid solid) || solid.Faces.Size == 0)
                {
                    continue;
                }

                foreach (Face face in solid.Faces)
                {
                    if (!(face is PlanarFace planarFace))
                    {
                        continue;
                    }

                    if (Math.Abs(planarFace.FaceNormal.DotProduct(axis)) < 0.9)
                    {
                        continue;
                    }

                    found.Add((planarFace.Reference, planarFace.Origin));
                }

                if (!both && found.Count > 0)
                {
                    break;
                }
            }

            return found;
        }

        private static XYZ GetSortPoint(Element element, View view)
        {
            if (element.Location is LocationPoint locationPoint)
            {
                return locationPoint.Point;
            }

            BoundingBoxXYZ? bbox = element.get_BoundingBox(view) ?? element.get_BoundingBox(null);
            if (bbox != null)
            {
                return (bbox.Min + bbox.Max) * 0.5;
            }

            return XYZ.Zero;
        }

        private static bool TryGetExtents(Element element, View view, XYZ perpendicular, out double min, out double max)
        {
            min = 0;
            max = 0;
            BoundingBoxXYZ? bbox = element.get_BoundingBox(view) ?? element.get_BoundingBox(null);
            if (bbox == null)
            {
                return false;
            }

            min = double.MaxValue;
            max = double.MinValue;
            for (int i = 0; i < 8; i++)
            {
                var corner = new XYZ(
                    (i & 1) == 0 ? bbox.Min.X : bbox.Max.X,
                    (i & 2) == 0 ? bbox.Min.Y : bbox.Max.Y,
                    (i & 4) == 0 ? bbox.Min.Z : bbox.Max.Z);
                double projection = corner.DotProduct(perpendicular);
                min = Math.Min(min, projection);
                max = Math.Max(max, projection);
            }

            return true;
        }

        private static double GetGridSortKey(Grid grid, View view, XYZ axis, XYZ perpendicular, double referencePerp)
        {
            Curve curve = grid.Curve;
            XYZ bandOrigin = view.Origin + perpendicular * (referencePerp - view.Origin.DotProduct(perpendicular));

            if (curve is Line line)
            {
                XYZ p1 = line.GetEndPoint(0);
                XYZ p2 = line.GetEndPoint(1);
                XYZ d1 = (p2 - p1).Normalize();
                XYZ d2 = perpendicular;
                XYZ w0 = p1 - bandOrigin;

                double b = d1.DotProduct(d2);
                double d = d1.DotProduct(w0);
                double e = d2.DotProduct(w0);
                double denom = 1.0 - b * b;

                if (Math.Abs(denom) > 1e-9)
                {
                    double t = (b * e - d) / denom;
                    XYZ intersection = p1 + d1 * t;
                    return intersection.DotProduct(axis);
                }
            }
            else if (curve != null)
            {
                double bestDistance = double.MaxValue;
                double bestKey = 0;
                const int samples = 64;
                for (int i = 0; i <= samples; i++)
                {
                    XYZ point = curve.Evaluate((double)i / samples, true);
                    double distance = Math.Abs(point.DotProduct(perpendicular) - referencePerp);
                    if (distance < bestDistance)
                    {
                        bestDistance = distance;
                        bestKey = point.DotProduct(axis);
                    }
                }

                return bestKey;
            }

            XYZ midpoint = curve.Evaluate(0.5, true);
            return midpoint.DotProduct(axis);
        }

        private static XYZ PointInViewPlane(View view, XYZ axis, XYZ perpendicular, double axisKey, double perpKey)
        {
            XYZ origin = view.Origin;
            return origin
                + axis * (axisKey - origin.DotProduct(axis))
                + perpendicular * (perpKey - origin.DotProduct(perpendicular));
        }

        private static XYZ ProjectIntoViewPlane(View view, XYZ point)
        {
            XYZ offset = point - view.Origin;
            double depth = offset.DotProduct(view.ViewDirection);
            return point - view.ViewDirection * depth;
        }

        private static XYZ ResolveTagPoint(Element element, View view, TransformPoint3D? requested)
        {
            if (requested != null)
            {
                return ProjectIntoViewPlane(view, new XYZ(
                    RevitUnitConverter.MmToFeet(requested.X),
                    RevitUnitConverter.MmToFeet(requested.Y),
                    RevitUnitConverter.MmToFeet(requested.Z)));
            }

            XYZ anchor = GetSortPoint(element, view);
            return ProjectIntoViewPlane(view, anchor);
        }

        private static IndependentTag? CreateTag(Document doc, View view, Element element, XYZ point, CreateAnnotationsRequest request)
        {
            if (element.Category == null)
            {
                return null;
            }

#if REVIT_2019 || REVIT_2020 || REVIT_2021
            IndependentTag tag = IndependentTag.Create(
                doc,
                view.Id,
                new Reference(element),
                request.AddLeader,
                TagMode.TM_ADDBY_CATEGORY,
                TagOrientation.Horizontal,
                point);

            if (request.TagTypeId.HasValue && request.TagTypeId.Value > 0 && tag != null)
            {
                ElementId requestedType = ElementIdExtensions.FromLongId(request.TagTypeId.Value);
                if (doc.GetElement(requestedType) is FamilySymbol)
                {
                    tag.ChangeTypeId(requestedType);
                }
            }

            return tag;
#else
            ElementId tagTypeId = ElementId.InvalidElementId;
            if (request.TagTypeId.HasValue && request.TagTypeId.Value > 0)
            {
                tagTypeId = ElementIdExtensions.FromLongId(request.TagTypeId.Value);
            }
            else
            {
                tagTypeId = FindTagTypeId(doc, element);
            }

            if (tagTypeId == ElementId.InvalidElementId)
            {
                return null;
            }

            return IndependentTag.Create(
                doc,
                tagTypeId,
                view.Id,
                new Reference(element),
                request.AddLeader,
                TagOrientation.Horizontal,
                point);
#endif
        }

#if !(REVIT_2019 || REVIT_2020 || REVIT_2021)
        private static ElementId FindTagTypeId(Document doc, Element element)
        {
            BuiltInCategory? tagCategory = MapTagCategory(element.Category?.Id);
            if (tagCategory == null)
            {
                return ElementId.InvalidElementId;
            }

            return new FilteredElementCollector(doc)
                .OfClass(typeof(FamilySymbol))
                .OfCategory(tagCategory.Value)
                .ToElements()
                .Select(e => e.Id)
                .FirstOrDefault() ?? ElementId.InvalidElementId;
        }

        private static BuiltInCategory? MapTagCategory(ElementId? categoryId)
        {
            if (categoryId == null)
            {
                return null;
            }

            switch (ToBuiltInCategory(categoryId))
            {
                case BuiltInCategory.OST_Walls: return BuiltInCategory.OST_WallTags;
                case BuiltInCategory.OST_StructuralColumns: return BuiltInCategory.OST_StructuralColumnTags;
                case BuiltInCategory.OST_StructuralFraming: return BuiltInCategory.OST_StructuralFramingTags;
                case BuiltInCategory.OST_Floors: return BuiltInCategory.OST_FloorTags;
                case BuiltInCategory.OST_Doors: return BuiltInCategory.OST_DoorTags;
                case BuiltInCategory.OST_Windows: return BuiltInCategory.OST_WindowTags;
                case BuiltInCategory.OST_Furniture: return BuiltInCategory.OST_FurnitureTags;
                case BuiltInCategory.OST_Casework: return BuiltInCategory.OST_CaseworkTags;
                case BuiltInCategory.OST_GenericModel: return BuiltInCategory.OST_GenericModelTags;
                default: return null;
            }
        }

        private static BuiltInCategory ToBuiltInCategory(ElementId id)
        {
#if REVIT_2022 || REVIT_2023
            return (BuiltInCategory)id.IntegerValue;
#else
            return (BuiltInCategory)(int)id.Value;
#endif
        }
#endif
    }
}
