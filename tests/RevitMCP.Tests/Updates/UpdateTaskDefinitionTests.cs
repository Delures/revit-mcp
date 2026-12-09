using System;
using System.IO;
using System.Xml.Linq;
using RevitMCP.Shared.Updates;
using Xunit;

namespace RevitMCP.Tests.Updates
{
    public class UpdateTaskDefinitionTests
    {
        private static XDocument BuildSample()
        {
            string xml = UpdateTaskDefinition.BuildXml(
                @"C:\Users\Иван Петров\AppData\Local\RevitMCP\bin\updater\RevitMCP.Updater.exe",
                "RevitMCP Update Check",
                "Revit MCP");

            return XDocument.Parse(xml);
        }

        private static XNamespace Ns => "http://schemas.microsoft.com/windows/2004/02/mit/task";

        [Fact]
        public void TaskName_UsesMcpName()
        {
            Assert.Equal("BimCore Update Check", UpdateTaskDefinition.TaskName("BimCore"));
            Assert.Equal("RevitMCP Update Check", UpdateTaskDefinition.TaskName(null!));
        }

        [Fact]
        public void BuildXml_ContainsLogonAndDailyTriggers()
        {
            XDocument document = BuildSample();

            Assert.NotNull(document.Root?.Element(Ns + "Triggers")?.Element(Ns + "LogonTrigger"));
            Assert.NotNull(document.Root?.Element(Ns + "Triggers")?.Element(Ns + "CalendarTrigger"));
        }

        [Fact]
        public void BuildXml_PreservesPathWithSpacesAndCyrillic()
        {
            XDocument document = BuildSample();
            XElement exec = document.Root!
                .Element(Ns + "Actions")!
                .Element(Ns + "Exec")!;

            Assert.Equal(
                @"C:\Users\Иван Петров\AppData\Local\RevitMCP\bin\updater\RevitMCP.Updater.exe",
                exec.Element(Ns + "Command")?.Value);
            Assert.Equal("--background", exec.Element(Ns + "Arguments")?.Value);
            Assert.Equal(@"C:\Users\Иван Петров\AppData\Local\RevitMCP\bin\updater",
                exec.Element(Ns + "WorkingDirectory")?.Value);
        }

        [Fact]
        public void BuildXml_SetsReliableSettings()
        {
            XDocument document = BuildSample();
            XElement settings = document.Root!.Element(Ns + "Settings")!;

            Assert.Equal("true", settings.Element(Ns + "StartWhenAvailable")?.Value);
            Assert.Equal("IgnoreNew", settings.Element(Ns + "MultipleInstancesPolicy")?.Value);
            Assert.Equal("true", settings.Element(Ns + "Hidden")?.Value);
            Assert.Equal("PT1H", settings.Element(Ns + "ExecutionTimeLimit")?.Value);
            Assert.Equal("false", settings.Element(Ns + "DisallowStartIfOnBatteries")?.Value);
        }

        [Fact]
        public void BuildXml_RejectsEmptyArguments()
        {
            Assert.Throws<ArgumentException>(() =>
                UpdateTaskDefinition.BuildXml(string.Empty, "Task", "Revit MCP"));
            Assert.Throws<ArgumentException>(() =>
                UpdateTaskDefinition.BuildXml("C:\\updater.exe", " ", "Revit MCP"));
        }

        [Fact]
        public void BuildXml_ScopesLogonTriggerToInstallingUser()
        {
            string xml = UpdateTaskDefinition.BuildXml(
                @"C:\updater\RevitMCP.Updater.exe",
                "RevitMCP Update Check",
                "Revit MCP",
                "S-1-5-21-1234567890-1234567890-1234567890-1001");

            XDocument document = XDocument.Parse(xml);
            XElement logon = document.Root!
                .Element(Ns + "Triggers")!
                .Element(Ns + "LogonTrigger")!;

            // A logon trigger without UserId means "any user" and refuses to register
            // for non-admin accounts (schtasks: Access is denied).
            Assert.Equal("S-1-5-21-1234567890-1234567890-1234567890-1001",
                logon.Element(Ns + "UserId")?.Value);
            Assert.Equal("PT2M", logon.Element(Ns + "Delay")?.Value);
        }

        [Fact]
        public void BuildXml_OmitsUserIdWhenUnknown()
        {
            XDocument document = BuildSample();
            XElement logon = document.Root!
                .Element(Ns + "Triggers")!
                .Element(Ns + "LogonTrigger")!;

            Assert.Null(logon.Element(Ns + "UserId"));
        }
    }
}
