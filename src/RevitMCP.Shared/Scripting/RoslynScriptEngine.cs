using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

#if NET8_0_OR_GREATER
using System.Runtime.Loader;
#endif

namespace RevitMCP.Shared.Scripting
{
    public class RoslynScriptEngine
    {
#if !NET8_0_OR_GREATER
        private static readonly ConcurrentDictionary<string, MethodInfo> _cachedMethods = new ConcurrentDictionary<string, MethodInfo>();
#endif

        public ExecuteScriptResult Execute(
            string rawCode,
            IScriptExecutionContext context,
            Dictionary<string, object>? arguments = null,
            string? sourcePath = null)
        {
            var sw = Stopwatch.StartNew();
            var result = new ExecuteScriptResult
            {
                ScriptPath = string.IsNullOrWhiteSpace(sourcePath) ? null : sourcePath
            };

            try
            {
                string completeCode = PrepareSourceCode(rawCode, sourcePath);
                MethodInfo runMethod = CompileOrGetMethod(completeCode, sourcePath);

                object? returnValue = runMethod.Invoke(null, new object?[] { context, arguments });

                sw.Stop();
                result.Success = true;
                result.ReturnValue = returnValue;
                result.ExecutionTimeMs = sw.ElapsedMilliseconds;
                AttachContextDiagnostics(result, context, includeAffectedElements: true);
            }
            catch (TargetInvocationException ex)
            {
                sw.Stop();
                Exception inner = ex.InnerException ?? ex;
                result.Success = false;
                result.ErrorCode = "SCRIPT_EXECUTION_ERROR";
                result.ErrorMessage = $"{inner.GetType().Name}: {inner.Message}\n{inner.StackTrace}";
                result.ExecutionTimeMs = sw.ElapsedMilliseconds;
                AttachContextDiagnostics(result, context, includeAffectedElements: false);
            }
            catch (RoslynCompilationException ex)
            {
                sw.Stop();
                result.Success = false;
                result.ErrorCode = "SCRIPT_COMPILATION_ERROR";
                result.ErrorMessage = ex.Message;
                result.ExecutionTimeMs = sw.ElapsedMilliseconds;
            }
            catch (Exception ex)
            {
                sw.Stop();
                result.Success = false;
                result.ErrorCode = "SCRIPT_INTERNAL_ERROR";
                result.ErrorMessage = $"{ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}";
                result.ExecutionTimeMs = sw.ElapsedMilliseconds;
            }

            return result;
        }

        private static void AttachContextDiagnostics(
            ExecuteScriptResult result,
            IScriptExecutionContext context,
            bool includeAffectedElements)
        {
            result.ConsoleOutput = string.Join(Environment.NewLine, context.GetLogs());

            if (includeAffectedElements)
            {
                result.AffectedElementIds = new List<long>(context.GetAffectedElementIds());
            }

            var warnings = context.GetWarnings();
            if (warnings.Count > 0) result.Warnings = new List<WarningRecord>(warnings);

            var dialogs = context.GetCapturedDialogs();
            if (dialogs.Count > 0) result.CapturedDialogs = new List<CapturedDialogRecord>(dialogs);

            if (context is IScriptToolAwareContext toolAware)
            {
                var toolCalls = toolAware.GetToolCalls();
                if (toolCalls.Count > 0)
                {
                    result.ToolCalls = new List<ScriptToolCallRecord>(toolCalls);
                }

                var images = toolAware.GetImages();
                if (images.Count > 0)
                {
                    result.Images = new List<ScriptImageRecord>(images);
                }
            }
        }

        private static string PrepareSourceCode(string rawCode, string? sourcePath = null)
        {
            if (rawCode.Contains("class ") && rawCode.Contains("Run("))
            {
                return rawCode;
            }

            string lineLabel = string.IsNullOrWhiteSpace(sourcePath)
                ? "script.cs"
                : sourcePath!.Replace("\"", string.Empty);

            var loadedAssemblies = AppDomain.CurrentDomain.GetAssemblies();
            bool hasRevitApi = loadedAssemblies.Any(a => string.Equals(a.GetName().Name, "RevitAPI", StringComparison.OrdinalIgnoreCase));
            bool hasPluginContext = hasRevitApi && loadedAssemblies.Any(a => string.Equals(a.GetName().Name, "RevitMCP.Plugin", StringComparison.OrdinalIgnoreCase));
            string contextTypeName = hasPluginContext ? "IRevitScriptContext" : "IScriptExecutionContext";

            var rawLines = rawCode.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
            var customUsings = new List<(int LineNumber, string Directive)>();
            var bodyLines = new List<string>(rawLines.Length);

            for (int i = 0; i < rawLines.Length; i++)
            {
                string line = rawLines[i];
                string trimmed = line.Trim();
                if (trimmed.StartsWith("using ") && trimmed.EndsWith(";") && !trimmed.Contains("(") && !trimmed.Contains("="))
                {
                    customUsings.Add((i + 1, trimmed));
                    // Preserve 1-to-1 line numbering between the original script and Execute() body.
                    bodyLines.Add(string.Empty);
                }
                else
                {
                    bodyLines.Add(line);
                }
            }

            var sb = new StringBuilder();
            sb.AppendLine("using System;");
            sb.AppendLine("using System.IO;");
            sb.AppendLine("using System.Linq;");
            sb.AppendLine("using System.Collections;");
            sb.AppendLine("using System.Collections.Generic;");
            sb.AppendLine("using System.Text;");
            sb.AppendLine("using System.Diagnostics;");
            sb.AppendLine("using System.Text.Json;");
            sb.AppendLine("using RevitMCP.Shared.Commands;");
            sb.AppendLine("using RevitMCP.Shared.Scripting;");

            if (hasRevitApi)
            {
                sb.AppendLine("using Autodesk.Revit.DB;");
                sb.AppendLine("using Autodesk.Revit.UI;");
                sb.AppendLine("using Autodesk.Revit.ApplicationServices;");
                sb.AppendLine("using Autodesk.Revit.DB.Architecture;");
                sb.AppendLine("using Autodesk.Revit.DB.Structure;");
                sb.AppendLine("using Autodesk.Revit.DB.Mechanical;");
                sb.AppendLine("using Autodesk.Revit.DB.Plumbing;");
                sb.AppendLine("using Autodesk.Revit.DB.Electrical;");
                if (hasPluginContext)
                {
                    sb.AppendLine("using RevitMCP.Plugin.Scripting;");
                }
            }

            if (customUsings.Count > 0)
            {
                foreach (var u in customUsings)
                {
                    sb.AppendLine($"#line {u.LineNumber} \"{lineLabel}\"");
                    sb.AppendLine(u.Directive);
                }
                sb.AppendLine("#line default");
            }

            sb.AppendLine();
            sb.AppendLine("namespace RevitMCP.Dynamic");
            sb.AppendLine("{");
            sb.AppendLine("    public class ScriptHost");
            sb.AppendLine("    {");
            sb.AppendLine($"        public {contextTypeName} Context {{ get; set; }} = null!;");
            sb.AppendLine("        public Dictionary<string, object>? Args { get; set; }");
            sb.AppendLine($"        public {contextTypeName} context => Context;");
            sb.AppendLine("        public Dictionary<string, object>? args => Args;");
            sb.AppendLine("        public IRevitToolsFacade Tools => (Context as IScriptToolAwareContext)?.Tools");
            sb.AppendLine("            ?? throw new InvalidOperationException(\"Tools facade is not available in this script context.\");");
            sb.AppendLine();
            if (hasPluginContext)
            {
                sb.AppendLine("        public UIApplication App => Context.App;");
                sb.AppendLine("        public UIApplication UIApplication => Context.App;");
                sb.AppendLine("        public UIDocument? UIDoc => Context.UIDoc;");
                sb.AppendLine("        public UIDocument? UIDocument => Context.UIDoc;");
                sb.AppendLine("        public Document? Doc => Context.Doc;");
                sb.AppendLine("        public Document? Document => Context.Doc;");
                sb.AppendLine("        public void UseDocument(Document? doc) => Context.UseDocument(doc);");
                sb.AppendLine("        public void AddAffectedElements(IEnumerable<long> elementIds) => Context.AddAffectedElements(elementIds);");
                sb.AppendLine("        public void AddAffectedElements(IEnumerable<ElementId> elementIds) => Context.AddAffectedElements(elementIds);");
                sb.AppendLine("        public T WithTransaction<T>(string name, Func<T> action) => Context.WithTransaction(name, action);");
                sb.AppendLine("        public void WithTransaction(string name, Action action) => Context.WithTransaction(name, action);");
                sb.AppendLine("        public T WithTransaction<T>(Func<T> action) => Context.WithTransaction(action);");
                sb.AppendLine("        public void WithTransaction(Action action) => Context.WithTransaction(action);");
                sb.AppendLine("        public T WithTransactionGroup<T>(string name, Func<T> action) => Context.WithTransactionGroup(name, action);");
                sb.AppendLine("        public void WithTransactionGroup(string name, Action action) => Context.WithTransactionGroup(name, action);");
            }
            sb.AppendLine("        public void Print(object? msg) => Context.Print(msg?.ToString() ?? \"\");");
            sb.AppendLine("        public void Log(object? msg) => Context.Print(msg?.ToString() ?? \"\");");
            sb.AppendLine();
            sb.AppendLine("        public object? Execute()");
            sb.AppendLine("        {");
            sb.AppendLine($"#line 1 \"{lineLabel}\"");
            sb.AppendLine(string.Join(Environment.NewLine, bodyLines));
            sb.AppendLine("#line default");
            sb.AppendLine("#line hidden");
            sb.AppendLine("            return null;");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    public static class DynamicScript");
            sb.AppendLine("    {");
            sb.AppendLine($"        public static object? Run({contextTypeName} context, Dictionary<string, object>? args)");
            sb.AppendLine("        {");
            sb.AppendLine("            var host = new ScriptHost { Context = context, Args = args };");
            sb.AppendLine("            return host.Execute();");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine("}");

            return sb.ToString();
        }

        private static MethodInfo CompileOrGetMethod(string sourceCode, string? sourcePath = null)
        {
#if !NET8_0_OR_GREATER
            string hash = ComputeSha256(sourceCode);
            if (_cachedMethods.TryGetValue(hash, out var cachedMethod))
            {
                return cachedMethod;
            }
#endif

            string treePath = string.IsNullOrWhiteSpace(sourcePath) ? "script.cs" : sourcePath!;
            SyntaxTree syntaxTree = CSharpSyntaxTree.ParseText(sourceCode, path: treePath, encoding: Encoding.UTF8);
            string assemblyName = $"RevitMCP_Script_{Guid.NewGuid():N}";

            var references = new List<MetadataReference>();
            var addedAssemblyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var addedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Ensure fundamental runtime references are always present
            var coreAssemblies = new[]
            {
                typeof(object).Assembly,
                typeof(Console).Assembly,
                typeof(Enumerable).Assembly,
                typeof(IScriptExecutionContext).Assembly,
                typeof(Microsoft.CSharp.RuntimeBinder.Binder).Assembly,
                typeof(System.Text.Json.JsonSerializer).Assembly
            };

            foreach (var asm in coreAssemblies)
            {
                TryAddReference(asm, references, addedAssemblyNames, addedPaths, requireAllowlist: false);
            }

            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                TryAddReference(assembly, references, addedAssemblyNames, addedPaths, requireAllowlist: true);
            }

            var specificDiagnostics = new Dictionary<string, ReportDiagnostic>
            {
                { "CS0122", ReportDiagnostic.Suppress },
                { "CS0433", ReportDiagnostic.Suppress }
            };

            var compilationOptions = new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release,
                assemblyIdentityComparer: DesktopAssemblyIdentityComparer.Default)
                .WithSpecificDiagnosticOptions(specificDiagnostics);

            var compilation = CSharpCompilation.Create(
                assemblyName,
                new[] { syntaxTree },
                references,
                compilationOptions);

            using (var peStreamOut = new MemoryStream())
            using (var pdbStreamOut = new MemoryStream())
            {
                var emitOptions = new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb);
                EmitResult emitResult = compilation.Emit(peStreamOut, pdbStreamOut, options: emitOptions);

                if (!emitResult.Success)
                {
                    var failures = emitResult.Diagnostics
                        .Where(diagnostic => diagnostic.IsWarningAsError || diagnostic.Severity == DiagnosticSeverity.Error)
                        .Select(d =>
                        {
                            var span = d.Location.GetMappedLineSpan();
                            int line = span.StartLinePosition.Line + 1;
                            int col = span.StartLinePosition.Character + 1;
                            string filePrefix = string.IsNullOrEmpty(span.Path) ? string.Empty : $"{span.Path}:";
                            return $"{d.Id} [{filePrefix}line {line}, col {col}]: {d.GetMessage()}";
                        });

                    string errorList = string.Join(Environment.NewLine, failures);
                    throw new RoslynCompilationException($"Compilation failed:\n{errorList}");
                }

                byte[] peBytes = peStreamOut.ToArray();
                byte[] pdbBytes = pdbStreamOut.ToArray();

#if NET8_0_OR_GREATER
                var alc = new CollectibleAssemblyLoadContext(assemblyName);
                using var peStream = new MemoryStream(peBytes);
                using var pdbStream = new MemoryStream(pdbBytes);
                Assembly loadedAssembly = alc.LoadFromStream(peStream, pdbStream);
#else
                Assembly loadedAssembly;
                try
                {
                    loadedAssembly = Assembly.Load(peBytes, pdbBytes);
                }
                catch
                {
                    loadedAssembly = Assembly.Load(peBytes);
                }
#endif

                Type? scriptType = loadedAssembly.GetType("RevitMCP.Dynamic.DynamicScript") ??
                                   loadedAssembly.GetTypes().FirstOrDefault(t => t.GetMethod("Run") != null);

                if (scriptType == null)
                {
                    throw new InvalidOperationException("Could not find class 'DynamicScript' or a class with 'Run' method.");
                }

                MethodInfo? runMethod = scriptType.GetMethod("Run", BindingFlags.Public | BindingFlags.Static);
                if (runMethod == null)
                {
                    throw new InvalidOperationException("Could not find public static 'Run' method.");
                }

#if !NET8_0_OR_GREATER
                _cachedMethods.TryAdd(hash, runMethod);
#endif

                return runMethod;
            }
        }

        private static void TryAddReference(
            Assembly assembly,
            List<MetadataReference> references,
            HashSet<string> addedAssemblyNames,
            HashSet<string> addedPaths,
            bool requireAllowlist)
        {
            try
            {
                if (assembly.IsDynamic || string.IsNullOrWhiteSpace(assembly.Location))
                {
                    return;
                }

                string? simpleName = assembly.GetName().Name;
                if (string.IsNullOrWhiteSpace(simpleName))
                {
                    return;
                }

                if (requireAllowlist && !IsAllowedScriptReference(simpleName))
                {
                    return;
                }

                if (!addedAssemblyNames.Add(simpleName!) || !addedPaths.Add(assembly.Location))
                {
                    return;
                }

                references.Add(MetadataReference.CreateFromFile(assembly.Location));
            }
            catch
            {
                // Ignore inaccessible assemblies
            }
        }

        public static bool IsAllowedScriptReference(string? simpleAssemblyName)
        {
            if (string.IsNullOrWhiteSpace(simpleAssemblyName))
            {
                return false;
            }

            string name = simpleAssemblyName!.Trim();

            if (name.Equals("mscorlib", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("netstandard", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("System", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Microsoft.CSharp", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("WindowsBase", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("PresentationCore", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("PresentationFramework", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("AdWindows", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("RevitAPI", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("RevitMCP.", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Newtonsoft.Json", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        private static string ComputeSha256(string input)
        {
            using var sha256 = SHA256.Create();
            byte[] bytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(input));
            return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
        }
    }

#if NET8_0_OR_GREATER
    public class CollectibleAssemblyLoadContext : AssemblyLoadContext
    {
        public CollectibleAssemblyLoadContext(string name) : base(name, isCollectible: true)
        {
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            return null; // Resolve from default context
        }
    }
#endif

    public class RoslynCompilationException : Exception
    {
        public RoslynCompilationException(string message) : base(message)
        {
        }
    }
}
