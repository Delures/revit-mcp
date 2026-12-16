using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using RevitMCP.Plugin.Failures;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.ModelFiles;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Plugin.Commands
{
    public class ManageDocumentsHandler
    {
        public ManageDocumentsResult Execute(UIApplication app, ManageDocumentsRequest request)
        {
            var result = new ManageDocumentsResult
            {
                Action = request.Action?.ToLowerInvariant() ?? "list"
            };

            try
            {
                switch (result.Action)
                {
                    case "list":
                        ExecuteList(app, result);
                        break;

                    case "open":
                        ExecuteOpen(app, request, result);
                        break;

                    case "new_project":
                        ExecuteNewProject(app, request, result);
                        break;

                    case "new_family":
                        ExecuteNewFamily(app, request, result);
                        break;

                    case "edit_family":
                        ExecuteEditFamily(app, request, result);
                        break;

                    case "activate":
                        ExecuteActivate(app, request, result);
                        break;

                    case "save":
                        ExecuteSave(app, request, result);
                        break;

                    case "save_as":
                        ExecuteSaveAs(app, request, result);
                        break;

                    case "close":
                        ExecuteClose(app, request, result);
                        break;

                    case "sync_with_central":
                        ExecuteSyncWithCentral(app, request, result);
                        break;

                    default:
                        result.Success = false;
                        result.ErrorCode = "INVALID_ACTION";
                        result.Message = $"Unknown action '{request.Action}'. Supported actions: list, open, new_project, new_family, edit_family, activate, save, save_as, close, sync_with_central.";
                        break;
                }
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorCode = "DOCUMENT_ERROR";
                result.Message = $"{ex.GetType().Name}: {ex.Message}";
            }

            return result;
        }

        private static void ExecuteList(UIApplication app, ManageDocumentsResult result)
        {
            var activeDoc = app.ActiveUIDocument?.Document;
            var docList = new List<DocumentInfo>();

            foreach (Document doc in app.Application.Documents)
            {
                bool isActive = SameDocument(doc, activeDoc);
                var info = ToDocumentInfo(doc, isActive);
                docList.Add(info);
                if (isActive)
                {
                    result.ActiveDocument = info;
                }
            }

            result.Documents = docList;
            result.Success = true;
            result.Message = docList.Count == 0
                ? "No documents are open. Use action 'new_project', 'new_family' or 'open' to create or open one."
                : $"Found {docList.Count} open document(s).";
        }

        private static void ExecuteOpen(UIApplication app, ManageDocumentsRequest request, ManageDocumentsResult result)
        {
            if (string.IsNullOrWhiteSpace(request.FilePath))
            {
                result.Success = false;
                result.ErrorCode = "MISSING_FILEPATH";
                result.Message = "filePath parameter is required to open a document.";
                return;
            }

            string fullPath = Path.GetFullPath(request.FilePath);
            if (!File.Exists(fullPath))
            {
                result.Success = false;
                result.ErrorCode = "FILE_NOT_FOUND";
                result.Message = $"File not found at path: {fullPath}";
                return;
            }

            bool activate = request.Activate ?? request.ShowUi;

            // Opening a file that is already open would fail or reload it. Treat the call as
            // activation instead, so switching back to a background document is a single step.
            Document? alreadyOpen = app.Application.Documents
                .Cast<Document>()
                .FirstOrDefault(d => !d.IsLinked && PathMatches(d, fullPath));

            if (alreadyOpen != null)
            {
                if (activate && !TryActivateDocument(app, alreadyOpen, out string? activationError))
                {
                    result.Success = false;
                    result.ErrorCode = "ACTIVATION_FAILED";
                    result.Message = $"Document '{alreadyOpen.Title}' is already open but could not be activated: {activationError}";
                    return;
                }

                var currentActive = app.ActiveUIDocument?.Document;
                bool isActive = SameDocument(alreadyOpen, currentActive);
                result.ActiveDocument = ToDocumentInfo(alreadyOpen, isActive);
                result.Success = true;
                result.Message = isActive
                    ? $"Document '{alreadyOpen.Title}' is already open and active."
                    : $"Document '{alreadyOpen.Title}' is already open.";
                return;
            }

            // Version guard. Revit cannot open a model saved in a newer release at all, and opening one
            // saved in an older release silently upgrades the format - irreversibly once the file is saved.
            // Read the header before opening so the caller can pick the matching Revit instead.
            string hostVersion = app.Application.VersionNumber;
            ModelFileInfo? fileInfo = RevitFileInfoReader.TryRead(fullPath, out string? versionReadError);
            result.SavedInVersion = fileInfo?.SavedInVersion;
            result.SavedInBuild = fileInfo?.Build;

            if (!string.IsNullOrEmpty(fileInfo?.SavedInVersion))
            {
                int versionComparison = RevitFileInfoReader.CompareVersions(fileInfo!.SavedInVersion, hostVersion);

                if (versionComparison > 0)
                {
                    result.Success = false;
                    result.ErrorCode = "FILE_NEWER_THAN_HOST";
                    result.Message =
                        $"The model was saved in Revit {fileInfo.SavedInVersion}, but this Revit instance is {hostVersion} " +
                        "and Revit cannot open a model from a newer release. Call inspect_model_file, then launch_revit " +
                        $"with version '{fileInfo.SavedInVersion}' (or newer) and open the model in that instance.";
                    return;
                }

                if (versionComparison < 0 && request.AllowUpgrade != true)
                {
                    result.Success = false;
                    result.ErrorCode = "UPGRADE_REQUIRES_CONFIRMATION";
                    result.Message =
                        $"The model was saved in Revit {fileInfo.SavedInVersion}; opening it in Revit {hostVersion} upgrades " +
                        "the file format. This is a last resort, not a convenience: the upgrade cannot be undone once the model " +
                        "is saved and it locks out everyone on the older release. Ask the user for explicit permission and retry " +
                        "with allowUpgrade=true, or open the model in Revit " + fileInfo.SavedInVersion +
                        " instead (inspect_model_file, then launch_revit).";
                    return;
                }

                result.OpenedWithUpgrade = versionComparison < 0;
            }
            else
            {
                result.VersionCheckError = versionReadError ?? "The file version could not be read.";
            }

            // Resolve detach mode
            string detachMode = request.DetachMode?.ToLowerInvariant() ?? "none";
            bool detach = detachMode != "none";
            DetachFromCentralOption detachOption = detachMode == "discard_worksets"
                ? DetachFromCentralOption.DetachAndDiscardWorksets
                : DetachFromCentralOption.DetachAndPreserveWorksets;

            // Suppress dialogs by default when detaching, or when explicitly requested
            bool suppress = request.SuppressDialogs ?? detach;

            ModelPath modelPath;
            try
            {
                modelPath = ModelPathUtils.ConvertUserVisiblePathToModelPath(fullPath);
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorCode = "INVALID_PATH";
                result.Message = $"Failed to convert path to ModelPath: {ex.Message}";
                return;
            }

            var openOptions = new OpenOptions();
            if (detach)
            {
                openOptions.DetachFromCentralOption = detachOption;
            }
            openOptions.Audit = request.Audit;

            // Resolve workset configuration
            var worksetConfig = BuildWorksetConfiguration(request.Worksets, modelPath);
            if (worksetConfig != null)
            {
                openOptions.SetOpenWorksetsConfiguration(worksetConfig);
            }

            var suppressedWarnings = new List<WarningRecord>();
            using (var dialogManager = new SmartDialogManager(app))
            {
                if (suppress)
                {
                    dialogManager.BeginSuppression();
                }

                // Temporary FailuresProcessing to clear warnings during open (verified on a real project file)
                EventHandler<Autodesk.Revit.DB.Events.FailuresProcessingEventArgs>? failuresHandler = null;
                if (suppress)
                {
                    failuresHandler = (_, e) =>
                    {
                        var fa = e.GetFailuresAccessor();
                        foreach (var fm in fa.GetFailureMessages())
                        {
                            if (fm.GetSeverity() == FailureSeverity.Warning)
                            {
                                suppressedWarnings.Add(new WarningRecord
                                {
                                    Severity = "Warning",
                                    DefinitionId = fm.GetFailureDefinitionId().Guid.ToString(),
                                    Message = fm.GetDescriptionText(),
                                    ElementIds = fm.GetFailingElementIds().Select(id => id.ToLongId()).ToList(),
                                    ActionTaken = "AutoSuppressed"
                                });
                                fa.DeleteWarning(fm);
                            }
                        }
                    };
                    app.Application.FailuresProcessing += failuresHandler;
                }

                try
                {
                    Document openedDoc;
                    if (activate)
                    {
                        var uiDoc = app.OpenAndActivateDocument(modelPath, openOptions, false);
                        openedDoc = uiDoc.Document;
                    }
                    else
                    {
                        openedDoc = app.Application.OpenDocumentFile(modelPath, openOptions);
                    }

                    var currentActive = app.ActiveUIDocument?.Document;
                    bool isActive = SameDocument(openedDoc, currentActive);
                    result.ActiveDocument = ToDocumentInfo(openedDoc, isActive, fullPath);

                    result.Success = true;
                    result.Message = isActive
                        ? $"Successfully opened and activated document '{openedDoc.Title}'."
                        : $"Successfully opened document '{openedDoc.Title}' in the background.";
                }
                finally
                {
                    if (failuresHandler != null)
                    {
                        app.Application.FailuresProcessing -= failuresHandler;
                    }
                    if (suppress)
                    {
                        dialogManager.EndSuppression();
                    }
                }

                result.SuppressedDialogs = dialogManager.GetCapturedDialogs().ToList();
            }

            result.SuppressedWarnings = suppressedWarnings;
        }

        private static void ExecuteNewProject(UIApplication app, ManageDocumentsRequest request, ManageDocumentsResult result)
        {
            string? template = null;

            if (!string.IsNullOrWhiteSpace(request.TemplatePath))
            {
                template = Path.GetFullPath(request.TemplatePath!);
                if (!File.Exists(template))
                {
                    result.Success = false;
                    result.ErrorCode = "TEMPLATE_NOT_FOUND";
                    result.Message = $"Project template not found: {template}";
                    return;
                }
            }
            else
            {
                string? defaultTemplate = null;
                try { defaultTemplate = app.Application.DefaultProjectTemplate; } catch { }
                if (!string.IsNullOrWhiteSpace(defaultTemplate) && File.Exists(defaultTemplate))
                {
                    template = defaultTemplate;
                }
            }

            Document doc;
            try
            {
                doc = template != null
                    ? app.Application.NewProjectDocument(template)
                    : app.Application.NewProjectDocument(ResolveUnitSystem(request.Units));
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorCode = "CREATE_FAILED";
                result.Message = $"Failed to create a new project: {ex.GetType().Name}: {ex.Message}";
                return;
            }

            CompleteNewDocument(app, request, doc, template, "project", result);
        }

        private static void ExecuteNewFamily(UIApplication app, ManageDocumentsRequest request, ManageDocumentsResult result)
        {
            string? template;

            if (!string.IsNullOrWhiteSpace(request.TemplatePath))
            {
                template = Path.GetFullPath(request.TemplatePath!);
                if (!File.Exists(template))
                {
                    result.Success = false;
                    result.ErrorCode = "TEMPLATE_NOT_FOUND";
                    result.Message = $"Family template not found: {template}";
                    return;
                }
            }
            else
            {
                template = FindDefaultFamilyTemplate(app);
                if (template == null)
                {
                    result.Success = false;
                    result.ErrorCode = "TEMPLATE_NOT_FOUND";
                    result.Message = "No family template (.rft) was found. Pass templatePath explicitly or install the Revit family templates.";
                    return;
                }
            }

            Document doc;
            try
            {
                doc = app.Application.NewFamilyDocument(template);
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorCode = "CREATE_FAILED";
                result.Message = $"Failed to create a new family: {ex.GetType().Name}: {ex.Message}";
                return;
            }

            CompleteNewDocument(app, request, doc, template, "family", result);
        }

        private static void CompleteNewDocument(
            UIApplication app,
            ManageDocumentsRequest request,
            Document doc,
            string? template,
            string kind,
            ManageDocumentsResult result)
        {
            string title = doc.Title;
            bool activate = request.Activate ?? true;
            string templateName = string.IsNullOrWhiteSpace(template) ? "Revit default" : Path.GetFileName(template!);

            string path;
            try
            {
                path = SaveNewDocument(doc, request.SavePath, kind);
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorCode = "SAVE_FAILED";
                result.Message = $"New {kind} '{title}' was created but could not be saved: {ex.GetType().Name}: {ex.Message}";
                return;
            }

            if (!activate)
            {
                result.CreatedDocument = ToDocumentInfo(doc, false, path);
                Document? currentActive = app.ActiveUIDocument?.Document;
                result.ActiveDocument = currentActive != null ? ToDocumentInfo(currentActive, true) : null;
                result.Success = true;
                result.Message = $"Created new {kind} '{title}' from '{templateName}' and saved to '{path}' (left in the background).";
                return;
            }

            // A document created in memory has no path and cannot be activated directly. Saving it
            // and reopening through OpenAndActivateDocument is the reliable way to bring it to the UI.
            try
            {
                doc.Close(false);
                UIDocument uiDoc = app.OpenAndActivateDocument(
                    ModelPathUtils.ConvertUserVisiblePathToModelPath(path),
                    new OpenOptions(),
                    false);

                Document activeDoc = uiDoc.Document;
                result.CreatedDocument = ToDocumentInfo(activeDoc, true, path);
                result.ActiveDocument = ToDocumentInfo(activeDoc, true);
                result.Success = true;
                result.Message = $"Created new {kind} '{activeDoc.Title}' from '{templateName}', saved to '{path}' and activated.";
            }
            catch (Exception ex)
            {
                Document? reopened = null;
                try
                {
                    reopened = app.Application.OpenDocumentFile(
                        ModelPathUtils.ConvertUserVisiblePathToModelPath(path),
                        new OpenOptions());
                }
                catch
                {
                    // The file exists on disk; the caller can still open it by path.
                }

                result.CreatedDocument = reopened != null
                    ? ToDocumentInfo(reopened, false, path)
                    : new DocumentInfo
                    {
                        Title = title,
                        PathName = path,
                        IsActive = false,
                        IsFamilyDocument = kind == "family"
                    };

                Document? currentActive = app.ActiveUIDocument?.Document;
                result.ActiveDocument = currentActive != null ? ToDocumentInfo(currentActive, true) : null;
                result.Success = true;
                result.Message = $"Created new {kind} '{title}' and saved to '{path}', but activation failed: {ex.Message}. Call action 'activate' with documentTitle '{title}'.";
            }
        }

        private static string SaveNewDocument(Document doc, string? requestedPath, string kind)
        {
            string extension = kind == "family" ? ".rfa" : ".rvt";
            string path;

            if (!string.IsNullOrWhiteSpace(requestedPath))
            {
                path = Path.GetFullPath(requestedPath!);
                if (!string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase))
                {
                    path = Path.ChangeExtension(path, extension);
                }

                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
            }
            else
            {
                PruneScratchDocuments();
                path = Path.Combine(
                    McpStorageContext.ScratchDirectory,
                    $"{kind}_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}{extension}");
            }

            doc.SaveAs(path, new SaveAsOptions { OverwriteExistingFile = true });
            return path;
        }

        private static void ExecuteEditFamily(UIApplication app, ManageDocumentsRequest request, ManageDocumentsResult result)
        {
            Document? sourceDoc = !string.IsNullOrWhiteSpace(request.DocumentTitle)
                ? FindTargetDocument(app, request, allowFilePath: false)
                : app.ActiveUIDocument?.Document;

            if (sourceDoc == null)
            {
                result.Success = false;
                result.ErrorCode = "NO_ACTIVE_DOCUMENT";
                result.Message = "No open project document to edit a family from.";
                return;
            }

            if (sourceDoc.IsFamilyDocument)
            {
                result.Success = false;
                result.ErrorCode = "NOT_A_PROJECT";
                result.Message = $"Document '{sourceDoc.Title}' is already a family document; edit_family requires a project document.";
                return;
            }

            Family? family = null;
            if (request.FamilyId.HasValue && request.FamilyId.Value > 0)
            {
                Element? elem = sourceDoc.GetElement(ElementIdExtensions.FromLongId(request.FamilyId.Value));
                family = elem as Family
                    ?? (elem as FamilySymbol)?.Family
                    ?? (elem as FamilyInstance)?.Symbol?.Family;

                if (family == null)
                {
                    result.Success = false;
                    result.ErrorCode = "FAMILY_NOT_FOUND";
                    result.Message = $"No loadable Family, FamilySymbol, or FamilyInstance with ID {request.FamilyId.Value} found in '{sourceDoc.Title}'.";
                    return;
                }
            }
            else if (!string.IsNullOrWhiteSpace(request.FamilyName))
            {
                string query = request.FamilyName!.Trim();
                List<Family> allFamilies = new FilteredElementCollector(sourceDoc)
                    .OfClass(typeof(Family))
                    .Cast<Family>()
                    .ToList();

                family = allFamilies.FirstOrDefault(f =>
                    string.Equals(f.Name, query, StringComparison.OrdinalIgnoreCase));

                if (family == null)
                {
                    List<Family> partial = allFamilies
                        .Where(f => !string.IsNullOrEmpty(f.Name) &&
                                    f.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                        .ToList();

                    if (partial.Count == 1)
                    {
                        family = partial[0];
                    }
                    else if (partial.Count > 1)
                    {
                        string sample = string.Join(", ", partial.Take(5).Select(f => $"'{f.Name}'"));
                        result.Success = false;
                        result.ErrorCode = "AMBIGUOUS_FAMILY_NAME";
                        result.Message = $"Multiple families match '{query}' in '{sourceDoc.Title}': {sample}. Specify exact familyName or familyId.";
                        return;
                    }
                }

                if (family == null)
                {
                    result.Success = false;
                    result.ErrorCode = "FAMILY_NOT_FOUND";
                    result.Message = $"Family '{query}' was not found in '{sourceDoc.Title}'.";
                    return;
                }
            }
            else
            {
                result.Success = false;
                result.ErrorCode = "MISSING_FAMILY_TARGET";
                result.Message = "Provide 'familyId' or 'familyName' for action 'edit_family'.";
                return;
            }

            if (!family.IsEditable)
            {
                result.Success = false;
                result.ErrorCode = "FAMILY_NOT_EDITABLE";
                result.Message = $"Family '{family.Name}' is not editable (built-in or system family).";
                return;
            }

            Document? famDoc = sourceDoc.EditFamily(family);
            if (famDoc == null)
            {
                result.Success = false;
                result.ErrorCode = "EDIT_FAMILY_FAILED";
                result.Message = $"Revit returned null from EditFamily for '{family.Name}'.";
                return;
            }

            bool activate = request.Activate ?? request.ShowUi;
            if (!activate)
            {
                result.CreatedDocument = ToDocumentInfo(famDoc, false);
                Document? currentActive = app.ActiveUIDocument?.Document;
                result.ActiveDocument = currentActive != null ? ToDocumentInfo(currentActive, true) : null;
                result.Success = true;
                result.Message =
                    $"Opened family '{family.Name}' ('{famDoc.Title}') in memory without UI activation. " +
                    "Inside execute_csharp, call context.UseDocument(famDoc) to use Tools.InspectFamily / Tools.FamilyParameters directly.";
                return;
            }

            string path;
            if (!string.IsNullOrWhiteSpace(request.SavePath))
            {
                path = SaveNewDocument(famDoc, request.SavePath, "family");
            }
            else
            {
                Directory.CreateDirectory(McpStorageContext.ScratchDirectory);
                PruneScratchDocuments();
                string safeName = string.Concat((family.Name ?? "family").Split(Path.GetInvalidFileNameChars())).Trim();
                if (string.IsNullOrWhiteSpace(safeName)) safeName = "family";
                string shortGuid = Guid.NewGuid().ToString("N").Substring(0, 6);
                path = Path.Combine(
                    McpStorageContext.ScratchDirectory,
                    $"{safeName}_{DateTime.Now:yyyyMMdd_HHmmss}_{shortGuid}.rfa");
                famDoc.SaveAs(path, new SaveAsOptions { OverwriteExistingFile = true });
            }

            string title = famDoc.Title;
            try
            {
                famDoc.Close(false);
                UIDocument uiDoc = app.OpenAndActivateDocument(
                    ModelPathUtils.ConvertUserVisiblePathToModelPath(path),
                    new OpenOptions(),
                    false);

                Document activeDoc = uiDoc.Document;
                result.CreatedDocument = ToDocumentInfo(activeDoc, true, path);
                result.ActiveDocument = ToDocumentInfo(activeDoc, true);
                result.Success = true;
                result.Message =
                    $"Opened family '{family.Name}' in the Revit Family Editor UI (scratch copy saved at '{path}'). " +
                    "Closing without saving or loading back leaves the source project untouched.";
            }
            catch (Exception ex)
            {
                Document? reopened = null;
                try
                {
                    reopened = app.Application.OpenDocumentFile(
                        ModelPathUtils.ConvertUserVisiblePathToModelPath(path),
                        new OpenOptions());
                }
                catch
                {
                    // The file exists on disk; the caller can still open it by path.
                }

                result.CreatedDocument = reopened != null
                    ? ToDocumentInfo(reopened, false, path)
                    : new DocumentInfo
                    {
                        Title = title,
                        PathName = path,
                        IsActive = false,
                        IsFamilyDocument = true
                    };

                Document? currentActive = app.ActiveUIDocument?.Document;
                result.ActiveDocument = currentActive != null ? ToDocumentInfo(currentActive, true) : null;
                result.Success = true;
                result.Message =
                    $"Opened family '{family.Name}' and saved scratch copy to '{path}', but activation failed: {ex.Message}. " +
                    $"Call action 'activate' with documentTitle '{title}'.";
            }
        }

        private static void PruneScratchDocuments()
        {
            try
            {
                DateTime cutoff = DateTime.UtcNow.AddDays(-7);
                foreach (string file in Directory.GetFiles(McpStorageContext.ScratchDirectory, "*.*"))
                {
                    bool isDocument = file.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase) ||
                                      file.EndsWith(".rfa", StringComparison.OrdinalIgnoreCase);
                    if (isDocument && File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
            }
            catch
            {
                // Scratch cleanup is best-effort.
            }
        }

        private static UnitSystem ResolveUnitSystem(string? units)
        {
            return string.Equals(units?.Trim(), "imperial", StringComparison.OrdinalIgnoreCase)
                ? UnitSystem.Imperial
                : UnitSystem.Metric;
        }

        private static string? FindDefaultFamilyTemplate(UIApplication app)
        {
            string? root = null;
            try { root = app.Application.FamilyTemplatePath; } catch { }
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                return null;
            }

            string[] files = Directory.GetFiles(root, "*.rft", SearchOption.AllDirectories);
            if (files.Length == 0)
            {
                return null;
            }

            string[] preferred =
            {
                "универсальная модель",
                "типовая модель.rft",
                "generic model.rft",
                "metric generic model.rft",
                "generic model"
            };

            foreach (string pattern in preferred)
            {
                string? match = files.FirstOrDefault(f =>
                    Path.GetFileNameWithoutExtension(f).IndexOf(pattern, StringComparison.OrdinalIgnoreCase) >= 0);
                if (match != null)
                {
                    return match;
                }
            }

            return files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).First();
        }

        private static WorksetConfiguration? BuildWorksetConfiguration(object? worksets, ModelPath modelPath)
        {
            if (worksets == null)
            {
                return null; // Revit default (all worksets open)
            }

            // Collect requested patterns (names/prefixes/substrings) from string shorthand or list
            var patterns = new List<string>();

            if (worksets is string str)
            {
                switch (str.ToLowerInvariant())
                {
                    case "all":
                        return new WorksetConfiguration(WorksetConfigurationOption.OpenAllWorksets);
                    case "none":
                        return new WorksetConfiguration(WorksetConfigurationOption.CloseAllWorksets);
                    case "editable":
                        return new WorksetConfiguration(WorksetConfigurationOption.OpenLastViewed);
                    default:
                        // Treat as a single workset name/prefix/substring
                        patterns.Add(str);
                        break;
                }
            }
            else if (worksets is System.Text.Json.JsonElement je && je.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var item in je.EnumerateArray())
                {
                    if (item.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        patterns.Add(item.GetString()!);
                    }
                }
            }
            else if (worksets is IEnumerable<string> strList)
            {
                patterns.AddRange(strList);
            }
            else if (worksets is IEnumerable<object> objList)
            {
                patterns.AddRange(objList.Select(o => o?.ToString() ?? string.Empty));
            }

            if (patterns.Count == 0)
            {
                return new WorksetConfiguration(WorksetConfigurationOption.OpenAllWorksets);
            }

            // Filter workset ids by pattern (name/prefix/substring, case-insensitive) using the
            // pre-open preview API WorksharingUtils.GetUserWorksetInfo(ModelPath).
            try
            {
                IList<WorksetPreview> previews = WorksharingUtils.GetUserWorksetInfo(modelPath);
                if (previews == null || previews.Count == 0)
                {
                    return null; // not a workshared model -> let Revit open it as non-workshared
                }

                var matchedIds = new List<WorksetId>();
                foreach (var wp in previews)
                {
                    if (string.IsNullOrEmpty(wp.Name))
                    {
                        continue;
                    }

                    foreach (var pattern in patterns)
                    {
                        if (string.IsNullOrEmpty(pattern))
                        {
                            continue;
                        }

                        if (wp.Name.IndexOf(pattern, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            matchedIds.Add(wp.Id);
                            break;
                        }
                    }
                }

                var config = new WorksetConfiguration(WorksetConfigurationOption.CloseAllWorksets);
                if (matchedIds.Count > 0)
                {
                    config.Open(matchedIds);
                }
                return config;
            }
            catch
            {
                return null; // workset info unavailable -> fall back to Revit default open
            }
        }

        private static void ExecuteActivate(UIApplication app, ManageDocumentsRequest request, ManageDocumentsResult result)
        {
            if (string.IsNullOrWhiteSpace(request.DocumentTitle) && string.IsNullOrWhiteSpace(request.FilePath))
            {
                result.Success = false;
                result.ErrorCode = "MISSING_TARGET";
                result.Message = "activate requires 'documentTitle' or 'filePath' to identify the open document. Call action 'list' to see open documents.";
                return;
            }

            Document? target = FindTargetDocument(app, request, allowFilePath: true);
            if (target == null)
            {
                result.Success = false;
                result.ErrorCode = "DOCUMENT_NOT_FOUND";
                result.Message = $"Open document '{DescribeTarget(request)}' was not found. Call action 'list' to see open documents.";
                return;
            }

            if (!TryActivateDocument(app, target, out string? activationError))
            {
                result.Success = false;
                result.ErrorCode = "ACTIVATION_FAILED";
                result.Message = $"Could not activate document '{target.Title}': {activationError}";
                return;
            }

            Document? activeDoc = app.ActiveUIDocument?.Document;
            result.ActiveDocument = activeDoc != null ? ToDocumentInfo(activeDoc, true) : null;
            result.Success = true;
            result.Message = $"Document '{target.Title}' is active.";
        }

        private static void ExecuteSave(UIApplication app, ManageDocumentsRequest request, ManageDocumentsResult result)
        {
            if (!TryResolveTarget(app, request, allowFilePath: false, "save", result, out Document? doc))
            {
                return;
            }

            if (doc!.IsReadOnly)
            {
                result.Success = false;
                result.ErrorCode = "READ_ONLY";
                result.Message = "Document is read-only and cannot be overwritten directly. Use save_as instead.";
                return;
            }

            doc.Save();
            result.Success = true;
            result.Message = $"Document '{doc.Title}' saved successfully.";
        }

        private static void ExecuteSaveAs(UIApplication app, ManageDocumentsRequest request, ManageDocumentsResult result)
        {
            if (!TryResolveTarget(app, request, allowFilePath: false, "save", result, out Document? doc))
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(request.FilePath))
            {
                result.Success = false;
                result.ErrorCode = "MISSING_FILEPATH";
                result.Message = "filePath parameter is required for save_as action.";
                return;
            }

            string targetPath = Path.GetFullPath(request.FilePath);
            string? dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var saveAsOpts = new SaveAsOptions
            {
                OverwriteExistingFile = true
            };

            doc!.SaveAs(targetPath, saveAsOpts);
            result.Success = true;
            result.Message = $"Document '{doc.Title}' saved to '{targetPath}'.";
        }

        private static void ExecuteClose(UIApplication app, ManageDocumentsRequest request, ManageDocumentsResult result)
        {
            if (!TryResolveTarget(app, request, allowFilePath: false, "close", result, out Document? doc))
            {
                return;
            }

            string title = doc!.Title;
            bool doSave = request.Save ?? false;
            bool closingActive = SameDocument(app.ActiveUIDocument?.Document, doc);
            string? activationNote = null;

            if (closingActive)
            {
                // Revit expects an active document; switch to another one before closing the current.
                Document? fallback = app.Application.Documents
                    .Cast<Document>()
                    .FirstOrDefault(d => !d.IsLinked && !SameDocument(d, doc));

                if (fallback == null)
                {
                    activationNote = " No other document was open to activate.";
                }
                else if (!TryActivateDocument(app, fallback, out string? activationError))
                {
                    activationNote = $" Could not activate '{fallback.Title}' before closing: {activationError}";
                }
            }

            doc.Close(doSave);

            Document? activeAfter = app.ActiveUIDocument?.Document;
            result.ActiveDocument = activeAfter != null ? ToDocumentInfo(activeAfter, true) : null;
            result.Success = true;
            result.Message = $"Document '{title}' closed (saved: {doSave})." + activationNote +
                (activeAfter != null ? $" Active document: '{activeAfter.Title}'." : " No active document remains.");
        }

        private static void ExecuteSyncWithCentral(UIApplication app, ManageDocumentsRequest request, ManageDocumentsResult result)
        {
            if (!TryResolveTarget(app, request, allowFilePath: false, "sync", result, out Document? doc))
            {
                return;
            }

            if (!doc!.IsWorkshared)
            {
                result.Success = false;
                result.ErrorCode = "NOT_WORKSHARED";
                result.Message = $"Document '{doc.Title}' is not a workshared model (cannot synchronize with central).";
                return;
            }

            var transactOpts = new TransactWithCentralOptions();
            var syncOpts = new SynchronizeWithCentralOptions();

            if (!string.IsNullOrWhiteSpace(request.Comment))
            {
                syncOpts.Comment = request.Comment;
            }

            // Relinquish options
            var relinquishOpts = new RelinquishOptions(true);
            syncOpts.SetRelinquishOptions(relinquishOpts);
            syncOpts.SaveLocalAfter = true;

            doc.SynchronizeWithCentral(transactOpts, syncOpts);
            result.Success = true;
            result.Message = $"Successfully synchronized '{doc.Title}' with central model.";
        }

        private static bool TryResolveTarget(
            UIApplication app,
            ManageDocumentsRequest request,
            bool allowFilePath,
            string verb,
            ManageDocumentsResult result,
            out Document? doc)
        {
            doc = FindTargetDocument(app, request, allowFilePath);
            if (doc != null)
            {
                return true;
            }

            result.Success = false;
            if (!string.IsNullOrWhiteSpace(request.DocumentTitle))
            {
                result.ErrorCode = "DOCUMENT_NOT_FOUND";
                result.Message = $"Open document '{request.DocumentTitle}' was not found. Call action 'list' to see open documents.";
            }
            else
            {
                result.ErrorCode = "NO_ACTIVE_DOCUMENT";
                result.Message = $"No active document open to {verb}.";
            }

            return false;
        }

        private static Document? FindTargetDocument(UIApplication app, ManageDocumentsRequest request, bool allowFilePath)
        {
            if (!string.IsNullOrWhiteSpace(request.DocumentTitle))
            {
                string title = request.DocumentTitle!.Trim();
                return app.Application.Documents
                    .Cast<Document>()
                    .FirstOrDefault(d => !d.IsLinked && string.Equals(d.Title?.Trim(), title, StringComparison.OrdinalIgnoreCase));
            }

            if (allowFilePath && !string.IsNullOrWhiteSpace(request.FilePath))
            {
                string fullPath;
                try
                {
                    fullPath = Path.GetFullPath(request.FilePath!);
                }
                catch
                {
                    return null;
                }

                return app.Application.Documents
                    .Cast<Document>()
                    .FirstOrDefault(d => !d.IsLinked && PathMatches(d, fullPath));
            }

            return app.ActiveUIDocument?.Document;
        }

        private static bool TryActivateDocument(UIApplication app, Document target, out string? error)
        {
            if (SameDocument(app.ActiveUIDocument?.Document, target))
            {
                error = null;
                return true;
            }

            ModelPath? modelPath = GetDocumentModelPath(target);
            if (modelPath == null)
            {
                error = "the document has no saved file path or cloud path (it has never been saved). " +
                        "Save it first with save_as to activate it in the Revit UI, or inside execute_csharp call context.UseDocument(doc) " +
                        "to run Tools.* (inspect_family, family_parameters, etc.) directly against the in-memory document without UI activation.";
                return false;
            }

            try
            {
                // Revit activates an already-open document when its path is passed here.
                UIDocument activated = app.OpenAndActivateDocument(modelPath, new OpenOptions(), false);
                if (SameDocument(activated?.Document, target))
                {
                    error = null;
                    return true;
                }

                error = $"Revit activated '{activated?.Document?.Title ?? "<unknown>"}' instead.";
                return false;
            }
            catch (Exception ex)
            {
                error = $"{ex.GetType().Name}: {ex.Message}";
                return false;
            }
        }

        private static ModelPath? GetDocumentModelPath(Document doc)
        {
            try
            {
                if (doc.IsModelInCloud)
                {
                    ModelPath? cloudPath = doc.GetCloudModelPath();
                    if (cloudPath != null)
                    {
                        return cloudPath;
                    }
                }
            }
            catch
            {
                // Detached or locally opened models may not expose a cloud path.
            }

            if (string.IsNullOrWhiteSpace(doc.PathName))
            {
                return null;
            }

            try
            {
                return ModelPathUtils.ConvertUserVisiblePathToModelPath(doc.PathName);
            }
            catch
            {
                return null;
            }
        }

        private static bool SameDocument(Document? left, Document? right)
        {
            if (left == null || right == null)
            {
                return false;
            }

            if (ReferenceEquals(left, right) || left.Equals(right))
            {
                return true;
            }

            // Document wrappers are not guaranteed to be reference-equal between API calls.
            return PathMatches(left, right.PathName);
        }

        private static bool PathMatches(Document doc, string? fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrWhiteSpace(doc.PathName))
            {
                return false;
            }

            try
            {
                return string.Equals(
                    Path.GetFullPath(doc.PathName),
                    Path.GetFullPath(fullPath),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static DocumentInfo ToDocumentInfo(Document? doc, bool isActive, string? fallbackPath = null)
        {
            if (doc == null)
            {
                return new DocumentInfo();
            }

            return new DocumentInfo
            {
                Title = doc.Title,
                PathName = string.IsNullOrWhiteSpace(doc.PathName) ? (fallbackPath ?? string.Empty) : doc.PathName,
                IsActive = isActive,
                IsWorkshared = doc.IsWorkshared,
                IsModified = doc.IsModified,
                IsReadOnly = doc.IsReadOnly,
                IsFamilyDocument = doc.IsFamilyDocument
            };
        }

        private static string DescribeTarget(ManageDocumentsRequest request)
        {
            return !string.IsNullOrWhiteSpace(request.DocumentTitle) ? request.DocumentTitle! : request.FilePath ?? string.Empty;
        }
    }
}
