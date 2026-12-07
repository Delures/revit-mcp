using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared.Introspection;
using RevitMCP.Shared.Ipc;
using RevitMCP.Shared.Protocol;

namespace RevitMCP.Plugin.Ipc.Handlers
{
    /// <summary>
    /// Read-only API introspection over the Revit assemblies loaded in this process.
    /// It never executes Revit API members, so it does not need an idle UI or an open document.
    /// </summary>
    public class RevitApiLookupIpcHandler : IIpcHandler
    {
        private static readonly object CatalogLock = new object();
        private static readonly HashSet<string> RevitAssemblyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "RevitAPI",
            "RevitAPIUI",
            "RevitAPIFoundation",
            "RevitAPIIFC",
            "RevitAPISteel",
            "RevitAPIExtData"
        };

        private static RevitApiCatalog? _catalog;
        private static string _catalogVersion = string.Empty;

        private readonly IpcContext _context;

        public RevitApiLookupIpcHandler(IpcContext context)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
        }

        public string Method => "revit_api_lookup";

        public bool RequiresIdleUi => false;

        public Task<JsonRpcResponse> HandleAsync(JsonRpcRequest request, CancellationToken cancellationToken)
        {
            if (!IpcRequestHelper.TryParseParams<ApiLookupRequest>(request, Method, out var lookup, out var errorResponse))
            {
                return Task.FromResult(errorResponse!);
            }

            if (lookup == null || string.IsNullOrWhiteSpace(lookup.Query))
            {
                return Task.FromResult(JsonRpcResponse.CreateError(
                    request.Id,
                    JsonRpcErrorCodes.InvalidParams,
                    "Query is required for revit_api_lookup."));
            }

            try
            {
                var session = _context.SessionInfoProvider();
                var catalog = GetCatalog(session.RevitVersion);
                ApiLookupResult result = catalog.Lookup(lookup);
                return Task.FromResult(JsonRpcResponse.Success(request.Id, result));
            }
            catch (Exception ex)
            {
                return Task.FromResult(JsonRpcResponse.CreateError(
                    request.Id,
                    JsonRpcErrorCodes.InternalError,
                    "revit_api_lookup failed: " + ex.Message));
            }
        }

        private static RevitApiCatalog GetCatalog(string revitVersion)
        {
            lock (CatalogLock)
            {
                if (_catalog != null && string.Equals(_catalogVersion, revitVersion, StringComparison.Ordinal))
                {
                    return _catalog;
                }

                Assembly[] assemblies = GetRevitApiAssemblies();
                var xmlPaths = new List<string>();

                foreach (Assembly assembly in assemblies)
                {
                    try
                    {
                        string? location = assembly.Location;
                        if (string.IsNullOrWhiteSpace(location))
                        {
                            continue;
                        }

                        string xmlPath = Path.ChangeExtension(location, ".xml");
                        if (File.Exists(xmlPath))
                        {
                            xmlPaths.Add(xmlPath);
                        }
                    }
                    catch
                    {
                        // An assembly without a usable location simply contributes no XML docs.
                    }
                }

                _catalog = new RevitApiCatalog(assemblies, xmlPaths, revitVersion);
                _catalogVersion = revitVersion;
                return _catalog;
            }
        }

        private static Assembly[] GetRevitApiAssemblies()
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => RevitAssemblyNames.Contains(a.GetName().Name ?? string.Empty))
                .GroupBy(a => a.GetName().Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();

            if (assemblies.Count == 0)
            {
                throw new InvalidOperationException("Revit API assemblies are not loaded in this process.");
            }

            return assemblies.ToArray();
        }
    }
}
