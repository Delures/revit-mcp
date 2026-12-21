using System.Collections.Generic;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Shared.Commands
{
    public class ManageDocumentsRequest : IAgentAction
    {
        // "list", "open", "activate", "new_project", "new_family", "edit_family", "save", "save_as", "close", "sync_with_central"
        public string Action { get; set; } = "list";
        public string? FilePath { get; set; }

        /// <summary>Target open document by title for activate/save/save_as/close/sync_with_central, or source project for edit_family. Default: active document.</summary>
        public string? DocumentTitle { get; set; }

        /// <summary>For 'edit_family': loadable family name in the source project (case-insensitive).</summary>
        public string? FamilyName { get; set; }

        /// <summary>For 'edit_family': optional Family, FamilySymbol, or FamilyInstance element ID in the source project.</summary>
        public long? FamilyId { get; set; }

        /// <summary>Template file for new_project (.rte) or new_family (.rft). Optional.</summary>
        public string? TemplatePath { get; set; }

        /// <summary>Destination path for a document created by new_project/new_family. Optional; defaults to a scratch file.</summary>
        public string? SavePath { get; set; }

        /// <summary>Unit system for new_project without a template: "metric" (default) or "imperial".</summary>
        public string? Units { get; set; }

        public bool? Save { get; set; }
        public string? Comment { get; set; }
        public bool ShowUi { get; set; } = true;

        /// <summary>For 'open' and new_project/new_family: activate the document in the Revit UI. Null follows ShowUi for open and is true for new documents.</summary>
        public bool? Activate { get; set; }

        // "open" options (backward compatible — all optional)
        public string? DetachMode { get; set; }          // "none" (default) | "preserve_worksets" | "discard_worksets"
        public bool CreateLocal { get; set; }            // create a new local copy of a workshared central model via WorksharingUtils.CreateNewLocal
        public string? LocalPath { get; set; }           // optional destination .rvt path when CreateLocal is true
        public bool? AllowDirectCentralOpen { get; set; }// allow opening a central model directly (unsafe for team workflows; default false)
        public object? Worksets { get; set; }            // "all" (default) | "none" | "editable" | string[] names/prefixes
        public bool Audit { get; set; }                  // OpenOptions.Audit
        public bool? SuppressDialogs { get; set; }       // default true when detachMode != "none"

        /// <summary>
        /// For 'open': allow opening a model saved in an older Revit, which upgrades its format.
        /// The agent must obtain explicit user permission first; false (default) refuses the upgrade.
        /// </summary>
        public bool? AllowUpgrade { get; set; }

        public string? ActionSummary { get; set; }
        public string? AgentName { get; set; }
    }

    public class DocumentInfo
    {
        public string Title { get; set; } = string.Empty;
        public string PathName { get; set; } = string.Empty;
        public bool IsActive { get; set; }
        public bool IsWorkshared { get; set; }
        public bool IsDetached { get; set; }
        /// <summary>Worksharing role: 'non_workshared', 'central', 'local', 'detached', or 'workshared_unknown'.</summary>
        public string WorksharingRole { get; set; } = "non_workshared";
        public string? CentralModelPath { get; set; }
        public bool IsModified { get; set; }
        public bool IsReadOnly { get; set; }
        public bool IsFamilyDocument { get; set; }
    }

    public class ManageDocumentsResult
    {
        public bool Success { get; set; } = true;
        public string Action { get; set; } = string.Empty;
        public DocumentInfo? ActiveDocument { get; set; }

        /// <summary>Document produced by new_project/new_family, whether or not it is active.</summary>
        public DocumentInfo? CreatedDocument { get; set; }

        public List<DocumentInfo> Documents { get; set; } = new List<DocumentInfo>();
        public string? Message { get; set; }
        public string? ErrorCode { get; set; }

        /// <summary>Dialogs suppressed during open/close (e.g. Dialog_Revit_DocWarnDialog, TaskDialog_Unresolved_References).</summary>
        public List<CapturedDialogRecord> SuppressedDialogs { get; set; } = new List<CapturedDialogRecord>();

        /// <summary>Failures (warnings) suppressed during open/close via FailuresProcessing handler.</summary>
        public List<WarningRecord> SuppressedWarnings { get; set; } = new List<WarningRecord>();

        /// <summary>Revit release the opened file was last saved in, read from its header before opening.</summary>
        public string? SavedInVersion { get; set; }

        /// <summary>Build stamp of the opened file, e.g. "20230510_1100(x64)".</summary>
        public string? SavedInBuild { get; set; }

        /// <summary>True when the file was saved in an older Revit and was opened with an upgrade.</summary>
        public bool OpenedWithUpgrade { get; set; }

        /// <summary>Path to the newly created local copy when 'open' was called with createLocal=true.</summary>
        public string? LocalCopyPath { get; set; }

        /// <summary>Why the file version could not be read before opening (the open itself still proceeded).</summary>
        public string? VersionCheckError { get; set; }
    }
}
