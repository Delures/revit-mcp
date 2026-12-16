using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Commands.Dimensions;
using RevitMCP.Plugin.Scripting;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Plugin.Commands
{
    /// <summary>
    /// Single source of truth binding every Revit-backed model tool name to its plugin handler,
    /// dry-run / transaction lifecycle guards, and structured outcome inspector.
    /// </summary>
    public sealed class PluginCommandRegistry
    {
        private readonly Dictionary<string, IPluginCommand> _commands =
            new Dictionary<string, IPluginCommand>(StringComparer.OrdinalIgnoreCase);

        public void Register(IPluginCommand command)
        {
            if (command == null) throw new ArgumentNullException(nameof(command));
            _commands[command.Method] = command;
        }

        public bool TryGetCommand(string method, out IPluginCommand? command)
        {
            if (string.IsNullOrWhiteSpace(method))
            {
                command = null;
                return false;
            }

            return _commands.TryGetValue(method.Trim(), out command);
        }

        public IReadOnlyCollection<IPluginCommand> GetAllCommands() => _commands.Values;

        public IReadOnlyCollection<string> GetMethodNames() => _commands.Keys;

        public static PluginCommandRegistry CreateDefault()
        {
            var registry = new PluginCommandRegistry();

            // 1. inspect_schema
            registry.Register(new PluginCommand<InspectSchemaRequest, InspectSchemaResult>(
                "inspect_schema",
                isReadOnly: true,
                (ctx, req) => InspectSchemaHandler.Execute(RequireDocument(ctx), req)));

            // 2. query_elements
            registry.Register(new PluginCommand<QueryElementsRequest, QueryElementsResult>(
                "query_elements",
                isReadOnly: true,
                (ctx, req) => QueryElementsHandler.Execute(RequireDocument(ctx), req)));

            // 3. manage_parameters
            registry.Register(new PluginCommand<ManageParametersRequest, ManageParametersResult>(
                "manage_parameters",
                isReadOnly: false,
                (ctx, req) => new ManageParametersHandler().Execute(ctx.App, req, ctx.Doc),
                res => new PluginCommandOutcome
                {
                    Success = res.Success,
                    AffectedElementIds = res.Elements?.Where(e => e.Success).Select(e => e.ElementId).ToList(),
                    ErrorMessage = res.ErrorMessage,
                    Warnings = res.Warnings
                }));

            // 4. create_elements
            registry.Register(new PluginCommand<CreateElementsRequest, CreateElementsResult>(
                "create_elements",
                isReadOnly: false,
                (ctx, req) => new CreateElementsHandler().Execute(ctx.App, req, ctx.Doc),
                res => new PluginCommandOutcome
                {
                    Success = res.Success,
                    AffectedElementIds = res.CreatedElementIds,
                    ErrorMessage = res.ErrorMessage,
                    Warnings = res.Warnings
                }));

            // 5. transform_elements
            registry.Register(new PluginCommand<TransformElementsRequest, TransformElementsResult>(
                "transform_elements",
                isReadOnly: false,
                (ctx, req) =>
                {
                    if (req.ElementIds == null || req.ElementIds.Count == 0)
                    {
                        return new TransformElementsResult
                        {
                            Action = req.Action?.ToLowerInvariant() ?? "move",
                            Success = false,
                            ErrorMessage = "Missing or empty elementIds for transform_elements."
                        };
                    }
                    return new TransformElementsHandler().Execute(ctx.App, req, ctx.Doc);
                },
                res =>
                {
                    var affected = (res.NewElementIds != null && res.NewElementIds.Count > 0)
                        ? res.NewElementIds
                        : res.AffectedElementIds;
                    return new PluginCommandOutcome
                    {
                        Success = res.Success,
                        AffectedElementIds = affected,
                        ErrorMessage = res.ErrorMessage,
                        Warnings = res.Warnings
                    };
                }));

            // 6. manage_dimensions
            registry.Register(new PluginCommand<ManageDimensionsRequest, ManageDimensionsResult>(
                "manage_dimensions",
                isReadOnly: false,
                (ctx, req) => new ManageDimensionsHandler().Execute(ctx.App, req, ctx.Doc),
                res =>
                {
                    List<long>? affected = null;
                    if (res.DimensionId.HasValue)
                    {
                        affected = new List<long> { res.DimensionId.Value };
                    }
                    else if (res.BatchResults != null)
                    {
                        affected = new List<long>();
                        foreach (var item in res.BatchResults)
                        {
                            if (item.Success && item.DimensionId.HasValue)
                            {
                                affected.Add(item.DimensionId.Value);
                            }
                        }
                        if (affected.Count == 0) affected = null;
                    }

                    return new PluginCommandOutcome
                    {
                        Success = res.Success,
                        AffectedElementIds = affected,
                        ErrorMessage = res.ErrorMessage,
                        Warnings = res.Warnings
                    };
                }));

            // 7. visual_override
            registry.Register(new PluginCommand<VisualOverrideRequest, VisualOverrideResult>(
                "visual_override",
                isReadOnly: false,
                (ctx, req) => new VisualOverrideHandler().Execute(ctx.App, req, ctx.Doc),
                res => new PluginCommandOutcome
                {
                    Success = res.Success,
                    AffectedElementIds = res.AffectedElementIds,
                    ErrorMessage = res.ErrorMessage
                }));

            // 8. check_intersections
            registry.Register(new PluginCommand<CheckIntersectionsRequest, CheckIntersectionsResult>(
                "check_intersections",
                isReadOnly: true,
                (ctx, req) =>
                {
                    string mode = (req.Mode ?? "element").Trim().ToLowerInvariant();
                    if (mode == "element" && (!req.TargetElementId.HasValue || req.TargetElementId.Value <= 0))
                    {
                        return new CheckIntersectionsResult
                        {
                            Mode = mode,
                            TargetElementId = req.TargetElementId,
                            Success = false,
                            ErrorCode = "INVALID_PARAMS",
                            ErrorMessage = "targetElementId is required and must be > 0 for mode 'element'."
                        };
                    }

                    if (ctx.Doc == null)
                    {
                        return new CheckIntersectionsResult
                        {
                            Mode = mode,
                            TargetElementId = req.TargetElementId,
                            Success = false,
                            ErrorCode = "NO_ACTIVE_DOCUMENT",
                            ErrorMessage = "No active document open in Revit."
                        };
                    }

                    return new CheckIntersectionsHandler().Execute(ctx.Doc, req);
                },
                res => new PluginCommandOutcome
                {
                    Success = res.Success,
                    ErrorCode = res.ErrorCode,
                    ErrorMessage = res.ErrorMessage
                }));

            // 9. inspect_element_geometry
            registry.Register(new PluginCommand<InspectElementGeometryRequest, InspectElementGeometryResult>(
                "inspect_element_geometry",
                isReadOnly: true,
                (ctx, req) =>
                {
                    if (req.ElementId <= 0)
                    {
                        return new InspectElementGeometryResult
                        {
                            Success = false,
                            ElementId = req.ElementId,
                            ErrorMessage = "elementId is required and must be greater than 0."
                        };
                    }

                    return new InspectElementGeometryHandler().Execute(ctx.App, req, ctx.Doc);
                },
                res => new PluginCommandOutcome
                {
                    Success = res.Success,
                    ErrorMessage = res.ErrorMessage
                }));

            // 10. manage_selection
            registry.Register(new PluginCommand<ManageSelectionRequest, ManageSelectionResult>(
                "manage_selection",
                isReadOnly: false,
                (ctx, req) => new ManageSelectionHandler().Execute(ctx.App, req),
                res => new PluginCommandOutcome
                {
                    Success = res.Success,
                    AffectedElementIds = res.SelectedElementIds,
                    ErrorMessage = res.ErrorMessage
                }));

            // 11. inspect_family
            registry.Register(new PluginCommand<InspectFamilyRequest, InspectFamilyResult>(
                "inspect_family",
                isReadOnly: true,
                (ctx, req) => InspectFamilyHandler.Execute(ctx.App, RequireDocument(ctx), req),
                res => new PluginCommandOutcome
                {
                    Success = res.Success,
                    ErrorMessage = res.Message
                }));

            // 12. family_parameters
            registry.Register(new PluginCommand<FamilyParametersRequest, FamilyParametersResult>(
                "family_parameters",
                isReadOnly: false,
                (ctx, req) => FamilyParametersHandler.Execute(ctx.App, req, ctx.Doc),
                res => new PluginCommandOutcome
                {
                    Success = res.Success,
                    ErrorMessage = res.ErrorMessage,
                    Warnings = res.Warnings
                }));

            // 13. export_schedule
            registry.Register(new PluginCommand<ExportScheduleRequest, ExportScheduleResult>(
                "export_schedule",
                isReadOnly: true,
                (ctx, req) => new ExportScheduleHandler().Execute(ctx.App, req, ctx.Doc),
                res => new PluginCommandOutcome
                {
                    Success = res.Success,
                    ErrorMessage = res.ErrorMessage
                }));

            // 14. export_view_dxf
            registry.Register(new PluginCommand<ExportViewDxfRequest, ExportViewDxfResult>(
                "export_view_dxf",
                isReadOnly: true,
                (ctx, req) => new ExportViewDxfHandler().Execute(ctx.App, req, ctx.Doc),
                res => new PluginCommandOutcome
                {
                    Success = res.Success,
                    ErrorMessage = res.ErrorMessage
                }));

            // 15. export_view_image
            registry.Register(new PluginCommand<ExportViewImageRequest, ExportViewImageResult>(
                "export_view_image",
                isReadOnly: true,
                (ctx, req) => new ExportViewImageHandler().Execute(ctx.App, req, ctx.Doc),
                res => new PluginCommandOutcome
                {
                    Success = res.Success,
                    ErrorMessage = res.ErrorMessage
                }));

            // 16. manage_documents
            registry.Register(new PluginCommand<ManageDocumentsRequest, ManageDocumentsResult>(
                "manage_documents",
                isReadOnly: false,
                (ctx, req) =>
                {
                    string action = (req.Action ?? "list").Trim().ToLowerInvariant();
                    if (action != "list")
                    {
                        bool docModifiable = ctx.Doc != null && ctx.Doc.IsModifiable;
                        if (ctx.DryRun || ctx.IsInTransactionOrGroup || docModifiable)
                        {
                            string reason = ctx.DryRun
                                ? "dryRun=true opens an enclosing TransactionGroup that rolls back at the end of the script."
                                : "an open Transaction or TransactionGroup is active.";
                            return new ManageDocumentsResult
                            {
                                Success = false,
                                Action = action,
                                ErrorCode = "DOCUMENT_LIFECYCLE_FORBIDDEN",
                                Message = $"manage_documents action '{action}' is forbidden while {reason} Call manage_documents directly or run execute_csharp without dryRun/transactionName."
                            };
                        }
                    }

                    return new ManageDocumentsHandler().Execute(ctx.App, req);
                },
                res => new PluginCommandOutcome
                {
                    Success = res.Success,
                    ErrorCode = res.ErrorCode,
                    ErrorMessage = res.Success ? null : res.Message,
                    Warnings = res.SuppressedWarnings
                }));

            return registry;
        }

        private static Document RequireDocument(IRevitScriptContext ctx)
        {
            return ctx.Doc ?? throw new InvalidOperationException("No active document in Revit.");
        }
    }
}
