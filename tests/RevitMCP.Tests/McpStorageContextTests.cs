using System;
using System.IO;
using RevitMCP.Shared;
using RevitMCP.Shared.Ipc;
using RevitMCP.Shared.Knowledge;
using RevitMCP.Shared.Session;
using Xunit;

namespace RevitMCP.Tests
{
    [Collection("Sequential")]
    public class McpStorageContextTests : IDisposable
    {
        public McpStorageContextTests()
        {
            McpStorageContext.Reset();
        }

        public void Dispose()
        {
            McpStorageContext.Reset();
        }

        [Fact]
        public void Defaults_AreRevitMcp()
        {
            Assert.Equal("RevitMCP", McpStorageContext.McpName);
            Assert.Equal("RevitMCP-", McpStorageContext.PipePrefix);

            string expectedRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RevitMCP");

            Assert.Equal(expectedRoot, McpStorageContext.RootDirectory);
            Assert.Equal(Path.Combine(expectedRoot, "data"), McpStorageContext.DataDirectory);
            Assert.Equal(Path.Combine(expectedRoot, "cache"), McpStorageContext.CacheDirectory);
            Assert.Equal(Path.Combine(expectedRoot, "data", "sessions"), McpStorageContext.SessionsDirectory);
            Assert.Equal(Path.Combine(expectedRoot, "data", "knowledge"), McpStorageContext.KnowledgeDirectory);
            Assert.Equal(Path.Combine(expectedRoot, "data", "logs"), McpStorageContext.LogsDirectory);
            Assert.Equal(Path.Combine(expectedRoot, "data", "tools"), McpStorageContext.ToolsDirectory);
            Assert.Equal(Path.Combine(expectedRoot, "cache", "db"), McpStorageContext.DbDirectory);
            Assert.Equal(Path.Combine(expectedRoot, "cache", "db-dumps"), McpStorageContext.DbDumpsDirectory);
            Assert.Equal(Path.Combine(expectedRoot, "cache", "scripts"), McpStorageContext.ScriptsDirectory);
            Assert.Equal(Path.Combine(expectedRoot, "cache", "outputs"), McpStorageContext.OutputsDirectory);
            Assert.Equal(Path.Combine(expectedRoot, "cache", "exports", "dxf"), McpStorageContext.DxfExportsDirectory);
            Assert.Equal(Path.Combine(expectedRoot, "cache", "exports", "images"), McpStorageContext.ImageExportsDirectory);
            Assert.Equal(Path.Combine(expectedRoot, "cache", "scratch"), McpStorageContext.ScratchDirectory);
            Assert.Equal(Path.Combine(expectedRoot, "cache", "updates"), McpStorageContext.UpdatesDirectory);
        }

        [Fact]
        public void ChangingMcpName_UpdatesAllPathsAndPipes()
        {
            McpStorageContext.McpName = "BimCore";

            Assert.Equal("BimCore", McpStorageContext.McpName);
            Assert.Equal("BimCore-", McpStorageContext.PipePrefix);

            string expectedRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BimCore");

            Assert.Equal(expectedRoot, McpStorageContext.RootDirectory);
            Assert.Equal(Path.Combine(expectedRoot, "data", "sessions"), McpStorageContext.SessionsDirectory);
            Assert.Equal(Path.Combine(expectedRoot, "cache", "db"), McpStorageContext.DbDirectory);

            // NamedPipeUtils should automatically reflect new prefix
            string pipeName = NamedPipeUtils.GetPipeName("2022", 12345);
            Assert.Equal("BimCore-2022-12345", pipeName);

            // Subsystem directory helpers should reflect the change
            Assert.Equal(McpStorageContext.SessionsDirectory, SessionRegistry.GetSessionsDirectory());

            var km = new AgentKnowledgeManager();
            Assert.Equal(McpStorageContext.KnowledgeDirectory, km.StorageDirectory);
        }

        [Fact]
        public void Initialize_WithCustomName_SetsMcpName()
        {
            McpStorageContext.Initialize("CustomMCP");
            Assert.Equal("CustomMCP", McpStorageContext.McpName);
            Assert.Equal("CustomMCP-", McpStorageContext.PipePrefix);
        }

        [Fact]
        public void MigrateLegacyLayout_MovesRootFilesAndDirsIntoDataAndCache()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "RevitMCP_MigrateTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            try
            {
                // Populate legacy root layout
                File.WriteAllText(Path.Combine(tempRoot, "settings.json"), "{\"toolProfile\":\"code\"}");
                File.WriteAllText(Path.Combine(tempRoot, "update-state.json"), "{\"preferredLanguage\":\"ru\"}");
                File.WriteAllText(Path.Combine(tempRoot, "pending-install.json"), "{\"version\":\"4.1.0\"}");
                File.WriteAllText(Path.Combine(tempRoot, "activity.jsonl"), "{\"id\":\"1\"}\n");

                Directory.CreateDirectory(Path.Combine(tempRoot, "knowledge"));
                File.WriteAllText(Path.Combine(tempRoot, "knowledge", "lesson1.md"), "# Lesson 1");

                Directory.CreateDirectory(Path.Combine(tempRoot, "tools"));
                File.WriteAllText(Path.Combine(tempRoot, "tools", "custom.json"), "{}");

                Directory.CreateDirectory(Path.Combine(tempRoot, "logs"));
                File.WriteAllText(Path.Combine(tempRoot, "logs", "audit.log"), "ok");

                Directory.CreateDirectory(Path.Combine(tempRoot, "sessions"));
                File.WriteAllText(Path.Combine(tempRoot, "sessions", "2025-100.json"), "{}");

                Directory.CreateDirectory(Path.Combine(tempRoot, "scratch"));
                File.WriteAllText(Path.Combine(tempRoot, "scratch", "temp.rvt"), "stub");

                Directory.CreateDirectory(Path.Combine(tempRoot, "updates"));
                File.WriteAllText(Path.Combine(tempRoot, "updates", "RevitMCP-Setup.exe"), "bin");

                // Unrelated bin\ directory must stay untouched
                Directory.CreateDirectory(Path.Combine(tempRoot, "bin", "cli"));
                File.WriteAllText(Path.Combine(tempRoot, "bin", "cli", "RevitMCP.Cli.exe"), "cli");

                McpStorageContext.MigrateLegacyLayout(tempRoot);
                // Idempotent second call
                McpStorageContext.MigrateLegacyLayout(tempRoot);

                // Files moved to data\
                Assert.False(File.Exists(Path.Combine(tempRoot, "settings.json")));
                Assert.Equal("{\"toolProfile\":\"code\"}", File.ReadAllText(Path.Combine(tempRoot, "data", "settings.json")));
                Assert.Equal("{\"preferredLanguage\":\"ru\"}", File.ReadAllText(Path.Combine(tempRoot, "data", "update-state.json")));
                Assert.Equal("{\"version\":\"4.1.0\"}", File.ReadAllText(Path.Combine(tempRoot, "data", "pending-install.json")));
                Assert.Equal("{\"id\":\"1\"}\n", File.ReadAllText(Path.Combine(tempRoot, "data", "activity.jsonl")));

                // Persistent dirs moved to data\
                Assert.False(Directory.Exists(Path.Combine(tempRoot, "knowledge")));
                Assert.True(File.Exists(Path.Combine(tempRoot, "data", "knowledge", "lesson1.md")));
                Assert.True(File.Exists(Path.Combine(tempRoot, "data", "tools", "custom.json")));
                Assert.True(File.Exists(Path.Combine(tempRoot, "data", "logs", "audit.log")));
                Assert.True(File.Exists(Path.Combine(tempRoot, "data", "sessions", "2025-100.json")));

                // Cache dirs moved to cache\
                Assert.False(Directory.Exists(Path.Combine(tempRoot, "scratch")));
                Assert.False(Directory.Exists(Path.Combine(tempRoot, "updates")));
                Assert.True(File.Exists(Path.Combine(tempRoot, "cache", "scratch", "temp.rvt")));
                Assert.True(File.Exists(Path.Combine(tempRoot, "cache", "updates", "RevitMCP-Setup.exe")));

                // bin\ untouched
                Assert.True(File.Exists(Path.Combine(tempRoot, "bin", "cli", "RevitMCP.Cli.exe")));
            }
            finally
            {
                try { Directory.Delete(tempRoot, true); } catch { }
            }
        }

        [Fact]
        public void MigrateLegacyLayout_MergesExistingDestinationWithoutOverwriting()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "RevitMCP_MigrateMerge_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            try
            {
                // Destination already exists with newer settings and one lesson
                Directory.CreateDirectory(Path.Combine(tempRoot, "data", "knowledge"));
                File.WriteAllText(Path.Combine(tempRoot, "data", "settings.json"), "{\"toolProfile\":\"full\"}");
                File.WriteAllText(Path.Combine(tempRoot, "data", "knowledge", "shared.md"), "NEW");

                // Legacy root has older settings, a colliding lesson, and a unique old lesson
                File.WriteAllText(Path.Combine(tempRoot, "settings.json"), "{\"toolProfile\":\"code\"}");
                Directory.CreateDirectory(Path.Combine(tempRoot, "knowledge"));
                File.WriteAllText(Path.Combine(tempRoot, "knowledge", "shared.md"), "OLD");
                File.WriteAllText(Path.Combine(tempRoot, "knowledge", "legacy-only.md"), "LEGACY");

                McpStorageContext.MigrateLegacyLayout(tempRoot);

                // Newer destination files must not be overwritten
                Assert.Equal("{\"toolProfile\":\"full\"}", File.ReadAllText(Path.Combine(tempRoot, "data", "settings.json")));
                Assert.Equal("NEW", File.ReadAllText(Path.Combine(tempRoot, "data", "knowledge", "shared.md")));

                // Non-colliding legacy lesson must be merged into data\knowledge
                Assert.Equal("LEGACY", File.ReadAllText(Path.Combine(tempRoot, "data", "knowledge", "legacy-only.md")));
            }
            finally
            {
                try { Directory.Delete(tempRoot, true); } catch { }
            }
        }

        [Fact]
        public void MigrateLegacyLayout_NoLegacyFiles_DoesNotCreateEmptySubfolders()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "RevitMCP_MigrateEmpty_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            try
            {
                McpStorageContext.MigrateLegacyLayout(tempRoot);
                Assert.False(Directory.Exists(Path.Combine(tempRoot, "data")));
                Assert.False(Directory.Exists(Path.Combine(tempRoot, "cache")));
            }
            finally
            {
                try { Directory.Delete(tempRoot, true); } catch { }
            }
        }
    }
}
