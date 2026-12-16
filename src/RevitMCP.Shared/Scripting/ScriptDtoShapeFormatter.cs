using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json.Serialization;

namespace RevitMCP.Shared.Scripting
{
    /// <summary>
    /// Formats compact C# DTO property summaries (including nested shared DTOs) for <c>describe_tool</c>,
    /// so models see exact request/result field names and nested C# type names without guessing.
    /// </summary>
    public static class ScriptDtoShapeFormatter
    {
        public static Dictionary<string, string> DescribeTypeGraph(Type rootType, int maxDepth = 3)
        {
            if (rootType == null) throw new ArgumentNullException(nameof(rootType));

            var shapes = new Dictionary<string, string>(StringComparer.Ordinal);
            var visited = new HashSet<Type>();
            DescribeRecursive(rootType, depth: 0, maxDepth, visited, shapes);
            return shapes;
        }

        private static void DescribeRecursive(
            Type type,
            int depth,
            int maxDepth,
            HashSet<Type> visited,
            Dictionary<string, string> shapes)
        {
            if (!IsInspectableDto(type) || !visited.Add(type))
            {
                return;
            }

            PropertyInfo[] props = type
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
                .ToArray();

            var parts = new List<string>(props.Length);
            var nestedTypes = new List<Type>();

            foreach (PropertyInfo prop in props)
            {
                JsonIgnoreAttribute? ignoreAttr = prop.GetCustomAttribute<JsonIgnoreAttribute>();
                if (ignoreAttr != null && ignoreAttr.Condition == JsonIgnoreCondition.Always)
                {
                    continue;
                }

                string typeDisplay = FormatTypeName(prop.PropertyType, nestedTypes);
                JsonPropertyNameAttribute? jsonAttr = prop.GetCustomAttribute<JsonPropertyNameAttribute>();
                string displayName = jsonAttr != null && !string.Equals(jsonAttr.Name, prop.Name, StringComparison.OrdinalIgnoreCase)
                    ? $"{prop.Name} (json: {jsonAttr.Name})"
                    : prop.Name;
                parts.Add($"{displayName}: {typeDisplay}");
            }

            shapes[type.Name] = "{ " + string.Join(", ", parts) + " }";

            if (depth >= maxDepth)
            {
                return;
            }

            foreach (Type nested in nestedTypes)
            {
                DescribeRecursive(nested, depth + 1, maxDepth, visited, shapes);
            }
        }

        private static string FormatTypeName(Type type, List<Type> nestedTypes)
        {
            Type? underlying = Nullable.GetUnderlyingType(type);
            if (underlying != null)
            {
                return FormatTypeName(underlying, nestedTypes) + "?";
            }

            if (type == typeof(string)) return "string";
            if (type == typeof(bool)) return "bool";
            if (type == typeof(byte)) return "byte";
            if (type == typeof(int)) return "int";
            if (type == typeof(long)) return "long";
            if (type == typeof(double)) return "double";
            if (type == typeof(float)) return "float";
            if (type == typeof(decimal)) return "decimal";
            if (type == typeof(object)) return "object";

            if (type.IsArray)
            {
                Type elem = type.GetElementType()!;
                return FormatTypeName(elem, nestedTypes) + "[]";
            }

            if (type.IsGenericType)
            {
                Type genericDef = type.GetGenericTypeDefinition();
                Type[] args = type.GetGenericArguments();

                if (genericDef == typeof(List<>) ||
                    genericDef == typeof(IList<>) ||
                    genericDef == typeof(IReadOnlyList<>) ||
                    genericDef == typeof(IEnumerable<>) ||
                    genericDef == typeof(ICollection<>))
                {
                    return $"List<{FormatTypeName(args[0], nestedTypes)}>";
                }

                if (genericDef == typeof(Dictionary<,>) || genericDef == typeof(IDictionary<,>))
                {
                    return $"Dictionary<{FormatTypeName(args[0], nestedTypes)}, {FormatTypeName(args[1], nestedTypes)}>";
                }
            }

            if (IsInspectableDto(type))
            {
                nestedTypes.Add(type);
            }

            return type.Name;
        }

        private static bool IsInspectableDto(Type type)
        {
            if (type == null || type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(object) || type == typeof(DateTime))
            {
                return false;
            }

            if (typeof(IEnumerable).IsAssignableFrom(type))
            {
                return false;
            }

            string ns = type.Namespace ?? string.Empty;
            return ns.StartsWith("RevitMCP.Shared", StringComparison.Ordinal);
        }
    }
}
