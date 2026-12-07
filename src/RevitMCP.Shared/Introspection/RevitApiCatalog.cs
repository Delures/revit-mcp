using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RevitMCP.Shared.Introspection
{
    /// <summary>
    /// Read-only reflection catalog over the Revit API assemblies of the running process.
    /// It never calls Revit API members: it only reads metadata and the XML documentation files
    /// that Autodesk ships next to RevitAPI.dll, RevitAPIUI.dll and friends.
    ///
    /// The catalog is deliberately assembly-agnostic so it can be unit tested without Revit.
    /// </summary>
    public sealed class RevitApiCatalog
    {
        private const int MaxSummaryChars = 500;
        private const int MaxRemarksChars = 1600;
        private const int MaxExceptionChars = 600;

        private static readonly HashSet<string> PrimitiveAliases = new HashSet<string>(StringComparer.Ordinal)
        {
            { "System.Boolean" }, { "System.Byte" }, { "System.SByte" }, { "System.Char" },
            { "System.Decimal" }, { "System.Double" }, { "System.Single" }, { "System.Int16" },
            { "System.Int32" }, { "System.Int64" }, { "System.UInt16" }, { "System.UInt32" },
            { "System.UInt64" }, { "System.Object" }, { "System.String" }, { "System.Void" }
        };

        private readonly Assembly[] _assemblies;
        private readonly string[] _xmlDocPaths;
        private readonly string _revitVersion;
        private readonly ConcurrentBag<string> _warnings = new ConcurrentBag<string>();

        private readonly Lazy<Type[]> _types;
        private readonly Lazy<Dictionary<string, List<Type>>> _byFullName;
        private readonly Lazy<Dictionary<string, List<Type>>> _bySimpleName;
        private readonly Lazy<XmlDocIndex> _docs;

        public RevitApiCatalog(IEnumerable<Assembly> assemblies, IEnumerable<string>? xmlDocPaths, string revitVersion)
        {
            if (assemblies == null) throw new ArgumentNullException(nameof(assemblies));

            _assemblies = assemblies
                .Where(a => a != null)
                .GroupBy(a => a.FullName ?? a.GetName().Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToArray();

            _xmlDocPaths = (xmlDocPaths ?? Enumerable.Empty<string>())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            _revitVersion = revitVersion ?? string.Empty;

            _types = new Lazy<Type[]>(BuildTypes, isThreadSafe: true);
            _byFullName = new Lazy<Dictionary<string, List<Type>>>(BuildFullNameMap, isThreadSafe: true);
            _bySimpleName = new Lazy<Dictionary<string, List<Type>>>(BuildSimpleNameMap, isThreadSafe: true);
            _docs = new Lazy<XmlDocIndex>(BuildDocs, isThreadSafe: true);

            Assemblies = _assemblies
                .Select(a => new ApiAssemblyInfo
                {
                    Name = a.GetName().Name ?? string.Empty,
                    Version = a.GetName().Version?.ToString() ?? string.Empty,
                    XmlDoc = FindXmlDocFor(a) != null
                })
                .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            XmlDocsAvailable = _xmlDocPaths.Any(File.Exists);
        }

        public string RevitVersion => _revitVersion;

        public bool XmlDocsAvailable { get; }

        public List<ApiAssemblyInfo> Assemblies { get; }

        public ApiLookupResult Lookup(ApiLookupRequest request)
        {
            var sw = Stopwatch.StartNew();
            var result = new ApiLookupResult
            {
                RevitVersion = _revitVersion,
                Assemblies = Assemblies,
                XmlDocs = XmlDocsAvailable
            };

            if (request == null)
            {
                result.Warnings = new List<string> { "Request is empty." };
                result.ElapsedMs = sw.ElapsedMilliseconds;
                return result;
            }

            string kind = NormalizeKind(request.Kind);
            string rawQuery = (request.Query ?? string.Empty).Trim();
            if (rawQuery.Length == 0)
            {
                result.Warnings = new List<string> { "Query is empty. Pass a type name, 'Type.Member', or API keywords." };
                result.ElapsedMs = sw.ElapsedMilliseconds;
                return result;
            }

            int limit = Math.Max(1, Math.Min(request.Limit <= 0 ? 10 : request.Limit, 100));
            int offset = Math.Max(0, request.Offset);

            int? requestedParamCount = null;
            List<string>? requestedParamTypes = null;
            string query = rawQuery;
            int paren = rawQuery.IndexOf('(');
            if (paren > 0)
            {
                requestedParamCount = CountParameters(rawQuery.Substring(paren));
                requestedParamTypes = ParseParameterTypes(rawQuery.Substring(paren));
                query = rawQuery.Substring(0, paren).Trim();
            }

            query = query.Trim().TrimEnd('.');

            var matches = new List<ApiEntry>();
            var candidates = new List<ApiCandidate>();

            var exactTypes = ResolveTypes(query);
            if (exactTypes.Count == 1)
            {
                Type type = exactTypes[0];
                if (KindAllowsType(kind))
                {
                    matches.Add(CreateTypeEntry(type, request.IncludeDocs));
                }

                if (kind != "any" && KindAllowsMember(kind))
                {
                    AddMembers(type, null, kind, requestedParamCount, requestedParamTypes, request.IncludeInherited, request.IncludeDocs, matches, candidates);
                }
            }
            else if (exactTypes.Count > 1)
            {
                AddTypeCandidates(exactTypes, "ambiguous simple name; use the full name", candidates);
            }
            else
            {
                bool handled = false;
                int lastDot = query.LastIndexOf('.');
                if (lastDot > 0 && lastDot < query.Length - 1)
                {
                    string typePart = query.Substring(0, lastDot);
                    string memberPart = query.Substring(lastDot + 1);
                    var types = ResolveTypes(typePart);

                    if (types.Count == 1)
                    {
                        handled = true;
                        AddMembers(types[0], memberPart, kind, requestedParamCount, requestedParamTypes, request.IncludeInherited, request.IncludeDocs, matches, candidates);
                    }
                    else if (types.Count > 1)
                    {
                        handled = true;
                        AddTypeCandidates(types, "ambiguous type name in 'Type.Member'; use the full type name", candidates);
                    }
                }

                if (!handled)
                {
                    Search(query, kind, request.IncludeInherited, request.IncludeDocs, matches, candidates);
                }
            }

            if (!request.IncludeObsolete)
            {
                matches.RemoveAll(m => !string.IsNullOrWhiteSpace(m.Obsolete));
            }

            matches.RemoveAll(m => !KindAllows(kind, m.Kind));

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            matches = matches
                .Where(m => seen.Add((m.Type ?? string.Empty) + "|" + (m.Member ?? string.Empty) + "|" + (m.Signature ?? string.Empty)))
                .ToList();

            if (matches.Count == 0 && candidates.Count == 0)
            {
                result.Warnings = new List<string>
                {
                    "No match for '" + rawQuery + "'. Try the exact API name (for example 'Wall.Create') or a shorter type name."
                };
            }

            result.Truncated = matches.Count > offset + limit;
            result.Matches = matches.Skip(offset).Take(limit).ToList();
            if (candidates.Count > 0)
            {
                result.Candidates = candidates
                    .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First())
                    .Take(20)
                    .ToList();
            }

            var warnings = _warnings.ToList();
            if (warnings.Count > 0)
            {
                result.Warnings = (result.Warnings ?? new List<string>())
                    .Concat(warnings)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            result.ElapsedMs = sw.ElapsedMilliseconds;
            return result;
        }

        // ---------------------------------------------------------------------
        // Type and member selection
        // ---------------------------------------------------------------------

        private void AddMembers(
            Type type,
            string? memberName,
            string kind,
            int? requestedParamCount,
            List<string>? requestedParamTypes,
            bool includeInherited,
            bool includeDocs,
            List<ApiEntry> matches,
            List<ApiCandidate> candidates)
        {
            var members = GetMembers(type, includeInherited);

            if (!string.IsNullOrWhiteSpace(memberName))
            {
                string requestedName = StripAccessorPrefix(memberName!);
                var exact = members
                    .Where(m => string.Equals(MemberDisplayName(m), requestedName, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (exact.Count == 0)
                {
                    SuggestMembers(members, requestedName, candidates);
                    return;
                }

                members = exact;
            }

            foreach (var member in members)
            {
                string memberKind = MemberKind(member);
                if (!KindAllows(kind, memberKind))
                {
                    continue;
                }

                if (requestedParamCount.HasValue && GetParameterCount(member) != requestedParamCount.Value)
                {
                    continue;
                }

                if (requestedParamTypes != null && requestedParamTypes.Count > 0 &&
                    !ParameterTypesMatch(GetParameters(member), requestedParamTypes))
                {
                    continue;
                }

                matches.Add(CreateMemberEntry(type, member, member.DeclaringType != null && member.DeclaringType != type, includeDocs));
            }
        }

        private void SuggestMembers(IEnumerable<MemberInfo> members, string requested, List<ApiCandidate> candidates)
        {
            foreach (var member in members)
            {
                string name = MemberDisplayName(member);
                double similarity = Similarity(name, requested);
                if (similarity < 0.60)
                {
                    continue;
                }

                candidates.Add(new ApiCandidate
                {
                    Name = (member.DeclaringType != null ? DisplayType(member.DeclaringType) + "." : string.Empty) + name,
                    Kind = MemberKind(member),
                    Reason = "member not found; did you mean '" + name + "'?"
                });
            }
        }

        private void AddTypeCandidates(IEnumerable<Type> types, string reason, List<ApiCandidate> candidates)
        {
            foreach (Type type in types.Take(30))
            {
                candidates.Add(new ApiCandidate
                {
                    Name = DisplayType(type),
                    Kind = TypeKind(type),
                    Reason = reason
                });
            }
        }

        private List<MemberInfo> GetMembers(Type type, bool includeInherited)
        {
            var result = new List<MemberInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Type? current = type;

            while (current != null && current.FullName != "System.Object")
            {
                MemberInfo[] declared;
                try
                {
                    declared = current.GetMembers(
                        BindingFlags.Public |
                        BindingFlags.Instance |
                        BindingFlags.Static |
                        BindingFlags.DeclaredOnly);
                }
                catch (Exception ex)
                {
                    AddWarning("Could not read members of " + DisplayType(current) + ": " + ex.Message);
                    break;
                }

                foreach (MemberInfo member in declared)
                {
                    if (member is Type)
                    {
                        continue;
                    }

                    if (member is MethodInfo method && method.IsSpecialName)
                    {
                        continue;
                    }

                    string key = MemberKey(member);
                    if (!seen.Add(key))
                    {
                        continue;
                    }

                    result.Add(member);
                }

                if (!includeInherited)
                {
                    break;
                }

                current = current.BaseType;
            }

            return result;
        }

        // ---------------------------------------------------------------------
        // Search
        // ---------------------------------------------------------------------

        private void Search(
            string query,
            string kind,
            bool includeInherited,
            bool includeDocs,
            List<ApiEntry> matches,
            List<ApiCandidate> candidates)
        {
            var scored = new List<ScoredEntry>();
            bool allowType = KindAllowsType(kind);
            bool allowMember = KindAllowsMember(kind);

            Type[] types = _types.Value;

            if (allowType)
            {
                foreach (Type type in types)
                {
                    double score = ScoreText(type.Name, query);
                    string fullName = (type.FullName ?? type.Name).Replace('+', '.');
                    score = Math.Max(score, ScoreText(fullName, query) * 0.9);

                    if (score < 0.50)
                    {
                        continue;
                    }

                    scored.Add(new ScoredEntry(CreateTypeEntry(type, includeDocs), score));
                    if (scored.Count >= 400)
                    {
                        break;
                    }
                }
            }

            // Namespace prefix: "Autodesk.Revit.DB" lists its types.
            if (allowType && query.IndexOf('.') > 0)
            {
                string prefix = query + ".";
                foreach (Type type in types)
                {
                    string fullName = (type.FullName ?? string.Empty).Replace('+', '.');
                    if (fullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        scored.Add(new ScoredEntry(CreateTypeEntry(type, includeDocs), 0.85));
                        if (scored.Count >= 400)
                        {
                            break;
                        }
                    }
                }
            }

            if (allowMember)
            {
                foreach (Type type in types)
                {
                    string typeText = (type.FullName ?? type.Name).Replace('+', '.');
                    if (!HasTokenOverlap(typeText, query) && !HasTokenOverlap(type.Name, query))
                    {
                        continue;
                    }

                    foreach (MemberInfo member in GetMembers(type, includeInherited))
                    {
                        if (!KindAllows(kind, MemberKind(member)))
                        {
                            continue;
                        }

                        double score = ScoreName(MemberDisplayName(member), query);
                        if (score < 0.50)
                        {
                            continue;
                        }

                        scored.Add(new ScoredEntry(CreateMemberEntry(type, member, member.DeclaringType != type, includeDocs), score * 0.95));
                        if (scored.Count >= 800)
                        {
                            break;
                        }
                    }

                    if (scored.Count >= 800)
                    {
                        break;
                    }
                }
            }

            // Full-text fallback over XML summaries, so a task phrase can find a type or member.
            // Summaries are a fallback for task phrases ("create floor from boundary"), not for
            // single API-like words, where substring matching would only add noise.
            if (includeDocs && allowMember && scored.Count < 20 && XmlDocsAvailable && query.IndexOf(' ') > 0)
            {
                foreach (XmlDocEntry doc in _docs.Value.All)
                {
                    if (string.IsNullOrWhiteSpace(doc.Summary))
                    {
                        continue;
                    }

                    double score = ScoreText(doc.Summary, query);
                    if (score < 0.55)
                    {
                        continue;
                    }

                    foreach (ApiEntry entry in ResolveDocEntry(doc))
                    {
                        if (KindAllows(kind, entry.Kind))
                        {
                            scored.Add(new ScoredEntry(entry, score * 0.9));
                        }
                    }

                    if (scored.Count >= 200)
                    {
                        break;
                    }
                }
            }

            foreach (ScoredEntry entry in scored
                .OrderByDescending(s => s.Score)
                .ThenBy(s => s.Entry.Type, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Entry.Member, StringComparer.OrdinalIgnoreCase))
            {
                matches.Add(entry.Entry);
            }

            if (matches.Count == 0)
            {
                SuggestSimilarNames(query, types, candidates);
            }
        }

        private IEnumerable<ApiEntry> ResolveDocEntry(XmlDocEntry doc)
        {
            string lookup = doc.LookupName;
            if (lookup.Length < 3 || lookup[1] != ':')
            {
                yield break;
            }

            char kind = lookup[0];
            string rest = lookup.Substring(2);
            string typeName;
            string memberName = string.Empty;

            if (kind == 'T')
            {
                typeName = rest;
            }
            else
            {
                int dot = rest.LastIndexOf('.');
                if (dot <= 0)
                {
                    yield break;
                }

                typeName = rest.Substring(0, dot);
                memberName = rest.Substring(dot + 1);
            }

            var types = ResolveTypes(typeName);
            if (types.Count != 1)
            {
                yield break;
            }

            Type type = types[0];
            if (kind == 'T')
            {
                yield return CreateTypeEntry(type);
                yield break;
            }

            foreach (MemberInfo member in GetMembers(type, includeInherited: true))
            {
                if (!string.Equals(MemberDisplayName(member), memberName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (doc.ParameterCount.HasValue && GetParameterCount(member) != doc.ParameterCount.Value)
                {
                    continue;
                }

                yield return CreateMemberEntry(type, member, member.DeclaringType != type);
            }
        }

        private void SuggestSimilarNames(string query, IEnumerable<Type> types, List<ApiCandidate> candidates)
        {
            int added = 0;
            foreach (Type type in types)
            {
                double similarity = Similarity(type.Name, query);
                if (similarity >= 0.60)
                {
                    candidates.Add(new ApiCandidate
                    {
                        Name = DisplayType(type),
                        Kind = TypeKind(type),
                        Reason = "no exact match; similar type name"
                    });
                    added++;
                }

                if (added >= 10)
                {
                    return;
                }
            }
        }

        // ---------------------------------------------------------------------
        // Entries
        // ---------------------------------------------------------------------

        private ApiEntry CreateTypeEntry(Type type, bool includeDocs = true)
        {
            XmlDocEntry? doc = includeDocs ? FindDoc(type) : null;
            string kind = TypeKind(type);

            var entry = new ApiEntry
            {
                Type = DisplayType(type),
                Kind = kind,
                Signature = FormatTypeDeclaration(type),
                Summary = doc?.Summary,
                Remarks = doc?.Remarks,
                Obsolete = GetObsolete(type),
                Documented = doc != null,
                BaseType = type.BaseType != null && type.BaseType.FullName != "System.Object"
                    ? TypeName(type.BaseType)
                    : null
            };

            try
            {
                var interfaces = type.GetInterfaces()
                    .Where(i => i != null)
                    .Select(TypeName)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(20)
                    .ToList();
                if (interfaces.Count > 0)
                {
                    entry.Interfaces = interfaces;
                }
            }
            catch
            {
                // Some types resolve interfaces through assemblies that are not loaded.
            }

            if (type.IsEnum)
            {
                List<ApiEnumValue> values = ReadEnumValues(type);
                const int maxEnumValues = 100;
                if (values.Count > maxEnumValues)
                {
                    entry.EnumValues = values.Take(maxEnumValues).ToList();
                    entry.EnumValuesTruncated = true;
                }
                else
                {
                    entry.EnumValues = values;
                }
            }

            return entry;
        }

        private ApiEntry CreateMemberEntry(Type owner, MemberInfo member, bool inherited, bool includeDocs = true)
        {
            XmlDocEntry? doc = includeDocs ? FindDoc(member) : null;
            string kind = MemberKind(member);
            string memberName = MemberDisplayName(member);

            var entry = new ApiEntry
            {
                Type = DisplayType(owner),
                Member = memberName,
                Kind = kind,
                Signature = FormatMember(member),
                Summary = doc?.Summary,
                Remarks = doc?.Remarks,
                Obsolete = GetObsolete(member),
                Documented = doc != null,
                Inherited = inherited
            };

            ParameterInfo[] parameters = GetParameters(member);
            if (parameters.Length > 0)
            {
                entry.Parameters = parameters
                    .Select(p => CreateParameter(p, doc))
                    .ToList();
            }

            if (member is MethodInfo method)
            {
                if (doc != null && !string.IsNullOrWhiteSpace(doc.Returns))
                {
                    entry.Returns = doc.Returns;
                }
            }
            else if (member is PropertyInfo property)
            {
                if (doc != null && !string.IsNullOrWhiteSpace(doc.Returns))
                {
                    entry.Returns = doc.Returns;
                }
                else if (doc != null && !string.IsNullOrWhiteSpace(doc.Value))
                {
                    entry.Returns = doc.Value;
                }
            }

            if (doc != null && doc.Exceptions.Count > 0)
            {
                entry.Exceptions = doc.Exceptions
                    .Select(e => new ApiExceptionDoc
                    {
                        Type = ShortCref(e.Key),
                        When = Truncate(e.Value, MaxExceptionChars)
                    })
                    .ToList();
            }

            return entry;
        }

        private static ApiParameter CreateParameter(ParameterInfo parameter, XmlDocEntry? doc)
        {
            var result = new ApiParameter
            {
                Name = parameter.Name ?? string.Empty,
                Type = TypeName(parameter.ParameterType),
                Optional = parameter.IsOptional,
                Params = IsParamArray(parameter),
                Out = parameter.IsOut,
                Ref = parameter.ParameterType.IsByRef && !parameter.IsOut
            };

            if (parameter.HasDefaultValue)
            {
                result.Default = FormatDefaultValue(parameter.DefaultValue);
            }

            if (doc != null && !string.IsNullOrWhiteSpace(parameter.Name) &&
                doc.Parameters.TryGetValue(parameter.Name!, out string? description))
            {
                result.Description = Truncate(description, 300);
            }

            return result;
        }

        private static List<ApiEnumValue> ReadEnumValues(Type type)
        {
            var values = new List<ApiEnumValue>();
            try
            {
                foreach (FieldInfo field in type.GetFields(BindingFlags.Public | BindingFlags.Static))
                {
                    object? raw = field.GetRawConstantValue();
                    values.Add(new ApiEnumValue
                    {
                        Name = field.Name,
                        Value = raw == null ? string.Empty : Convert.ToString(raw, CultureInfo.InvariantCulture) ?? string.Empty
                    });
                }
            }
            catch
            {
                // Ignore enum types whose metadata cannot be read.
            }

            return values;
        }

        // ---------------------------------------------------------------------
        // Formatting
        // ---------------------------------------------------------------------

        private static string FormatTypeDeclaration(Type type)
        {
            string modifier;
            if (type.IsEnum)
            {
                modifier = "enum";
            }
            else if (type.IsInterface)
            {
                modifier = "interface";
            }
            else if (type.IsValueType)
            {
                modifier = "struct";
            }
            else if (type.IsAbstract && type.IsSealed)
            {
                modifier = "static class";
            }
            else if (type.IsAbstract)
            {
                modifier = "abstract class";
            }
            else
            {
                modifier = "class";
            }

            var sb = new StringBuilder("public ");
            sb.Append(modifier).Append(' ').Append(ShortTypeName(type));

            if (type.BaseType != null && type.BaseType.FullName != "System.Object" && !type.IsEnum && !type.IsValueType)
            {
                sb.Append(" : ").Append(TypeName(type.BaseType));
            }

            return sb.ToString();
        }

        private static string FormatMember(MemberInfo member)
        {
            switch (member)
            {
                case ConstructorInfo constructor:
                    return FormatConstructor(constructor);
                case MethodInfo method:
                    return FormatMethod(method);
                case PropertyInfo property:
                    return FormatProperty(property);
                case FieldInfo field:
                    return FormatField(field);
                case EventInfo eventInfo:
                    return FormatEvent(eventInfo);
                default:
                    return member.Name;
            }
        }

        private static string FormatConstructor(ConstructorInfo constructor)
        {
            var sb = new StringBuilder("public ");
            Type? declaring = constructor.DeclaringType;
            sb.Append(declaring != null ? ShortTypeName(declaring) : ".ctor");
            sb.Append('(');
            AppendParameters(sb, constructor.GetParameters());
            sb.Append(')');
            return sb.ToString();
        }

        private static string FormatMethod(MethodInfo method)
        {
            var sb = new StringBuilder("public ");
            if (method.IsStatic) sb.Append("static ");
            if (method.IsAbstract) sb.Append("abstract ");
            else if (method.IsVirtual && !method.IsFinal) sb.Append("virtual ");
            sb.Append(TypeName(method.ReturnType)).Append(' ').Append(method.Name);

            if (method.IsGenericMethodDefinition)
            {
                sb.Append('<');
                sb.Append(string.Join(", ", method.GetGenericArguments().Select(a => a.Name)));
                sb.Append('>');
            }

            sb.Append('(');
            AppendParameters(sb, method.GetParameters());
            sb.Append(')');
            return sb.ToString();
        }

        private static string FormatProperty(PropertyInfo property)
        {
            var sb = new StringBuilder("public ");
            MethodInfo? getter = property.GetGetMethod(true);
            MethodInfo? setter = property.GetSetMethod(true);

            if ((getter != null && getter.IsStatic) || (setter != null && setter.IsStatic))
            {
                sb.Append("static ");
            }

            sb.Append(TypeName(property.PropertyType)).Append(' ').Append(property.Name);

            ParameterInfo[] indexParameters = property.GetIndexParameters();
            if (indexParameters.Length > 0)
            {
                sb.Append('[');
                AppendParameters(sb, indexParameters);
                sb.Append(']');
            }

            sb.Append(" { ");
            if (getter != null) sb.Append("get; ");
            if (setter != null) sb.Append("set; ");
            sb.Append('}');
            return sb.ToString();
        }

        private static string FormatField(FieldInfo field)
        {
            var sb = new StringBuilder("public ");
            if (field.IsLiteral)
            {
                sb.Append("const ");
            }
            else
            {
                if (field.IsStatic) sb.Append("static ");
                if (field.IsInitOnly) sb.Append("readonly ");
            }

            sb.Append(TypeName(field.FieldType)).Append(' ').Append(field.Name);

            if (field.IsLiteral)
            {
                try
                {
                    object? raw = field.GetRawConstantValue();
                    sb.Append(" = ").Append(FormatDefaultValue(raw));
                }
                catch
                {
                    // Ignore constants whose metadata cannot be read.
                }
            }

            return sb.ToString();
        }

        private static string FormatEvent(EventInfo eventInfo)
        {
            Type? handlerType = eventInfo.EventHandlerType;
            return "public event " + (handlerType != null ? TypeName(handlerType) : "delegate") + " " + eventInfo.Name;
        }

        private static void AppendParameters(StringBuilder sb, ParameterInfo[] parameters)
        {
            for (int i = 0; i < parameters.Length; i++)
            {
                if (i > 0) sb.Append(", ");

                ParameterInfo parameter = parameters[i];
                bool isParams = IsParamArray(parameter);

                if (isParams)
                {
                    sb.Append("params ");
                    sb.Append(TypeName(parameter.ParameterType));
                }
                else if (parameter.ParameterType.IsByRef)
                {
                    sb.Append(parameter.IsOut ? "out " : "ref ");
                    Type? element = parameter.ParameterType.GetElementType();
                    sb.Append(element != null ? TypeName(element) : TypeName(parameter.ParameterType));
                }
                else
                {
                    sb.Append(TypeName(parameter.ParameterType));
                }

                sb.Append(' ').Append(parameter.Name);

                if (parameter.HasDefaultValue)
                {
                    sb.Append(" = ").Append(FormatDefaultValue(parameter.DefaultValue));
                }
            }
        }

        private static bool IsParamArray(ParameterInfo parameter)
        {
            try
            {
                return parameter.GetCustomAttributesData()
                    .Any(a => a.AttributeType.FullName == "System.ParamArrayAttribute");
            }
            catch
            {
                return false;
            }
        }

        private static string FormatDefaultValue(object? value)
        {
            if (value == null || value == DBNull.Value || value == Missing.Value)
            {
                return "null";
            }

            if (value is string text)
            {
                return "\"" + text.Replace("\"", "\\\"") + "\"";
            }

            if (value is bool flag)
            {
                return flag ? "true" : "false";
            }

            if (value is char ch)
            {
                return "'" + ch + "'";
            }

            if (value.GetType().IsEnum)
            {
                return value.ToString() ?? string.Empty;
            }

            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "default";
        }

        private static string TypeName(Type type)
        {
            if (type == null)
            {
                return "object";
            }

            if (type.IsByRef)
            {
                Type? element = type.GetElementType();
                return TypeName(element ?? type) + "&";
            }

            if (type.IsArray)
            {
                Type? element = type.GetElementType();
                return TypeName(element ?? type) + "[" + new string(',', Math.Max(0, type.GetArrayRank() - 1)) + "]";
            }

            if (type.IsGenericParameter)
            {
                return type.Name;
            }

            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Nullable<>))
            {
                return TypeName(type.GetGenericArguments()[0]) + "?";
            }

            if (type.IsGenericType)
            {
                Type definition = type.GetGenericTypeDefinition();
                string baseName = StripArity(definition.Name);
                string arguments = string.Join(", ", type.GetGenericArguments().Select(TypeName));
                return baseName + "<" + arguments + ">";
            }

            string? fullName = type.FullName;
            if (fullName != null && PrimitiveAliases.Contains(fullName))
            {
                switch (fullName)
                {
                    case "System.Boolean": return "bool";
                    case "System.Byte": return "byte";
                    case "System.SByte": return "sbyte";
                    case "System.Char": return "char";
                    case "System.Decimal": return "decimal";
                    case "System.Double": return "double";
                    case "System.Single": return "float";
                    case "System.Int16": return "short";
                    case "System.Int32": return "int";
                    case "System.Int64": return "long";
                    case "System.UInt16": return "ushort";
                    case "System.UInt32": return "uint";
                    case "System.UInt64": return "ulong";
                    case "System.Object": return "object";
                    case "System.String": return "string";
                    case "System.Void": return "void";
                }
            }

            return StripArity(type.Name);
        }

        private static string ShortTypeName(Type type)
        {
            if (type.IsGenericType)
            {
                Type definition = type.IsGenericTypeDefinition ? type : type.GetGenericTypeDefinition();
                string baseName = StripArity(definition.Name);
                if (type.IsGenericTypeDefinition)
                {
                    string args = string.Join(", ", type.GetGenericArguments().Select(a => a.Name));
                    return baseName + "<" + args + ">";
                }

                return baseName;
            }

            return StripArity(type.Name);
        }

        private static string StripArity(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return string.Empty;
            }

            int tick = name.IndexOf('`');
            return tick >= 0 ? name.Substring(0, tick) : name;
        }

        private static string DisplayType(Type type)
        {
            return (type.FullName ?? type.Name).Replace('+', '.');
        }

        private static string TypeKind(Type type)
        {
            if (type.IsEnum) return "enum";
            if (type.IsInterface) return "interface";
            if (type.IsValueType) return "struct";
            return "type";
        }

        private static string MemberKind(MemberInfo member)
        {
            if (member is ConstructorInfo) return "constructor";
            if (member is MethodInfo) return "method";
            if (member is PropertyInfo) return "property";
            if (member is FieldInfo) return "field";
            if (member is EventInfo) return "event";
            return "member";
        }

        private static string MemberDisplayName(MemberInfo member)
        {
            if (member is ConstructorInfo)
            {
                return ".ctor";
            }

            return member.Name;
        }

        private static string StripAccessorPrefix(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return name;
            }

            foreach (string prefix in new[] { "get_", "set_", "add_", "remove_" })
            {
                if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && name.Length > prefix.Length)
                {
                    return name.Substring(prefix.Length);
                }
            }

            return name;
        }

        private static ParameterInfo[] GetParameters(MemberInfo member)
        {
            if (member is MethodBase methodBase)
            {
                return methodBase.GetParameters();
            }

            if (member is PropertyInfo property)
            {
                return property.GetIndexParameters();
            }

            return Array.Empty<ParameterInfo>();
        }

        private static int GetParameterCount(MemberInfo member)
        {
            return GetParameters(member).Length;
        }

        private static string MemberKey(MemberInfo member)
        {
            var sb = new StringBuilder();
            sb.Append(MemberKind(member)).Append('|').Append(MemberDisplayName(member)).Append('|');
            foreach (ParameterInfo parameter in GetParameters(member))
            {
                sb.Append(parameter.ParameterType.FullName ?? parameter.ParameterType.Name).Append(',');
            }

            return sb.ToString();
        }

        // ---------------------------------------------------------------------
        // Kind filtering
        // ---------------------------------------------------------------------

        private static string NormalizeKind(string? kind)
        {
            string value = (kind ?? "any").Trim().ToLowerInvariant();
            switch (value)
            {
                case "types": return "type";
                case "methods": return "method";
                case "properties": return "property";
                case "fields": return "field";
                case "events": return "event";
                case "constructors": return "constructor";
                case "members": return "member";
                case "enums": return "enum";
                case "any":
                case "type":
                case "enum":
                case "member":
                case "method":
                case "constructor":
                case "property":
                case "field":
                case "event":
                    return value;
                default:
                    return "any";
            }
        }

        private static bool KindAllowsType(string kind)
        {
            return kind == "any" || kind == "type" || kind == "enum";
        }

        private static bool KindAllowsMember(string kind)
        {
            return kind == "any" || kind == "member" || kind == "method" || kind == "constructor" ||
                   kind == "property" || kind == "field" || kind == "event";
        }

        private static bool KindAllows(string kind, string entryKind)
        {
            if (kind == "any") return true;
            if (kind == "member")
            {
                return entryKind == "method" || entryKind == "constructor" || entryKind == "property" ||
                       entryKind == "field" || entryKind == "event";
            }

            if (kind == "type")
            {
                return entryKind == "type" || entryKind == "interface" || entryKind == "struct" || entryKind == "enum";
            }

            return string.Equals(kind, entryKind, StringComparison.OrdinalIgnoreCase);
        }

        // ---------------------------------------------------------------------
        // XML documentation
        // ---------------------------------------------------------------------

        private XmlDocIndex BuildDocs()
        {
            var index = new XmlDocIndex();

            foreach (string path in _xmlDocPaths)
            {
                if (!File.Exists(path))
                {
                    continue;
                }

                try
                {
                    XDocument document = XDocument.Load(path);
                    XElement? members = document.Root?
                        .Descendants()
                        .FirstOrDefault(e => e.Name.LocalName == "members");

                    if (members == null)
                    {
                        AddWarning("No <members> in XML documentation: " + path);
                        continue;
                    }

                    foreach (XElement member in members.Elements())
                    {
                        if (member.Name.LocalName != "member")
                        {
                            continue;
                        }

                        string? rawKey = member.Attribute("name")?.Value;
                        if (string.IsNullOrWhiteSpace(rawKey))
                        {
                            continue;
                        }

                        XmlDocEntry entry = ParseDocEntry(rawKey!, member);
                        index.Add(entry);
                    }
                }
                catch (Exception ex)
                {
                    AddWarning("Could not read XML documentation " + path + ": " + ex.Message);
                }
            }

            return index;
        }

        private static XmlDocEntry ParseDocEntry(string rawKey, XElement element)
        {
            var entry = new XmlDocEntry
            {
                RawKey = rawKey,
                LookupName = BuildLookupName(rawKey),
                ParameterCount = TryParseParameterCount(rawKey)
            };

            entry.Summary = Clean(element.Elements().FirstOrDefault(e => e.Name.LocalName == "summary"));
            entry.Remarks = Clean(element.Elements().FirstOrDefault(e => e.Name.LocalName == "remarks"));
            entry.Returns = Clean(element.Elements().FirstOrDefault(e => e.Name.LocalName == "returns"));
            entry.Value = Clean(element.Elements().FirstOrDefault(e => e.Name.LocalName == "value"));
            entry.Example = Clean(element.Elements().FirstOrDefault(e => e.Name.LocalName == "example"));

            foreach (XElement parameter in element.Elements().Where(e => e.Name.LocalName == "param"))
            {
                string? name = parameter.Attribute("name")?.Value;
                if (!string.IsNullOrWhiteSpace(name))
                {
                    entry.Parameters[name!] = Clean(parameter);
                }
            }

            foreach (XElement exception in element.Elements().Where(e => e.Name.LocalName == "exception"))
            {
                string? cref = exception.Attribute("cref")?.Value;
                if (!string.IsNullOrWhiteSpace(cref))
                {
                    entry.Exceptions[cref!] = Clean(exception);
                }
            }

            return entry;
        }

        private XmlDocEntry? FindDoc(MemberInfo member)
        {
            if (!XmlDocsAvailable)
            {
                return null;
            }

            XmlDocIndex index = _docs.Value;
            string? exactKey = BuildXmlKey(member);
            if (!string.IsNullOrWhiteSpace(exactKey) && index.ByKey.TryGetValue(exactKey!, out XmlDocEntry? exact))
            {
                return exact;
            }

            string lookupName = BuildLookupName(member);
            int parameterCount = GetParameterCount(member);

            if (index.ByNameAndCount.TryGetValue(lookupName + "|" + parameterCount.ToString(CultureInfo.InvariantCulture), out List<XmlDocEntry>? byCount) &&
                byCount.Count > 0)
            {
                return byCount[0];
            }

            if (index.ByName.TryGetValue(lookupName, out List<XmlDocEntry>? byName) && byName.Count > 0)
            {
                return byName[0];
            }

            return null;
        }

        private static string BuildLookupName(MemberInfo member)
        {
            Type? declaring = member.DeclaringType;
            if (declaring == null)
            {
                return string.Empty;
            }

            if (member is Type type)
            {
                return "T:" + DisplayType(type);
            }

            return MemberKind(member).Substring(0, 1).ToUpperInvariant() switch
            {
                "C" => "M:" + DisplayType(declaring) + ".#ctor",
                "M" => "M:" + DisplayType(declaring) + "." + member.Name,
                "P" => "P:" + DisplayType(declaring) + "." + member.Name,
                "F" => "F:" + DisplayType(declaring) + "." + member.Name,
                "E" => "E:" + DisplayType(declaring) + "." + member.Name,
                _ => "M:" + DisplayType(declaring) + "." + member.Name
            };
        }

        private static string BuildLookupName(string rawKey)
        {
            if (rawKey.Length < 3 || rawKey[1] != ':')
            {
                return rawKey;
            }

            char kind = rawKey[0];
            string rest = rawKey.Substring(2);
            int paren = rest.IndexOf('(');
            if (paren >= 0)
            {
                rest = rest.Substring(0, paren);
            }

            if (kind == 'T')
            {
                return "T:" + rest;
            }

            int dot = rest.LastIndexOf('.');
            if (dot <= 0)
            {
                return rawKey;
            }

            return kind + ":" + rest.Substring(0, dot) + "." + rest.Substring(dot + 1);
        }

        private static string? BuildXmlKey(MemberInfo member)
        {
            if (member is Type type)
            {
                return "T:" + XmlTypeName(type);
            }

            Type? declaring = member.DeclaringType;
            if (declaring == null)
            {
                return null;
            }

            string typeName = XmlTypeName(declaring);

            if (member is ConstructorInfo constructor)
            {
                return "M:" + typeName + ".#ctor(" + XmlParameterList(constructor.GetParameters()) + ")";
            }

            if (member is MethodInfo method)
            {
                string generic = method.IsGenericMethodDefinition ? "``" + method.GetGenericArguments().Length : string.Empty;
                return "M:" + typeName + "." + method.Name + generic + "(" + XmlParameterList(method.GetParameters()) + ")";
            }

            if (member is PropertyInfo property)
            {
                System.Reflection.ParameterInfo[] index = property.GetIndexParameters();
                if (index.Length > 0)
                {
                    return "P:" + typeName + "." + property.Name + "(" + XmlParameterList(index) + ")";
                }

                return "P:" + typeName + "." + property.Name;
            }

            if (member is FieldInfo field)
            {
                return "F:" + typeName + "." + field.Name;
            }

            if (member is EventInfo eventInfo)
            {
                return "E:" + typeName + "." + eventInfo.Name;
            }

            return null;
        }

        private static string XmlParameterList(ParameterInfo[] parameters)
        {
            return string.Join(",", parameters.Select(p => XmlTypeName(p.ParameterType)));
        }

        private static string XmlTypeName(Type type)
        {
            if (type.IsByRef)
            {
                Type? element = type.GetElementType();
                return XmlTypeName(element ?? type) + "@";
            }

            if (type.IsPointer)
            {
                Type? element = type.GetElementType();
                return XmlTypeName(element ?? type) + "*";
            }

            if (type.IsArray)
            {
                Type? element = type.GetElementType();
                return XmlTypeName(element ?? type) + "[" + new string(',', Math.Max(0, type.GetArrayRank() - 1)) + "]";
            }

            if (type.IsGenericParameter)
            {
                string prefix = type.DeclaringMethod != null ? "``" : "`";
                return prefix + type.GenericParameterPosition.ToString(CultureInfo.InvariantCulture);
            }

            if (type.IsGenericType && !type.IsGenericTypeDefinition)
            {
                Type definition = type.GetGenericTypeDefinition();
                string baseName = (definition.FullName ?? definition.Name).Replace('+', '.');
                // XML documentation writes constructed generics as IList{Curve}, without the `1 arity marker.
                baseName = Regex.Replace(baseName, "`\\d+", string.Empty);
                string arguments = string.Join(",", type.GetGenericArguments().Select(XmlTypeName));
                return baseName + "{" + arguments + "}";
            }

            return (type.FullName ?? type.Name).Replace('+', '.');
        }

        private static int? TryParseParameterCount(string rawKey)
        {
            int paren = rawKey.IndexOf('(');
            if (paren < 0)
            {
                return null;
            }

            return CountParameters(rawKey.Substring(paren));
        }

        private static List<string> ParseParameterTypes(string parenthesized)
        {
            var result = new List<string>();

            foreach (string rawPart in SplitParameterList(parenthesized))
            {
                string value = rawPart.Trim();
                if (value.Length == 0)
                {
                    continue;
                }

                if (value.StartsWith("params ", StringComparison.Ordinal))
                {
                    value = value.Substring(7).Trim();
                }
                else if (value.StartsWith("ref ", StringComparison.Ordinal))
                {
                    value = value.Substring(4).Trim();
                }
                else if (value.StartsWith("out ", StringComparison.Ordinal))
                {
                    value = value.Substring(4).Trim();
                }

                int space = value.IndexOf(' ');
                if (space > 0)
                {
                    value = value.Substring(0, space);
                }

                result.Add(value);
            }

            return result;
        }

        private static List<string> SplitParameterList(string parenthesized)
        {
            var result = new List<string>();
            int open = parenthesized.IndexOf('(');
            int close = parenthesized.LastIndexOf(')');
            string body = close > open
                ? parenthesized.Substring(open + 1, close - open - 1)
                : (open >= 0 ? parenthesized.Substring(open + 1) : parenthesized);

            if (string.IsNullOrWhiteSpace(body))
            {
                return result;
            }

            int depth = 0;
            int start = 0;
            for (int i = 0; i < body.Length; i++)
            {
                char ch = body[i];
                if (ch == '{' || ch == '[' || ch == '(')
                {
                    depth++;
                }
                else if (ch == '}' || ch == ']' || ch == ')')
                {
                    depth--;
                }
                else if (ch == ',' && depth == 0)
                {
                    result.Add(body.Substring(start, i - start));
                    start = i + 1;
                }
            }

            result.Add(body.Substring(start));
            return result;
        }

        private static bool ParameterTypesMatch(ParameterInfo[] actual, List<string> expected)
        {
            if (actual.Length != expected.Count)
            {
                return false;
            }

            for (int i = 0; i < actual.Length; i++)
            {
                string actualName = NormalizeTypeForCompare(TypeName(actual[i].ParameterType));
                string expectedName = NormalizeTypeForCompare(expected[i]);

                if (actualName.Length == 0 || expectedName.Length == 0)
                {
                    continue;
                }

                if (actualName.Equals(expectedName, StringComparison.OrdinalIgnoreCase) ||
                    actualName.EndsWith("." + expectedName, StringComparison.OrdinalIgnoreCase) ||
                    expectedName.EndsWith("." + actualName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return false;
            }

            return true;
        }

        private static string NormalizeTypeForCompare(string value)
        {
            return (value ?? string.Empty).Replace("?", string.Empty).Replace("&", string.Empty).Replace(" ", string.Empty);
        }

        private static int CountParameters(string parenthesized)
        {
            int open = parenthesized.IndexOf('(');
            if (open < 0)
            {
                return 0;
            }

            int close = parenthesized.LastIndexOf(')');
            string body = close > open
                ? parenthesized.Substring(open + 1, close - open - 1)
                : parenthesized.Substring(open + 1);

            if (string.IsNullOrWhiteSpace(body))
            {
                return 0;
            }

            int depth = 0;
            int count = 1;
            foreach (char ch in body)
            {
                if (ch == '{' || ch == '[' || ch == '(')
                {
                    depth++;
                }
                else if (ch == '}' || ch == ']' || ch == ')')
                {
                    depth--;
                }
                else if (ch == ',' && depth == 0)
                {
                    count++;
                }
            }

            return count;
        }

        private static string? Clean(XElement? element)
        {
            if (element == null)
            {
                return null;
            }

            var sb = new StringBuilder();
            AppendText(element, sb);
            string text = NormalizeWhitespace(sb.ToString());
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }

        private static void AppendText(XElement element, StringBuilder sb)
        {
            foreach (XNode node in element.Nodes())
            {
                if (node is XText text)
                {
                    sb.Append(text.Value);
                    continue;
                }

                if (!(node is XElement child))
                {
                    continue;
                }

                switch (child.Name.LocalName)
                {
                    case "see":
                    case "seealso":
                        string? cref = child.Attribute("cref")?.Value;
                        if (!string.IsNullOrWhiteSpace(cref))
                        {
                            sb.Append(ShortCref(cref!));
                        }
                        else
                        {
                            AppendText(child, sb);
                        }
                        break;

                    case "paramref":
                    case "typeparamref":
                        sb.Append(child.Attribute("name")?.Value ?? string.Empty);
                        break;

                    case "br":
                        sb.Append('\n');
                        break;

                    case "para":
                        AppendText(child, sb);
                        sb.Append('\n');
                        break;

                    default:
                        AppendText(child, sb);
                        break;
                }
            }
        }

        private static string NormalizeWhitespace(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            string[] lines = value.Replace("\r", string.Empty).Split('\n');
            var result = new StringBuilder();
            int blank = 0;

            foreach (string rawLine in lines)
            {
                string line = Regex.Replace(rawLine, "[ \t]+", " ").Trim();
                if (line.Length == 0)
                {
                    blank++;
                    continue;
                }

                if (result.Length > 0)
                {
                    result.Append(blank > 0 ? "\n\n" : "\n");
                }

                result.Append(line);
                blank = 0;
            }

            return result.ToString().Trim();
        }

        private static string ShortCref(string cref)
        {
            string value = cref;
            int colon = value.IndexOf(':');
            if (colon >= 0 && colon < 3)
            {
                value = value.Substring(colon + 1);
            }

            int paren = value.IndexOf('(');
            if (paren >= 0)
            {
                value = value.Substring(0, paren);
            }

            int lastDot = value.LastIndexOf('.');
            if (lastDot >= 0 && lastDot < value.Length - 1)
            {
                string tail = value.Substring(lastDot + 1);
                int tick = tail.IndexOf('`');
                value = tick >= 0 ? tail.Substring(0, tick) : tail;
            }

            return value;
        }

        private static string Truncate(string? value, int max)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            return value!.Length <= max ? value : value.Substring(0, Math.Max(0, max - 3)) + "...";
        }

        // ---------------------------------------------------------------------
        // Scoring and resolution
        // ---------------------------------------------------------------------

        private static double ScoreText(string? text, string query)
        {
            if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(query))
            {
                return 0;
            }

            string value = text!.ToLowerInvariant();
            string needle = query.ToLowerInvariant();

            if (value == needle) return 1.0;
            if (value.StartsWith(needle, StringComparison.Ordinal)) return 0.9;
            if (value.IndexOf(needle, StringComparison.Ordinal) >= 0) return 0.8;

            var queryTokens = Tokenize(needle);
            if (queryTokens.Count == 0) return 0;

            var valueTokens = Tokenize(value);
            int covered = queryTokens.Count(q => valueTokens.Any(v => v.StartsWith(q, StringComparison.Ordinal) || v.IndexOf(q, StringComparison.Ordinal) >= 0));
            if (covered == 0) return 0;

            return 0.4 + (0.4 * covered / queryTokens.Count);
        }

        private static double ScoreName(string? name, string query)
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(query))
            {
                return 0;
            }

            string value = name!.ToLowerInvariant();
            string needle = query.ToLowerInvariant();

            if (value == needle) return 1.0;
            if (value.StartsWith(needle, StringComparison.Ordinal)) return 0.9;

            var queryTokens = Tokenize(needle);
            var valueTokens = Tokenize(value);
            if (queryTokens.Count > 0)
            {
                int covered = queryTokens.Count(q => valueTokens.Any(v => v.StartsWith(q, StringComparison.Ordinal)));
                if (covered > 0)
                {
                    return 0.5 + (0.3 * covered / queryTokens.Count);
                }
            }

            double similarity = Similarity(value, needle);
            return similarity >= 0.60 ? similarity * 0.8 : 0;
        }

        private static bool HasTokenOverlap(string? text, string query)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            var queryTokens = Tokenize(query.ToLowerInvariant());
            if (queryTokens.Count == 0)
            {
                return false;
            }

            var valueTokens = Tokenize(text!.ToLowerInvariant());
            return queryTokens.Any(q => valueTokens.Any(v => v.StartsWith(q, StringComparison.Ordinal) || v.IndexOf(q, StringComparison.Ordinal) >= 0));
        }

        private static List<string> Tokenize(string value)
        {
            string spaced = Regex.Replace(value ?? string.Empty, "([a-z0-9])([A-Z])", "$1 $2");
            return Regex.Split(spaced.ToLowerInvariant(), "[^a-z0-9]+")
                .Where(token => token.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }

        private static double Similarity(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            {
                return 0;
            }

            int distance = Levenshtein(left.ToLowerInvariant(), right.ToLowerInvariant());
            int max = Math.Max(left.Length, right.Length);
            return max == 0 ? 1.0 : 1.0 - ((double)distance / max);
        }

        private static int Levenshtein(string left, string right)
        {
            int[] previous = new int[right.Length + 1];
            int[] current = new int[right.Length + 1];

            for (int j = 0; j <= right.Length; j++)
            {
                previous[j] = j;
            }

            for (int i = 1; i <= left.Length; i++)
            {
                current[0] = i;
                for (int j = 1; j <= right.Length; j++)
                {
                    int cost = left[i - 1] == right[j - 1] ? 0 : 1;
                    current[j] = Math.Min(
                        Math.Min(current[j - 1] + 1, previous[j] + 1),
                        previous[j - 1] + cost);
                }

                int[] swap = previous;
                previous = current;
                current = swap;
            }

            return previous[right.Length];
        }

        private List<Type> ResolveTypes(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return new List<Type>();
            }

            string key = name!.Trim().Replace('+', '.');

            if (_byFullName.Value.TryGetValue(key, out List<Type>? full) && full.Count > 0)
            {
                return full;
            }

            if (_bySimpleName.Value.TryGetValue(key, out List<Type>? simple) && simple.Count > 0)
            {
                return simple;
            }

            return new List<Type>();
        }

        private Type[] BuildTypes()
        {
            var types = new List<Type>();

            foreach (Assembly assembly in _assemblies)
            {
                try
                {
                    types.AddRange(assembly.GetTypes().Where(IsPublicType));
                }
                catch (ReflectionTypeLoadException ex)
                {
                    types.AddRange(ex.Types.OfType<Type>().Where(IsPublicType));

                    string details = string.Join(
                        " | ",
                        ex.LoaderExceptions
                            .Where(e => e != null)
                            .Select(e => e!.Message)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .Take(2));

                    AddWarning(
                        "Some types in " + (assembly.GetName().Name ?? "assembly") +
                        " could not be loaded" + (details.Length > 0 ? ": " + details : "."));
                }
                catch (Exception ex)
                {
                    AddWarning("Could not read types from " + (assembly.GetName().Name ?? "assembly") + ": " + ex.Message);
                }
            }

            return types
                .Where(t => t.FullName != null)
                .GroupBy(t => t.FullName!, StringComparer.Ordinal)
                .Select(g => g.First())
                .OrderBy(t => t.FullName, StringComparer.Ordinal)
                .ToArray();
        }

        private static bool IsPublicType(Type type)
        {
            try
            {
                return type.IsPublic || type.IsNestedPublic;
            }
            catch
            {
                return false;
            }
        }

        private Dictionary<string, List<Type>> BuildFullNameMap()
        {
            var map = new Dictionary<string, List<Type>>(StringComparer.OrdinalIgnoreCase);
            foreach (Type type in _types.Value)
            {
                if (type.FullName == null)
                {
                    continue;
                }

                AddToMap(map, type.FullName, type);
                AddToMap(map, type.FullName.Replace('+', '.'), type);
            }

            return map;
        }

        private Dictionary<string, List<Type>> BuildSimpleNameMap()
        {
            var map = new Dictionary<string, List<Type>>(StringComparer.OrdinalIgnoreCase);
            foreach (Type type in _types.Value)
            {
                AddToMap(map, type.Name, type);

                int tick = type.Name.IndexOf('`');
                if (tick > 0)
                {
                    AddToMap(map, type.Name.Substring(0, tick), type);
                }
            }

            return map;
        }

        private static void AddToMap(Dictionary<string, List<Type>> map, string key, Type type)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return;
            }

            if (!map.TryGetValue(key, out List<Type>? list))
            {
                list = new List<Type>();
                map[key] = list;
            }

            if (!list.Contains(type))
            {
                list.Add(type);
            }
        }

        private static string? GetObsolete(MemberInfo member)
        {
            try
            {
                foreach (CustomAttributeData attribute in member.GetCustomAttributesData())
                {
                    if (attribute.AttributeType.FullName == "System.ObsoleteAttribute")
                    {
                        if (attribute.ConstructorArguments.Count > 0)
                        {
                            string? message = attribute.ConstructorArguments[0].Value as string;
                            return string.IsNullOrWhiteSpace(message) ? "Obsolete" : message;
                        }

                        return "Obsolete";
                    }
                }
            }
            catch
            {
                // Attribute metadata can be incomplete for some types.
            }

            return null;
        }

        private void AddWarning(string message)
        {
            if (!string.IsNullOrWhiteSpace(message))
            {
                _warnings.Add(message);
            }
        }

        private string? FindXmlDocFor(Assembly assembly)
        {
            try
            {
                string? location = assembly.Location;
                if (string.IsNullOrWhiteSpace(location))
                {
                    return null;
                }

                string candidate = Path.ChangeExtension(location, ".xml");
                return File.Exists(candidate) ? candidate : null;
            }
            catch
            {
                return null;
            }
        }

        // ---------------------------------------------------------------------
        // Nested types
        // ---------------------------------------------------------------------

        private sealed class ScoredEntry
        {
            public ScoredEntry(ApiEntry entry, double score)
            {
                Entry = entry;
                Score = score;
            }

            public ApiEntry Entry { get; }
            public double Score { get; }
        }

        private sealed class XmlDocEntry
        {
            public string RawKey { get; set; } = string.Empty;
            public string LookupName { get; set; } = string.Empty;
            public int? ParameterCount { get; set; }
            public string? Summary { get; set; }
            public string? Remarks { get; set; }
            public string? Returns { get; set; }
            public string? Value { get; set; }
            public string? Example { get; set; }
            public Dictionary<string, string?> Parameters { get; } = new Dictionary<string, string?>(StringComparer.Ordinal);
            public Dictionary<string, string?> Exceptions { get; } = new Dictionary<string, string?>(StringComparer.Ordinal);
        }

        private sealed class XmlDocIndex
        {
            public Dictionary<string, XmlDocEntry> ByKey { get; } = new Dictionary<string, XmlDocEntry>(StringComparer.Ordinal);
            public Dictionary<string, List<XmlDocEntry>> ByNameAndCount { get; } = new Dictionary<string, List<XmlDocEntry>>(StringComparer.Ordinal);
            public Dictionary<string, List<XmlDocEntry>> ByName { get; } = new Dictionary<string, List<XmlDocEntry>>(StringComparer.Ordinal);
            public List<XmlDocEntry> All { get; } = new List<XmlDocEntry>();

            public void Add(XmlDocEntry entry)
            {
                All.Add(entry);

                if (!string.IsNullOrWhiteSpace(entry.RawKey) && !ByKey.ContainsKey(entry.RawKey))
                {
                    ByKey[entry.RawKey] = entry;
                }

                AddToMap(ByName, entry.LookupName, entry);
                if (entry.ParameterCount.HasValue)
                {
                    AddToMap(ByNameAndCount, entry.LookupName + "|" + entry.ParameterCount.Value.ToString(CultureInfo.InvariantCulture), entry);
                }
            }

            private static void AddToMap(Dictionary<string, List<XmlDocEntry>> map, string key, XmlDocEntry entry)
            {
                if (!map.TryGetValue(key, out List<XmlDocEntry>? list))
                {
                    list = new List<XmlDocEntry>();
                    map[key] = list;
                }

                list.Add(entry);
            }
        }
    }
}
