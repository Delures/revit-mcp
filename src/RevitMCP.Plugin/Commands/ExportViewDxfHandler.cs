using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Plugin.Commands.Dimensions;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Dimensions;

namespace RevitMCP.Plugin.Commands
{
    public class ExportViewDxfHandler
    {
        public ExportViewDxfResult Execute(UIApplication app, ExportViewDxfRequest request)
            => Execute(app, request, null);

        public ExportViewDxfResult Execute(UIApplication app, ExportViewDxfRequest request, Document? docOverride)
        {
            var result = new ExportViewDxfResult();

            var doc = docOverride ?? app.ActiveUIDocument?.Document;
            if (doc == null)
            {
                result.Success = false;
                result.ErrorMessage = "No active document open.";
                return result;
            }

            View? targetView = null;
            if (request.ViewId.HasValue)
            {
                targetView = doc.GetElement(ElementIdExtensions.FromLongId(request.ViewId.Value)) as View;
                if (targetView == null)
                {
                    result.Success = false;
                    result.ErrorMessage = $"View with ID {request.ViewId.Value} not found.";
                    return result;
                }
            }
            else if (!string.IsNullOrEmpty(request.ViewName))
            {
                targetView = new FilteredElementCollector(doc)
                    .OfClass(typeof(View))
                    .Cast<View>()
                    .FirstOrDefault(v => !v.IsTemplate && string.Equals(v.Name, request.ViewName, StringComparison.OrdinalIgnoreCase));

                if (targetView == null)
                {
                    result.Success = false;
                    result.ErrorMessage = $"View with name '{request.ViewName}' not found.";
                    return result;
                }
            }
            else
            {
                targetView = doc.ActiveView;
                if (targetView == null)
                {
                    result.Success = false;
                    result.ErrorMessage = "No active view found.";
                    return result;
                }
            }

            if (targetView.IsTemplate)
            {
                result.Success = false;
                result.ErrorMessage = $"View '{targetView.Name}' is a view template and cannot be exported to DXF.";
                return result;
            }

            if (!targetView.CanBePrinted)
            {
                result.Success = false;
                result.ErrorMessage = $"View '{targetView.Name}' cannot be printed, so it cannot be exported to DXF. Only printable views are exportable.";
                return result;
            }

            result.ViewId = targetView.Id.ToLongId();
            result.ViewName = targetView.Name;

            bool wantsCrop = request.CropUvMm != null ||
                             (request.CropElementIds != null && request.CropElementIds.Count > 0);
            UvBoxMm? cropWindow = null;
            ViewCoordinateFrame? frame = null;

            if (wantsCrop)
            {
                if (request.CropUvMm != null && request.CropElementIds != null && request.CropElementIds.Count > 0)
                {
                    result.Success = false;
                    result.ErrorMessage = "Specify either cropUvMm or cropElementIds, not both.";
                    return result;
                }

                string? cropError = ViewCropExporter.ValidateCropSupport(targetView);
                if (cropError != null)
                {
                    result.Success = false;
                    result.ErrorMessage = cropError;
                    return result;
                }

                frame = DimensionReferenceResolver.BuildViewFrame(targetView);

                if (request.CropUvMm != null)
                {
                    cropWindow = request.CropUvMm;
                }
                else
                {
                    try
                    {
                        cropWindow = ViewCropExporter.ComputeElementsCropWindow(doc, targetView, frame, request.CropElementIds!, request.CropMarginMm);
                    }
                    catch (Exception ex)
                    {
                        result.Success = false;
                        result.ErrorMessage = ex.Message;
                        return result;
                    }
                }

                if (cropWindow!.MaxU - cropWindow.MinU < 1.0 || cropWindow.MaxV - cropWindow.MinV < 1.0)
                {
                    result.Success = false;
                    result.ErrorMessage = $"Crop window is degenerate (U=[{cropWindow.MinU:F1}..{cropWindow.MaxU:F1}], V=[{cropWindow.MinV:F1}..{cropWindow.MaxV:F1}] mm); both sides must be at least 1 mm.";
                    return result;
                }
            }

            var tempDir = Path.Combine(Path.GetTempPath(), "RevitMCP_Dxf_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            try
            {
                var dxfOpt = new DXFExportOptions
                {
                    TargetUnit = ExportUnit.Millimeter
                };

                if (wantsCrop)
                {
                    ViewCropExporter.ExportCropped(doc, targetView, frame!, cropWindow!, duplicate =>
                    {
                        doc.Export(tempDir, "view_export", new List<ElementId> { duplicate.Id }, dxfOpt);
                    });
                    result.Cropped = true;
                    result.CropUvMm = cropWindow;
                }
                else
                {
                    doc.Export(tempDir, "view_export", new List<ElementId> { targetView.Id }, dxfOpt);
                }

                var dxfFile = Directory.GetFiles(tempDir, "*.dxf", SearchOption.AllDirectories).FirstOrDefault();
                if (dxfFile == null)
                {
                    result.Success = false;
                    result.ErrorMessage = "Revit finished Export but no DXF file was produced.";
                    return result;
                }

                string destPath;
                if (!string.IsNullOrEmpty(request.OutputFilePath))
                {
                    destPath = request.OutputFilePath!;
                    var destDir = Path.GetDirectoryName(destPath);
                    if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
                    {
                        Directory.CreateDirectory(destDir);
                    }
                }
                else
                {
                    var defaultDir = RevitMCP.Shared.McpStorageContext.DxfExportsDirectory;
                    Directory.CreateDirectory(defaultDir);
                    string safeName = string.Concat(targetView.Name.Split(Path.GetInvalidFileNameChars()));
                    if (string.IsNullOrWhiteSpace(safeName)) safeName = "view";
                    destPath = Path.Combine(defaultDir, $"{targetView.Id.ToLongId()}_{safeName}.dxf");
                }

                File.Copy(dxfFile, destPath, true);
                result.SavedPath = Path.GetFullPath(destPath);
                result.FileSizeBytes = new FileInfo(destPath).Length;

                // Revit writes DXF in world/project coordinates (origin at the internal origin point)
                // projected onto the view plane. Report where DXF (0,0) sits in the view UV frame so
                // callers can map DXF points back: U = X + DxfOriginUvMm.U, V = Y + DxfOriginUvMm.V.
                double originU = targetView.Origin.DotProduct(targetView.RightDirection) * 304.8;
                double originV = targetView.Origin.DotProduct(targetView.UpDirection) * 304.8;
                result.DxfOriginUvMm = new UvPointMm(-originU, -originV);

                // Parse Revit's native "REVIT" XDATA into a sidecar element map (DXF entity -> ElementId).
                // Best-effort: a map failure must not fail the (already valid) DXF export.
                try
                {
                    var elementMap = DxfElementMapReader.Build(destPath, result.ViewId, result.ViewName, result.DxfOriginUvMm);
                    result.ElementMapPath = DxfElementMapReader.WriteSidecar(destPath, elementMap);
                    result.EntityCount = elementMap.EntityCount;
                    result.ElementCount = elementMap.ElementCount;
                }
                catch
                {
                    // Leave ElementMapPath null; the DXF itself is still exported and usable.
                }

                result.Success = true;
                return result;
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorMessage = $"Failed to export view DXF: {ex.Message}";
                return result;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(tempDir))
                    {
                        Directory.Delete(tempDir, true);
                    }
                }
                catch { }
            }
        }
    }
}
