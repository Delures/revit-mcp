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
    public class ExportViewImageHandler
    {
        public ExportViewImageResult Execute(UIApplication app, ExportViewImageRequest request)
            => Execute(app, request, null);

        public ExportViewImageResult Execute(UIApplication app, ExportViewImageRequest request, Document? docOverride)
        {
            var result = new ExportViewImageResult
            {
                Format = string.Equals(request.Format, "jpeg", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(request.Format, "jpg", StringComparison.OrdinalIgnoreCase) ? "jpeg" : "png",
                MimeType = string.Equals(request.Format, "jpeg", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(request.Format, "jpg", StringComparison.OrdinalIgnoreCase) ? "image/jpeg" : "image/png"
            };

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
                result.ErrorMessage = $"View '{targetView.Name}' is a view template and cannot be exported to an image.";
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

            var tempDir = Path.Combine(Path.GetTempPath(), "RevitMCP_View_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var filePathPrefix = Path.Combine(tempDir, "view_export");

            try
            {
                bool isJpeg = result.Format == "jpeg";
                var imgOpt = new ImageExportOptions
                {
                    ExportRange = ExportRange.SetOfViews,
                    FilePath = filePathPrefix,
                    FitDirection = FitDirectionType.Horizontal,
                    HLRandWFViewsFileType = isJpeg ? ImageFileType.JPEGLossless : ImageFileType.PNG,
                    ShadowViewsFileType = isJpeg ? ImageFileType.JPEGLossless : ImageFileType.PNG,
                    ImageResolution = ImageResolution.DPI_150,
                    PixelSize = request.PixelSize > 0 ? request.PixelSize : 1024,
                    ZoomType = ZoomFitType.FitToPage
                };

                if (wantsCrop)
                {
                    ViewCropExporter.ExportCropped(doc, targetView, frame!, cropWindow!, duplicate =>
                    {
                        imgOpt.SetViewsAndSheets(new List<ElementId> { duplicate.Id });
                        doc.ExportImage(imgOpt);
                    });
                    result.Cropped = true;
                    result.CropUvMm = cropWindow;
                }
                else
                {
                    imgOpt.SetViewsAndSheets(new List<ElementId> { targetView.Id });
                    doc.ExportImage(imgOpt);
                }

                var generatedFiles = Directory.GetFiles(tempDir);
                if (generatedFiles.Length == 0)
                {
                    result.Success = false;
                    result.ErrorMessage = "Revit finished ExportImage but no image file was produced.";
                    return result;
                }

                var imageFile = generatedFiles[0];
                byte[] bytes = File.ReadAllBytes(imageFile);
                result.FileSizeBytes = bytes.Length;

                if (result.Format == "png" && bytes.Length >= 24)
                {
                    // Big endian width and height in PNG header: offsets 16..19 and 20..23
                    result.Width = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
                    result.Height = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
                }

                if (!string.IsNullOrEmpty(request.OutputFilePath))
                {
                    var destDir = Path.GetDirectoryName(request.OutputFilePath);
                    if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
                    {
                        Directory.CreateDirectory(destDir);
                    }
                    File.Copy(imageFile, request.OutputFilePath, true);
                    result.SavedPath = Path.GetFullPath(request.OutputFilePath!);
                }
                else if (request.SaveToDisk)
                {
                    var defaultDir = RevitMCP.Shared.McpStorageContext.ImageExportsDirectory;
                    Directory.CreateDirectory(defaultDir);
                    string safeName = string.Concat(targetView.Name.Split(Path.GetInvalidFileNameChars()));
                    if (string.IsNullOrWhiteSpace(safeName)) safeName = "view";
                    string ext = result.Format == "jpeg" ? "jpg" : "png";
                    string destPath = Path.Combine(defaultDir, $"{targetView.Id.ToLongId()}_{safeName}.{ext}");
                    File.Copy(imageFile, destPath, true);
                    result.SavedPath = Path.GetFullPath(destPath);
                }

                if (request.ReturnBase64)
                {
                    result.Base64Data = Convert.ToBase64String(bytes);
                }

                result.Success = true;
                return result;
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorMessage = $"Failed to export view image: {ex.Message}";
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
