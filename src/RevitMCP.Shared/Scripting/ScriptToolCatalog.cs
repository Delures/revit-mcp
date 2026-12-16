using System;
using System.Collections.Generic;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Shared.Scripting
{
    public sealed class ScriptToolDescriptor
    {
        public ScriptToolDescriptor(
            string toolName,
            string facadeMethodName,
            Type requestType,
            Type resultType,
            string cSharpExample)
        {
            ToolName = toolName ?? throw new ArgumentNullException(nameof(toolName));
            FacadeMethodName = facadeMethodName ?? throw new ArgumentNullException(nameof(facadeMethodName));
            RequestType = requestType ?? throw new ArgumentNullException(nameof(requestType));
            ResultType = resultType ?? throw new ArgumentNullException(nameof(resultType));
            CSharpExample = cSharpExample ?? throw new ArgumentNullException(nameof(cSharpExample));
        }

        public string ToolName { get; }
        public string FacadeMethodName { get; }
        public Type RequestType { get; }
        public Type ResultType { get; }
        public string CSharpExample { get; }
    }

    /// <summary>
    /// Authoritative catalog of all Revit-backed model tools exposed through <see cref="IRevitToolsFacade"/>.
    /// </summary>
    public static class ScriptToolCatalog
    {
        private static readonly ScriptToolDescriptor[] Descriptors =
        {
            new ScriptToolDescriptor(
                "inspect_schema",
                nameof(IRevitToolsFacade.InspectSchema),
                typeof(InspectSchemaRequest),
                typeof(InspectSchemaResult),
                "Tools.Call<InspectSchemaResult>(\"inspect_schema\", new { category = \"Walls\", includeParameters = true })"),

            new ScriptToolDescriptor(
                "query_elements",
                nameof(IRevitToolsFacade.QueryElements),
                typeof(QueryElementsRequest),
                typeof(QueryElementsResult),
                "Tools.Call<QueryElementsResult>(\"query_elements\", new { category = \"Walls\", level = \"Level 1\" })"),

            new ScriptToolDescriptor(
                "manage_parameters",
                nameof(IRevitToolsFacade.ManageParameters),
                typeof(ManageParametersRequest),
                typeof(ManageParametersResult),
                "Tools.Call<ManageParametersResult>(\"manage_parameters\", new { action = \"set\", elementIds = ids, parameters = new[] { new { builtInName = \"ALL_MODEL_INSTANCE_COMMENTS\", value = \"Done\" } } })"),

            new ScriptToolDescriptor(
                "create_elements",
                nameof(IRevitToolsFacade.CreateElements),
                typeof(CreateElementsRequest),
                typeof(CreateElementsResult),
                "Tools.Call<CreateElementsResult>(\"create_elements\", new { action = \"wall\", wall = new { startPoint = new { x = 0, y = 0, z = 0 }, endPoint = new { x = 3000, y = 0, z = 0 }, levelId = levelId, height = 3000 } })"),

            new ScriptToolDescriptor(
                "transform_elements",
                nameof(IRevitToolsFacade.TransformElements),
                typeof(TransformElementsRequest),
                typeof(TransformElementsResult),
                "Tools.Call<TransformElementsResult>(\"transform_elements\", new { action = \"move\", elementIds = ids, translation = new { x = 1000, y = 0, z = 0 } })"),

            new ScriptToolDescriptor(
                "manage_dimensions",
                nameof(IRevitToolsFacade.ManageDimensions),
                typeof(ManageDimensionsRequest),
                typeof(ManageDimensionsResult),
                "Tools.Call<ManageDimensionsResult>(\"manage_dimensions\", new { action = \"inspect\" })"),

            new ScriptToolDescriptor(
                "visual_override",
                nameof(IRevitToolsFacade.VisualOverride),
                typeof(VisualOverrideRequest),
                typeof(VisualOverrideResult),
                "Tools.Call<VisualOverrideResult>(\"visual_override\", new { action = \"override_graphics\", elementIds = ids, color = new { r = 255, g = 0, b = 0 } })"),

            new ScriptToolDescriptor(
                "check_intersections",
                nameof(IRevitToolsFacade.CheckIntersections),
                typeof(CheckIntersectionsRequest),
                typeof(CheckIntersectionsResult),
                "Tools.Call<CheckIntersectionsResult>(\"check_intersections\", new { mode = \"matrix\", sourceCategories = new[] { \"Walls\" }, targetCategories = new[] { \"Pipes\" } })"),

            new ScriptToolDescriptor(
                "inspect_element_geometry",
                nameof(IRevitToolsFacade.InspectElementGeometry),
                typeof(InspectElementGeometryRequest),
                typeof(InspectElementGeometryResult),
                "Tools.Call<InspectElementGeometryResult>(\"inspect_element_geometry\", new { elementId = id })"),

            new ScriptToolDescriptor(
                "manage_selection",
                nameof(IRevitToolsFacade.ManageSelection),
                typeof(ManageSelectionRequest),
                typeof(ManageSelectionResult),
                "Tools.Call<ManageSelectionResult>(\"manage_selection\", new { action = \"set\", elementIds = ids })"),

            new ScriptToolDescriptor(
                "inspect_family",
                nameof(IRevitToolsFacade.InspectFamily),
                typeof(InspectFamilyRequest),
                typeof(InspectFamilyResult),
                "Tools.Call<InspectFamilyResult>(\"inspect_family\", new { sections = new[] { \"parameters\", \"types\" } })"),

            new ScriptToolDescriptor(
                "family_parameters",
                nameof(IRevitToolsFacade.FamilyParameters),
                typeof(FamilyParametersRequest),
                typeof(FamilyParametersResult),
                "Tools.Call<FamilyParametersResult>(\"family_parameters\", new { action = \"list\" })"),

            new ScriptToolDescriptor(
                "export_schedule",
                nameof(IRevitToolsFacade.ExportSchedule),
                typeof(ExportScheduleRequest),
                typeof(ExportScheduleResult),
                "Tools.Call<ExportScheduleResult>(\"export_schedule\", new { action = \"list\" })"),

            new ScriptToolDescriptor(
                "export_view_dxf",
                nameof(IRevitToolsFacade.ExportViewDxf),
                typeof(ExportViewDxfRequest),
                typeof(ExportViewDxfResult),
                "Tools.Call<ExportViewDxfResult>(\"export_view_dxf\", new { viewId = viewId })"),

            new ScriptToolDescriptor(
                "export_view_image",
                nameof(IRevitToolsFacade.ExportViewImage),
                typeof(ExportViewImageRequest),
                typeof(ExportViewImageResult),
                "Tools.Call<ExportViewImageResult>(\"export_view_image\", new { viewId = viewId, pixelSize = 1024 })"),

            new ScriptToolDescriptor(
                "manage_documents",
                nameof(IRevitToolsFacade.ManageDocuments),
                typeof(ManageDocumentsRequest),
                typeof(ManageDocumentsResult),
                "Tools.Call<ManageDocumentsResult>(\"manage_documents\", new { action = \"list\" })")
        };

        private static readonly Dictionary<string, ScriptToolDescriptor> ByName = BuildLookup();

        public static IReadOnlyList<ScriptToolDescriptor> All => Descriptors;

        public static bool TryGet(string? toolName, out ScriptToolDescriptor? descriptor)
        {
            if (string.IsNullOrWhiteSpace(toolName))
            {
                descriptor = null;
                return false;
            }

            return ByName.TryGetValue(toolName!.Trim(), out descriptor);
        }

        private static Dictionary<string, ScriptToolDescriptor> BuildLookup()
        {
            var dict = new Dictionary<string, ScriptToolDescriptor>(StringComparer.OrdinalIgnoreCase);
            foreach (ScriptToolDescriptor d in Descriptors)
            {
                dict[d.ToolName] = d;
            }
            return dict;
        }
    }
}
