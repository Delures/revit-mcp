using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Commands.Dimensions;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Dimensions;

namespace RevitMCP.Plugin.Commands
{
    /// <summary>
    /// Crop-window export shared by the image and DXF exporters: a temporary view
    /// duplicate gets the crop box, the export runs against the duplicate, and the
    /// transaction group is rolled back so the document and undo stack stay untouched.
    /// </summary>
    internal static class ViewCropExporter
    {
        /// <summary>Returns null when the view supports crop export; otherwise a user-facing error.</summary>
        public static string? ValidateCropSupport(View view)
        {
            if (view is ViewSheet)
            {
                return "Crop export is not supported on sheets. Export a placed view (viewId/viewName) with a crop window instead.";
            }

            if (view is View3D view3D && view3D.IsPerspective)
            {
                return "Crop export is not supported on perspective 3D views. Use an orthographic 3D view.";
            }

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
                case ViewType.ThreeD:
                    return null;
                default:
                    return $"Crop export does not support view type '{view.ViewType}'. Supported: plans, sections, elevations, details, drafting views, legends, orthographic 3D.";
            }
        }

        /// <summary>
        /// Union of the elements' bounding boxes projected into the view UV frame (mm),
        /// expanded by margin on every side. Throws InvalidOperationException with a
        /// user-facing message when an element is missing or nothing can be framed.
        /// </summary>
        public static UvBoxMm ComputeElementsCropWindow(
            Document doc,
            View view,
            ViewCoordinateFrame frame,
            List<long> elementIds,
            double marginMm)
        {
            UvBoxMm? union = null;
            foreach (long id in elementIds)
            {
                var elem = doc.GetElement(ElementIdExtensions.FromLongId(id));
                if (elem == null)
                {
                    throw new InvalidOperationException($"Element {id} not found.");
                }

                BoundingBoxXYZ? bb = elem.get_BoundingBox(view) ?? elem.get_BoundingBox(null);
                if (bb == null) continue;

                var uv = frame.WorldAabbToUvBoxMm(
                    DimensionReferenceResolver.ToPointMm(bb.Min),
                    DimensionReferenceResolver.ToPointMm(bb.Max));
                if (uv == null) continue;

                union = union == null
                    ? uv
                    : new UvBoxMm
                    {
                        MinU = Math.Min(union.MinU, uv.MinU),
                        MinV = Math.Min(union.MinV, uv.MinV),
                        MaxU = Math.Max(union.MaxU, uv.MaxU),
                        MaxV = Math.Max(union.MaxV, uv.MaxV)
                    };
            }

            if (union == null)
            {
                throw new InvalidOperationException("None of the specified elements has a bounding box in this view; nothing to frame.");
            }

            double margin = Math.Max(0, marginMm);
            return new UvBoxMm
            {
                MinU = Math.Round(union.MinU - margin, 2),
                MinV = Math.Round(union.MinV - margin, 2),
                MaxU = Math.Round(union.MaxU + margin, 2),
                MaxV = Math.Round(union.MaxV + margin, 2)
            };
        }

        /// <summary>
        /// Duplicates the view inside a transaction group, applies the crop window to the
        /// duplicate, runs <paramref name="export"/> against it, then rolls the group back.
        /// </summary>
        public static void ExportCropped(
            Document doc,
            View sourceView,
            ViewCoordinateFrame frame,
            UvBoxMm window,
            Action<View> export)
        {
            // Window corners in world feet, lying in the view plane.
            var worldCorners = new[]
            {
                DimensionReferenceResolver.ToXyzFeet(frame.UvToWorldMm(window.MinU, window.MinV)),
                DimensionReferenceResolver.ToXyzFeet(frame.UvToWorldMm(window.MaxU, window.MinV)),
                DimensionReferenceResolver.ToXyzFeet(frame.UvToWorldMm(window.MinU, window.MaxV)),
                DimensionReferenceResolver.ToXyzFeet(frame.UvToWorldMm(window.MaxU, window.MaxV))
            };

            if (doc.IsModifiable)
            {
                throw new InvalidOperationException(
                    "Cropped export opens a temporary TransactionGroup and cannot run inside an open Transaction. " +
                    "Call export_view_image/export_view_dxf outside WithTransaction and omit execute_csharp transactionName.");
            }

            using (var tg = new TransactionGroup(doc, "MCP crop export"))
            {
                tg.Start();
                try
                {
                    View duplicate;
                    using (var t = new Transaction(doc, "MCP temporary crop view"))
                    {
                        t.Start();

                        ElementId duplicateId;
                        try
                        {
                            // WithDetailing keeps view-specific annotations (dimensions, tags, text).
                            duplicateId = sourceView.Duplicate(ViewDuplicateOption.WithDetailing);
                        }
                        catch (Autodesk.Revit.Exceptions.ApplicationException)
                        {
                            duplicateId = sourceView.Duplicate(ViewDuplicateOption.Duplicate);
                        }

                        duplicate = (View)doc.GetElement(duplicateId);
                        duplicate.CropBoxActive = true;
                        duplicate.CropBoxVisible = false;

                        var bb = duplicate.CropBox;
                        Transform inverse = (bb.Transform ?? Transform.Identity).Inverse;

                        double minX = double.MaxValue, minY = double.MaxValue;
                        double maxX = double.MinValue, maxY = double.MinValue;
                        foreach (var corner in worldCorners)
                        {
                            XYZ local = inverse.OfPoint(corner);
                            if (local.X < minX) minX = local.X;
                            if (local.Y < minY) minY = local.Y;
                            if (local.X > maxX) maxX = local.X;
                            if (local.Y > maxY) maxY = local.Y;
                        }

                        // Keep the original depth range (section far clip / 3D section box depth).
                        bb.Min = new XYZ(minX, minY, bb.Min.Z);
                        bb.Max = new XYZ(maxX, maxY, bb.Max.Z);
                        duplicate.CropBox = bb;

                        t.Commit();
                    }

                    export(duplicate);
                }
                finally
                {
                    tg.RollBack();
                }
            }
        }
    }
}
