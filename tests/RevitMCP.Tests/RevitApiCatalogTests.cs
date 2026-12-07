using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RevitMCP.Shared.Introspection;
using Xunit;

namespace RevitMCP.Tests.IntrospectionFixtures
{
    public class BaseWidget
    {
        public int BaseValue { get; set; }

        public void Reset()
        {
        }
    }

    public class Widget : BaseWidget
    {
        [Obsolete("Use Widget.Make instead")]
        public int OldValue { get; set; }

        public string Name { get; set; } = string.Empty;

        public const int DefaultCount = 3;

        public static Widget Make(int count)
        {
            return new Widget();
        }

        public static Widget Make(int count, string name)
        {
            return new Widget { Name = name };
        }

        public static Widget Make(double radius)
        {
            return new Widget();
        }

        public static Widget Make(IList<Widget> widgets)
        {
            return new Widget();
        }

        public static void TryMake(ref Widget widget)
        {
            widget = new Widget();
        }

        public static T Echo<T>(T value)
        {
            return value;
        }
    }

    public enum WidgetKind
    {
        Small = 1,
        Large = 2
    }
}

namespace RevitMCP.Tests
{
    public class RevitApiCatalogTests : IDisposable
    {
        private readonly string _xmlPath;
        private readonly RevitApiCatalog _catalog;

        public RevitApiCatalogTests()
        {
            _xmlPath = Path.Combine(Path.GetTempPath(), "RevitMcpApiDocs_" + Guid.NewGuid().ToString("N") + ".xml");
            File.WriteAllText(_xmlPath, XmlDocumentation);

            _catalog = new RevitApiCatalog(
                new[] { typeof(IntrospectionFixtures.Widget).Assembly },
                new[] { _xmlPath },
                "2024");
        }

        public void Dispose()
        {
            try
            {
                if (File.Exists(_xmlPath))
                {
                    File.Delete(_xmlPath);
                }
            }
            catch
            {
                // Best effort cleanup.
            }
        }

        private ApiLookupResult Lookup(string query, string kind = "any", bool includeInherited = false, bool includeObsolete = true, int limit = 10, int offset = 0, bool includeDocs = true)
        {
            return _catalog.Lookup(new ApiLookupRequest
            {
                Query = query,
                Kind = kind,
                IncludeInherited = includeInherited,
                IncludeObsolete = includeObsolete,
                Limit = limit,
                Offset = offset,
                IncludeDocs = includeDocs
            });
        }

        [Fact]
        public void Lookup_Type_ReturnsSignatureAndSummary()
        {
            var result = Lookup("Widget");

            var entry = Assert.Single(result.Matches);
            Assert.Equal("RevitMCP.Tests.IntrospectionFixtures.Widget", entry.Type);
            Assert.Equal("type", entry.Kind);
            Assert.Contains("class Widget", entry.Signature);
            Assert.Contains("A test widget", entry.Summary);
            Assert.True(entry.Documented);
            Assert.Equal("2024", result.RevitVersion);
            Assert.True(result.XmlDocs);
        }

        [Fact]
        public void Lookup_Member_ReturnsAllOverloads()
        {
            var result = Lookup("Widget.Make", kind: "method");

            Assert.Equal(4, result.Matches.Count);
            Assert.Contains(result.Matches, m => m.Signature.Contains("Make(int count)"));
            Assert.Contains(result.Matches, m => m.Signature.Contains("Make(int count, string name)"));
            Assert.Contains(result.Matches, m => m.Signature.Contains("Make(double radius)"));
            Assert.Contains(result.Matches, m => m.Signature.Contains("Make(IList<Widget> widgets)"));
            Assert.All(result.Matches, m => Assert.Equal("method", m.Kind));
        }

        [Fact]
        public void Lookup_MemberDocs_IncludeParameterAndExceptionText()
        {
            var result = Lookup("Widget.Make(int count)", kind: "method");

            var entry = Assert.Single(result.Matches);
            Assert.Contains("Creates a widget", entry.Summary);
            Assert.NotNull(entry.Parameters);
            Assert.Equal("Number of widgets.", entry.Parameters![0].Description);
            Assert.NotNull(entry.Exceptions);
            Assert.Contains(entry.Exceptions!, e => e.Type == "ArgumentException" && e.When.Contains("positive"));
        }

        [Fact]
        public void Lookup_Member_IsCaseInsensitive()
        {
            var result = Lookup("widget.make", kind: "method");

            Assert.Equal(4, result.Matches.Count);
        }

        [Fact]
        public void Lookup_MisspelledMember_ReturnsCandidate()
        {
            var result = Lookup("Widget.Makee", kind: "method");

            Assert.Empty(result.Matches);
            Assert.NotNull(result.Candidates);
            Assert.Contains(result.Candidates!, c => c.Name.EndsWith(".Make", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void Lookup_GenericAndByRef_ExactXmlKeysMatchDocs()
        {
            var generic = Lookup("Widget.Make", kind: "method");
            Assert.Contains(generic.Matches, m => m.Signature.Contains("IList<Widget> widgets") && m.Documented);

            var byRef = Lookup("Widget.TryMake", kind: "method");
            var byRefEntry = Assert.Single(byRef.Matches);
            Assert.Contains("ref Widget widget", byRefEntry.Signature);
            Assert.True(byRefEntry.Documented);

            var echo = Lookup("Widget.Echo", kind: "method");
            var echoEntry = Assert.Single(echo.Matches);
            Assert.Contains("Echo<T>", echoEntry.Signature);
            Assert.True(echoEntry.Documented);
        }

        [Fact]
        public void Lookup_PropertyAccessor_MapsToProperty()
        {
            var result = Lookup("Widget.get_Name", kind: "member");

            var entry = Assert.Single(result.Matches);
            Assert.Equal("Name", entry.Member);
            Assert.Equal("property", entry.Kind);
        }

        [Fact]
        public void Lookup_Obsolete_CanBeFilteredOut()
        {
            var withObsolete = Lookup("Widget", kind: "property");
            var withoutObsolete = Lookup("Widget", kind: "property", includeObsolete: false);

            Assert.Contains(withObsolete.Matches, m => m.Member == "OldValue" && m.Obsolete != null);
            Assert.DoesNotContain(withoutObsolete.Matches, m => m.Member == "OldValue");
        }

        [Fact]
        public void Lookup_InheritedMembers_AreOptional()
        {
            var own = Lookup("Widget", kind: "member", includeInherited: false, limit: 100);
            var inherited = Lookup("Widget", kind: "member", includeInherited: true, limit: 100);

            Assert.DoesNotContain(own.Matches, m => m.Member == "BaseValue");
            Assert.Contains(inherited.Matches, m => m.Member == "BaseValue" && m.Inherited);
        }

        [Fact]
        public void Lookup_Enum_ReturnsValues()
        {
            var result = Lookup("WidgetKind", kind: "enum");

            var entry = Assert.Single(result.Matches);
            Assert.Equal("enum", entry.Kind);
            Assert.NotNull(entry.EnumValues);
            Assert.Contains(entry.EnumValues!, v => v.Name == "Small" && v.Value == "1");
            Assert.Contains(entry.EnumValues!, v => v.Name == "Large" && v.Value == "2");
        }

        [Fact]
        public void Lookup_Paging_ReportsTruncation()
        {
            var first = Lookup("Widget", kind: "member", limit: 2, offset: 0);
            var second = Lookup("Widget", kind: "member", limit: 2, offset: 2);

            Assert.Equal(2, first.Matches.Count);
            Assert.True(first.Truncated);
            Assert.Equal(2, second.Matches.Count);
            Assert.NotEqual(first.Matches[0].Signature, second.Matches[0].Signature);
        }

        [Fact]
        public void Lookup_FreeText_FindsMemberByKeyword()
        {
            var result = Lookup("make widget", kind: "method");

            Assert.Contains(result.Matches, m => m.Member == "Make");
        }

        [Fact]
        public void Lookup_UnknownName_ReturnsWarningOrCandidates()
        {
            var result = Lookup("TotallyUnknownApiName");

            Assert.Empty(result.Matches);
            Assert.True((result.Candidates != null && result.Candidates.Count > 0) ||
                        (result.Warnings != null && result.Warnings.Count > 0));
        }

        [Fact]
        public void Lookup_IncludeDocsFalse_OmitsDocumentationText()
        {
            var result = _catalog.Lookup(new ApiLookupRequest
            {
                Query = "Widget",
                Kind = "type",
                IncludeDocs = false
            });

            var entry = Assert.Single(result.Matches);
            Assert.Null(entry.Summary);
            Assert.Null(entry.Remarks);
            Assert.False(entry.Documented);
        }

        [Fact]
        public void Lookup_WithoutXmlDocs_StillReturnsSignatures()
        {
            var catalog = new RevitApiCatalog(new[] { typeof(IntrospectionFixtures.Widget).Assembly }, null, "2024");
            var result = catalog.Lookup(new ApiLookupRequest { Query = "Widget.Make", Kind = "method" });

            Assert.Equal(4, result.Matches.Count);
            Assert.False(result.XmlDocs);
            Assert.All(result.Matches, m => Assert.False(m.Documented));
        }

        private const string XmlDocumentation = @"<?xml version=""1.0""?>
<doc>
  <members>
    <member name=""T:RevitMCP.Tests.IntrospectionFixtures.Widget"">
      <summary>A test widget.</summary>
      <remarks>Used only by the catalog tests.</remarks>
    </member>
    <member name=""T:RevitMCP.Tests.IntrospectionFixtures.WidgetKind"">
      <summary>Widget size.</summary>
    </member>
    <member name=""F:RevitMCP.Tests.IntrospectionFixtures.WidgetKind.Small"">
      <summary>Small widget.</summary>
    </member>
    <member name=""F:RevitMCP.Tests.IntrospectionFixtures.WidgetKind.Large"">
      <summary>Large widget.</summary>
    </member>
    <member name=""M:RevitMCP.Tests.IntrospectionFixtures.Widget.Make(System.Int32)"">
      <summary>Creates a widget by count.</summary>
      <param name=""count"">Number of widgets.</param>
      <returns>A new widget.</returns>
      <exception cref=""T:System.ArgumentException"">count must be positive.</exception>
    </member>
    <member name=""M:RevitMCP.Tests.IntrospectionFixtures.Widget.Make(System.Int32,System.String)"">
      <summary>Creates a named widget.</summary>
    </member>
    <member name=""M:RevitMCP.Tests.IntrospectionFixtures.Widget.Make(System.Double)"">
      <summary>Creates a widget by radius.</summary>
    </member>
    <member name=""M:RevitMCP.Tests.IntrospectionFixtures.Widget.Make(System.Collections.Generic.IList{RevitMCP.Tests.IntrospectionFixtures.Widget})"">
      <summary>Creates a widget from a list.</summary>
    </member>
    <member name=""M:RevitMCP.Tests.IntrospectionFixtures.Widget.TryMake(RevitMCP.Tests.IntrospectionFixtures.Widget@)"">
      <summary>Fills a widget by reference.</summary>
    </member>
    <member name=""M:RevitMCP.Tests.IntrospectionFixtures.Widget.Echo``1(``0)"">
      <summary>Echoes a value.</summary>
    </member>
    <member name=""P:RevitMCP.Tests.IntrospectionFixtures.Widget.Name"">
      <summary>Display name.</summary>
    </member>
    <member name=""P:RevitMCP.Tests.IntrospectionFixtures.Widget.OldValue"">
      <summary>Legacy value.</summary>
    </member>
    <member name=""P:RevitMCP.Tests.IntrospectionFixtures.BaseWidget.BaseValue"">
      <summary>Base value.</summary>
    </member>
    <member name=""M:RevitMCP.Tests.IntrospectionFixtures.BaseWidget.Reset"">
      <summary>Resets the widget.</summary>
    </member>
  </members>
</doc>";
    }
}
