using System;
using System.Collections.Generic;
using System.Reflection;
using Autodesk.Revit.DB;

namespace RevitMCP.Plugin.Commands
{
    // Data type and parameter group resolution.
    // No hand-written lists: everything is enumerated from the running Revit assembly
    // (ParameterType enum before 2022, ForgeTypeId spec/group constants from 2022 on).

#if REVIT_2019 || REVIT_2020 || REVIT_2021
    internal static class FamilyDataTypeCatalog
    {
        private static readonly object Gate = new object();
        private static Dictionary<string, ParameterType>? _index;

        public static bool TryResolve(string? input, out ParameterType dataType)
        {
            dataType = ParameterType.Invalid;
            if (string.IsNullOrWhiteSpace(input)) return false;

            Dictionary<string, ParameterType> index = GetIndex();
            string key = input!.Trim();
            if (index.TryGetValue(key, out dataType)) return true;

            // tolerate "spec.length" / "autodesk.spec:spec.length-1.0.0" style names
            int dot = key.LastIndexOf('.');
            if (dot >= 0 && dot + 1 < key.Length && index.TryGetValue(key.Substring(dot + 1), out dataType)) return true;

            return false;
        }

        public static List<string> ListCanonicalNames()
        {
            var names = new List<string>();
            foreach (ParameterType value in Enum.GetValues(typeof(ParameterType)))
            {
                if (value == ParameterType.Invalid) continue;
                names.Add(value.ToString());
            }
            names.Sort(StringComparer.OrdinalIgnoreCase);
            return names;
        }

        private static Dictionary<string, ParameterType> GetIndex()
        {
            lock (Gate)
            {
                if (_index == null) _index = BuildIndex();
                return _index;
            }
        }

        private static Dictionary<string, ParameterType> BuildIndex()
        {
            var map = new Dictionary<string, ParameterType>(StringComparer.OrdinalIgnoreCase);
            foreach (ParameterType value in Enum.GetValues(typeof(ParameterType)))
            {
                if (value == ParameterType.Invalid) continue;

                Add(map, value.ToString(), value);
                try { Add(map, LabelUtils.GetLabelFor(value), value); } catch { }
            }
            return map;
        }

        private static void Add(Dictionary<string, ParameterType> map, string? key, ParameterType value)
        {
            if (string.IsNullOrWhiteSpace(key)) return;
            if (!map.ContainsKey(key!)) map[key!] = value;
        }
    }

    internal static class FamilyGroupCatalog
    {
        private static readonly object Gate = new object();
        private static Dictionary<string, BuiltInParameterGroup>? _index;

        public static BuiltInParameterGroup Resolve(string? input)
        {
            if (string.IsNullOrWhiteSpace(input)) return BuiltInParameterGroup.PG_DATA;

            Dictionary<string, BuiltInParameterGroup> index = GetIndex();
            string key = input!.Trim();
            if (index.TryGetValue(key, out var group)) return group;

            string stripped = key.StartsWith("PG_", StringComparison.OrdinalIgnoreCase) ? key.Substring(3) : key;
            if (index.TryGetValue(stripped, out group)) return group;

            throw new InvalidOperationException($"Unknown parameter group '{input}'. Examples: Data, Geometry, IdentityData, Constraints.");
        }

        public static List<string> ListCanonicalNames()
        {
            var names = new List<string>();
            foreach (BuiltInParameterGroup value in Enum.GetValues(typeof(BuiltInParameterGroup)))
            {
                names.Add(value.ToString());
            }
            names.Sort(StringComparer.OrdinalIgnoreCase);
            return names;
        }

        private static Dictionary<string, BuiltInParameterGroup> GetIndex()
        {
            lock (Gate)
            {
                if (_index == null) _index = BuildIndex();
                return _index;
            }
        }

        private static Dictionary<string, BuiltInParameterGroup> BuildIndex()
        {
            var map = new Dictionary<string, BuiltInParameterGroup>(StringComparer.OrdinalIgnoreCase);
            foreach (BuiltInParameterGroup value in Enum.GetValues(typeof(BuiltInParameterGroup)))
            {
                Add(map, value.ToString(), value);

                string name = value.ToString();
                if (name.StartsWith("PG_", StringComparison.OrdinalIgnoreCase))
                {
                    Add(map, name.Substring(3), value);
                }

                try { Add(map, LabelUtils.GetLabelFor(value), value); } catch { }
            }
            return map;
        }

        private static void Add(Dictionary<string, BuiltInParameterGroup> map, string? key, BuiltInParameterGroup value)
        {
            if (string.IsNullOrWhiteSpace(key)) return;
            if (!map.ContainsKey(key!)) map[key!] = value;
        }
    }
#else
    internal static class FamilyDataTypeCatalog
    {
        private static readonly object Gate = new object();
        private static Dictionary<string, ForgeTypeId>? _index;
        private static List<string>? _canonical;

        public static bool TryResolve(string? input, out ForgeTypeId dataType)
        {
            dataType = null!;
            if (string.IsNullOrWhiteSpace(input)) return false;

            Dictionary<string, ForgeTypeId> index = GetIndex();
            string key = input!.Trim();
            if (index.TryGetValue(key, out dataType!)) return true;

            int dot = key.LastIndexOf('.');
            if (dot >= 0 && dot + 1 < key.Length && index.TryGetValue(key.Substring(dot + 1), out dataType!)) return true;

            return false;
        }

        public static List<string> ListCanonicalNames()
        {
            GetIndex();
            return _canonical ?? new List<string>();
        }

        private static Dictionary<string, ForgeTypeId> GetIndex()
        {
            lock (Gate)
            {
                if (_index == null)
                {
                    _index = BuildIndex(out _canonical);
                }
                return _index;
            }
        }

        private static Dictionary<string, ForgeTypeId> BuildIndex(out List<string> canonical)
        {
            var map = new Dictionary<string, ForgeTypeId>(StringComparer.OrdinalIgnoreCase);
            canonical = new List<string>();

            // 1. Named spec properties: SpecTypeId.Length, SpecTypeId.Number and the nested
            //    classes (SpecTypeId.String.Text, SpecTypeId.Boolean.YesNo, ...).
            //    Property names are the canonical English aliases an agent can pass as 'dataType'.
            AddOwnerProperties(map, canonical, typeof(SpecTypeId));
            foreach (Type nested in typeof(SpecTypeId).GetNestedTypes(BindingFlags.Public))
            {
                AddOwnerProperties(map, canonical, nested);
            }

            // 2. Every measurable spec the running Revit version reports, including specs that
            //    have no named property. Their localized labels become aliases.
            try
            {
                foreach (ForgeTypeId spec in UnitUtils.GetAllMeasurableSpecs())
                {
                    string name = string.Empty;
                    try { name = LabelUtils.GetLabelForSpec(spec); } catch { }
                    AddSpec(map, canonical, name, spec);
                }
            }
            catch { }

            canonical.Sort(StringComparer.OrdinalIgnoreCase);
            return map;
        }

        private static void AddOwnerProperties(
            Dictionary<string, ForgeTypeId> map,
            List<string> canonical,
            Type owner)
        {
            foreach (PropertyInfo property in owner.GetProperties(BindingFlags.Public | BindingFlags.Static))
            {
                if (property.PropertyType != typeof(ForgeTypeId) || property.GetIndexParameters().Length != 0) continue;

                ForgeTypeId? spec;
                try { spec = (ForgeTypeId?)property.GetValue(null); } catch { continue; }
                if (spec == null) continue;

                AddSpec(map, canonical, property.Name, spec);
            }
        }

        private static void AddSpec(
            Dictionary<string, ForgeTypeId> map,
            List<string> canonical,
            string? canonicalName,
            ForgeTypeId spec)
        {
            string? typeId = null;
            try { typeId = spec.TypeId; } catch { }

            if (!string.IsNullOrWhiteSpace(canonicalName) && !map.ContainsKey(canonicalName!))
            {
                map[canonicalName!] = spec;
                canonical.Add(canonicalName!);
            }

            if (!string.IsNullOrWhiteSpace(typeId) && !map.ContainsKey(typeId!))
            {
                map[typeId!] = spec;
            }

            try
            {
                string label = LabelUtils.GetLabelForSpec(spec);
                if (!string.IsNullOrWhiteSpace(label) && !map.ContainsKey(label))
                {
                    map[label] = spec;
                }
            }
            catch { }
        }
    }

    internal static class FamilyGroupCatalog
    {
        private static readonly object Gate = new object();
        private static Dictionary<string, ForgeTypeId>? _index;

        public static ForgeTypeId Resolve(string? input)
        {
            if (string.IsNullOrWhiteSpace(input)) return GroupTypeId.Data;

            Dictionary<string, ForgeTypeId> index = GetIndex();
            string key = input!.Trim();
            if (index.TryGetValue(key, out var group)) return group;

            throw new InvalidOperationException($"Unknown parameter group '{input}'. Examples: Data, Geometry, IdentityData, Constraints.");
        }

        public static List<string> ListCanonicalNames()
        {
            GetIndex();
            var names = new List<string>();
            foreach (PropertyInfo property in typeof(GroupTypeId).GetProperties(BindingFlags.Public | BindingFlags.Static))
            {
                if (property.PropertyType == typeof(ForgeTypeId) && property.GetIndexParameters().Length == 0)
                {
                    names.Add(property.Name);
                }
            }
            names.Sort(StringComparer.OrdinalIgnoreCase);
            return names;
        }

        private static Dictionary<string, ForgeTypeId> GetIndex()
        {
            lock (Gate)
            {
                if (_index == null) _index = BuildIndex();
                return _index;
            }
        }

        private static Dictionary<string, ForgeTypeId> BuildIndex()
        {
            var map = new Dictionary<string, ForgeTypeId>(StringComparer.OrdinalIgnoreCase);

            foreach (PropertyInfo property in typeof(GroupTypeId).GetProperties(BindingFlags.Public | BindingFlags.Static))
            {
                if (property.PropertyType != typeof(ForgeTypeId) || property.GetIndexParameters().Length != 0) continue;

                ForgeTypeId? id;
                try { id = (ForgeTypeId?)property.GetValue(null); } catch { continue; }
                if (id == null) continue;

                Add(map, property.Name, id);

                string? typeId = null;
                try { typeId = id.TypeId; } catch { }
                Add(map, typeId, id);

                try { Add(map, LabelUtils.GetLabelForGroup(id), id); } catch { }
            }

            return map;
        }

        private static void Add(Dictionary<string, ForgeTypeId> map, string? key, ForgeTypeId value)
        {
            if (string.IsNullOrWhiteSpace(key)) return;
            if (!map.ContainsKey(key!)) map[key!] = value;
        }
    }
#endif
}
