using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Shared.Scripting
{
    public class ScriptToolCallException : InvalidOperationException
    {
        public ScriptToolCallException(
            string toolName,
            string? errorCode,
            string message,
            object? toolResult = null)
            : base(message)
        {
            ToolName = toolName ?? string.Empty;
            ErrorCode = errorCode;
            ToolResult = toolResult;
        }

        public string ToolName { get; }
        public string? ErrorCode { get; }
        public object? ToolResult { get; }
    }

    /// <summary>
    /// In-script facade exposing all Revit-backed model tools inside <c>execute_csharp</c>.
    /// </summary>
    public interface IRevitToolsFacade
    {
        /// <summary>
        /// When false (default), failed tool calls return their result object with Success=false
        /// and record the failure in toolCalls[]. When true, failed calls throw <see cref="ScriptToolCallException"/>.
        /// </summary>
        bool ThrowOnError { get; set; }

        TResult Call<TResult>(string toolName, object? parameters = null);
        object? Call(string toolName, object? parameters = null);

        TResult CallOrThrow<TResult>(string toolName, object? parameters = null);
        object? CallOrThrow(string toolName, object? parameters = null);

        InspectSchemaResult InspectSchema(InspectSchemaRequest? request = null);
        QueryElementsResult QueryElements(QueryElementsRequest? request = null);
        ManageParametersResult ManageParameters(ManageParametersRequest? request = null);
        CreateElementsResult CreateElements(CreateElementsRequest? request = null);
        TransformElementsResult TransformElements(TransformElementsRequest? request = null);
        ManageDimensionsResult ManageDimensions(ManageDimensionsRequest? request = null);
        VisualOverrideResult VisualOverride(VisualOverrideRequest? request = null);
        CheckIntersectionsResult CheckIntersections(CheckIntersectionsRequest? request = null);
        InspectElementGeometryResult InspectElementGeometry(InspectElementGeometryRequest? request = null);
        ManageSelectionResult ManageSelection(ManageSelectionRequest? request = null);
        InspectFamilyResult InspectFamily(InspectFamilyRequest? request = null);
        FamilyParametersResult FamilyParameters(FamilyParametersRequest? request = null);
        ExportScheduleResult ExportSchedule(ExportScheduleRequest? request = null);
        ExportViewDxfResult ExportViewDxf(ExportViewDxfRequest? request = null);
        ExportViewImageResult ExportViewImage(ExportViewImageRequest? request = null);
        ManageDocumentsResult ManageDocuments(ManageDocumentsRequest? request = null);
    }

    /// <summary>
    /// Shared base implementing JSON/anonymous-object parameter conversion and all typed wrappers.
    /// Subclasses only implement <see cref="ExecuteCore"/>.
    /// </summary>
    public abstract class RevitToolsFacadeBase : IRevitToolsFacade
    {
        private static readonly JsonSerializerOptions ConversionJsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };

        public bool ThrowOnError { get; set; }

        public object? Call(string toolName, object? parameters = null)
        {
            return InvokeDynamic(toolName, parameters, throwOnError: ThrowOnError);
        }

        public TResult Call<TResult>(string toolName, object? parameters = null)
        {
            return ConvertResult<TResult>(toolName, InvokeDynamic(toolName, parameters, throwOnError: ThrowOnError));
        }

        public object? CallOrThrow(string toolName, object? parameters = null)
        {
            return InvokeDynamic(toolName, parameters, throwOnError: true);
        }

        public TResult CallOrThrow<TResult>(string toolName, object? parameters = null)
        {
            return ConvertResult<TResult>(toolName, InvokeDynamic(toolName, parameters, throwOnError: true));
        }

        public InspectSchemaResult InspectSchema(InspectSchemaRequest? request = null) =>
            (InspectSchemaResult)ExecuteCore("inspect_schema", request ?? new InspectSchemaRequest(), ThrowOnError)!;

        public QueryElementsResult QueryElements(QueryElementsRequest? request = null) =>
            (QueryElementsResult)ExecuteCore("query_elements", request ?? new QueryElementsRequest(), ThrowOnError)!;

        public ManageParametersResult ManageParameters(ManageParametersRequest? request = null) =>
            (ManageParametersResult)ExecuteCore("manage_parameters", request ?? new ManageParametersRequest(), ThrowOnError)!;

        public CreateElementsResult CreateElements(CreateElementsRequest? request = null) =>
            (CreateElementsResult)ExecuteCore("create_elements", request ?? new CreateElementsRequest(), ThrowOnError)!;

        public TransformElementsResult TransformElements(TransformElementsRequest? request = null) =>
            (TransformElementsResult)ExecuteCore("transform_elements", request ?? new TransformElementsRequest(), ThrowOnError)!;

        public ManageDimensionsResult ManageDimensions(ManageDimensionsRequest? request = null) =>
            (ManageDimensionsResult)ExecuteCore("manage_dimensions", request ?? new ManageDimensionsRequest(), ThrowOnError)!;

        public VisualOverrideResult VisualOverride(VisualOverrideRequest? request = null) =>
            (VisualOverrideResult)ExecuteCore("visual_override", request ?? new VisualOverrideRequest(), ThrowOnError)!;

        public CheckIntersectionsResult CheckIntersections(CheckIntersectionsRequest? request = null) =>
            (CheckIntersectionsResult)ExecuteCore("check_intersections", request ?? new CheckIntersectionsRequest(), ThrowOnError)!;

        public InspectElementGeometryResult InspectElementGeometry(InspectElementGeometryRequest? request = null) =>
            (InspectElementGeometryResult)ExecuteCore("inspect_element_geometry", request ?? new InspectElementGeometryRequest(), ThrowOnError)!;

        public ManageSelectionResult ManageSelection(ManageSelectionRequest? request = null) =>
            (ManageSelectionResult)ExecuteCore("manage_selection", request ?? new ManageSelectionRequest(), ThrowOnError)!;

        public InspectFamilyResult InspectFamily(InspectFamilyRequest? request = null) =>
            (InspectFamilyResult)ExecuteCore("inspect_family", request ?? new InspectFamilyRequest(), ThrowOnError)!;

        public FamilyParametersResult FamilyParameters(FamilyParametersRequest? request = null) =>
            (FamilyParametersResult)ExecuteCore("family_parameters", request ?? new FamilyParametersRequest(), ThrowOnError)!;

        public ExportScheduleResult ExportSchedule(ExportScheduleRequest? request = null) =>
            (ExportScheduleResult)ExecuteCore("export_schedule", request ?? new ExportScheduleRequest(), ThrowOnError)!;

        public ExportViewDxfResult ExportViewDxf(ExportViewDxfRequest? request = null) =>
            (ExportViewDxfResult)ExecuteCore("export_view_dxf", request ?? new ExportViewDxfRequest(), ThrowOnError)!;

        public ExportViewImageResult ExportViewImage(ExportViewImageRequest? request = null) =>
            (ExportViewImageResult)ExecuteCore("export_view_image", request ?? new ExportViewImageRequest(), ThrowOnError)!;

        public ManageDocumentsResult ManageDocuments(ManageDocumentsRequest? request = null) =>
            (ManageDocumentsResult)ExecuteCore("manage_documents", request ?? new ManageDocumentsRequest(), ThrowOnError)!;

        protected abstract object? ExecuteCore(string toolName, object request, bool throwOnError);

        protected virtual bool TryResolveRequestType(string toolName, out Type requestType)
        {
            if (ScriptToolCatalog.TryGet(toolName, out ScriptToolDescriptor? descriptor) && descriptor != null)
            {
                requestType = descriptor.RequestType;
                return true;
            }

            requestType = null!;
            return false;
        }

        private object? InvokeDynamic(string toolName, object? parameters, bool throwOnError)
        {
            if (string.IsNullOrWhiteSpace(toolName))
            {
                throw new ArgumentException("Tool name cannot be empty.", nameof(toolName));
            }

            string normalized = toolName.Trim();
            if (!TryResolveRequestType(normalized, out Type requestType))
            {
                throw new ArgumentException($"Unknown Revit tool '{toolName}'.", nameof(toolName));
            }

            object request;
            try
            {
                request = ConvertRequest(requestType, parameters);
            }
            catch (JsonException ex)
            {
                throw new ArgumentException(
                    $"Invalid parameters for tool '{normalized}': {ex.Message} Call describe_tool(\"{normalized}\") to inspect valid field names.",
                    nameof(parameters),
                    ex);
            }

            return ExecuteCore(normalized, request, throwOnError);
        }

        protected static object ConvertRequest(Type targetType, object? parameters)
        {
            if (targetType == null) throw new ArgumentNullException(nameof(targetType));

            if (parameters == null)
            {
                return Activator.CreateInstance(targetType)
                    ?? throw new InvalidOperationException($"Could not instantiate {targetType.Name}.");
            }

            if (targetType.IsInstanceOfType(parameters))
            {
                return parameters;
            }

            if (parameters is string rawJson)
            {
                return JsonSerializer.Deserialize(rawJson, targetType, ConversionJsonOptions)
                    ?? throw new InvalidOperationException($"Could not deserialize JSON string into {targetType.Name}.");
            }

            if (parameters is JsonElement jsonElement)
            {
                return JsonSerializer.Deserialize(jsonElement.GetRawText(), targetType, ConversionJsonOptions)
                    ?? throw new InvalidOperationException($"Could not deserialize JsonElement into {targetType.Name}.");
            }

            string serialized = JsonSerializer.Serialize(parameters, ConversionJsonOptions);
            return JsonSerializer.Deserialize(serialized, targetType, ConversionJsonOptions)
                ?? throw new InvalidOperationException($"Could not convert parameters into {targetType.Name}.");
        }

        private static TResult ConvertResult<TResult>(string toolName, object? rawResult)
        {
            if (rawResult is TResult typed)
            {
                return typed;
            }

            if (rawResult == null)
            {
                return default!;
            }

            string json = JsonSerializer.Serialize(rawResult, ConversionJsonOptions);
            object? converted = JsonSerializer.Deserialize(json, typeof(TResult), ConversionJsonOptions);
            if (converted is TResult result)
            {
                return result;
            }

            throw new InvalidCastException($"Result of '{toolName}' ({rawResult.GetType().Name}) cannot be converted to {typeof(TResult).Name}.");
        }
    }
}
