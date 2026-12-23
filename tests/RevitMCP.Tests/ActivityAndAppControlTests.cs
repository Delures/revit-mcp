using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using RevitMCP.Shared.Activity;
using RevitMCP.Shared.AppControl;
using Xunit;

namespace RevitMCP.Tests
{
    public class ActivityAndAppControlTests : IDisposable
    {
        private readonly string _tempDir;

        public ActivityAndAppControlTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "RevitMCP_Stage1Tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                {
                    Directory.Delete(_tempDir, recursive: true);
                }
            }
            catch { }
        }

        [Fact]
        public void ActivityFeedStore_AppendsReadsRotatesAndClears()
        {
            string path = Path.Combine(_tempDir, "activity.jsonl");
            var store = new ActivityFeedStore(path, maxEntries: 12);

            for (int i = 1; i <= 20; i++)
            {
                store.Append(new ActivityEvent
                {
                    AgentName = "Antigravity",
                    Summary = $"Action {i}",
                    Status = ActivityStatuses.Success,
                    ProcessId = 1234,
                    RevitVersion = "2025",
                    DocumentTitle = "Model.rvt",
                    DurationMs = i * 10,
                    AffectedElementIds = new List<long> { 100 + i }
                });
            }

            List<ActivityEvent> recent = store.ReadRecent(50);
            Assert.Equal(12, recent.Count);
            Assert.Equal("Action 9", recent[0].Summary);
            Assert.Equal("Action 20", recent[11].Summary);
            Assert.Equal(120L, recent[11].AffectedElementIds![0]);

            store.Clear();
            Assert.Empty(store.ReadRecent(50));
        }

        [Fact]
        public void ActivityFeedStore_SkipsMalformedJsonLines()
        {
            string path = Path.Combine(_tempDir, "activity.jsonl");
            File.WriteAllText(path, "{not valid json}\n");
            var store = new ActivityFeedStore(path);
            store.Append(new ActivityEvent { Summary = "Valid event" });

            List<ActivityEvent> items = store.ReadRecent(10);
            Assert.Single(items);
            Assert.Equal("Valid event", items[0].Summary);
        }

        [Fact]
        public void AppControlPipe_DeliversShowAndActivityMessages()
        {
            string pipeName = "RevitMCP-Test-AppControl-" + Guid.NewGuid().ToString("N");
            var received = new List<AppControlMessage>();
            using var signal = new ManualResetEventSlim(false);

            using var server = new AppControlPipeServer(msg =>
            {
                lock (received)
                {
                    received.Add(msg);
                    if (received.Count >= 2)
                    {
                        signal.Set();
                    }
                }
            }, pipeName);

            server.Start();
            Thread.Sleep(100);

            Assert.True(AppControlPipe.TrySend(new AppControlMessage
            {
                Command = AppControlCommands.Show,
                Tab = "clients"
            }, pipeName, timeoutMs: 3000));

            Assert.True(AppControlPipe.TrySend(new AppControlMessage
            {
                Command = AppControlCommands.Activity,
                Activity = new ActivityEvent
                {
                    AgentName = "OpenCode",
                    Summary = "Syncing DB",
                    Status = ActivityStatuses.Running
                }
            }, pipeName, timeoutMs: 3000));

            Assert.True(signal.Wait(TimeSpan.FromSeconds(3)), "Expected both pipe messages to be received.");
            lock (received)
            {
                Assert.Equal(2, received.Count);
                Assert.Equal(AppControlCommands.Show, received[0].Command);
                Assert.Equal("clients", received[0].Tab);
                Assert.Equal(AppControlCommands.Activity, received[1].Command);
                Assert.Equal("Syncing DB", received[1].Activity?.Summary);
            }
        }
    }
}
