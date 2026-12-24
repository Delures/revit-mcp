using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RevitMCP.Shared.Updates;

namespace RevitMCP.Shared
{
    public enum McpToolProfile
    {
        Full = 0,
        Code = 1
    }

    public sealed class McpUserSettings
    {
        [JsonPropertyName("toolProfile")]
        public string? ToolProfile { get; set; }
    }

    public sealed class ResolvedToolProfile
    {
        public ResolvedToolProfile(McpToolProfile profile, string source)
        {
            Profile = profile;
            Source = source ?? throw new ArgumentNullException(nameof(source));
        }

        public McpToolProfile Profile { get; }
        public string Source { get; }
        public string ProfileName => Profile == McpToolProfile.Code ? "code" : "full";
    }

    public static class McpToolProfileResolver
    {
        public const string EnvVarName = "REVITMCP_TOOL_PROFILE";

        public static string GetSettingsFilePath(string rootDirectory) =>
            Path.Combine(McpStorageContext.GetDataDirectory(rootDirectory), "settings.json");

        public static bool TryParse(string? raw, out McpToolProfile profile)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                profile = McpToolProfile.Full;
                return false;
            }

            switch (raw!.Trim().ToLowerInvariant())
            {
                case "full":
                    profile = McpToolProfile.Full;
                    return true;

                case "code":
                case "code-mode":
                case "codemode":
                    profile = McpToolProfile.Code;
                    return true;

                default:
                    profile = McpToolProfile.Full;
                    return false;
            }
        }

        public static McpUserSettings LoadSettings(string settingsFilePath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(settingsFilePath) || !File.Exists(settingsFilePath))
                {
                    return new McpUserSettings();
                }

                string json = File.ReadAllText(settingsFilePath, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json))
                {
                    return new McpUserSettings();
                }

                return JsonSerializer.Deserialize<McpUserSettings>(json, UpdateStateStore.JsonOptions)
                    ?? new McpUserSettings();
            }
            catch
            {
                return new McpUserSettings();
            }
        }

        public static void SaveSettings(string settingsFilePath, McpUserSettings settings)
        {
            if (string.IsNullOrWhiteSpace(settingsFilePath))
                throw new ArgumentException("Settings file path must not be empty.", nameof(settingsFilePath));
            if (settings == null)
                throw new ArgumentNullException(nameof(settings));

            string json = JsonSerializer.Serialize(settings, UpdateStateStore.JsonOptions);
            UpdateStateStore.WriteJsonAtomic(settingsFilePath, json);
        }

        public static ResolvedToolProfile Resolve(
            string? cliProfileArg,
            string? envVarValue,
            string? settingsFilePath)
        {
            if (TryParse(cliProfileArg, out McpToolProfile cliProfile))
            {
                return new ResolvedToolProfile(cliProfile, "cli");
            }

            if (TryParse(envVarValue, out McpToolProfile envProfile))
            {
                return new ResolvedToolProfile(envProfile, "env");
            }

            if (!string.IsNullOrWhiteSpace(settingsFilePath))
            {
                McpUserSettings settings = LoadSettings(settingsFilePath!);
                if (TryParse(settings.ToolProfile, out McpToolProfile savedProfile))
                {
                    return new ResolvedToolProfile(savedProfile, "settings");
                }
            }

            return new ResolvedToolProfile(McpToolProfile.Code, "default");
        }
    }
}
