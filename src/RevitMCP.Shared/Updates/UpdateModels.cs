using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace RevitMCP.Shared.Updates
{
    public sealed class ReleaseEntry
    {
        [JsonPropertyName("version")]
        public string Version { get; set; } = string.Empty;

        [JsonPropertyName("date")]
        public string Date { get; set; } = string.Empty;

        [JsonPropertyName("notes")]
        public string Notes { get; set; } = string.Empty;

        [JsonPropertyName("notesByLang")]
        public Dictionary<string, string>? NotesByLang { get; set; }
    }

    public sealed class UpdateConfig
    {
        [JsonPropertyName("schemaVersion")]
        public int SchemaVersion { get; set; } = 1;

        [JsonPropertyName("version")]
        public string Version { get; set; } = "1.0.0";

        [JsonPropertyName("mcpName")]
        public string McpName { get; set; } = "RevitMCP";

        [JsonPropertyName("mcpTitle")]
        public string McpTitle { get; set; } = "Revit MCP";

        [JsonPropertyName("manifestUrl")]
        public string ManifestUrl { get; set; } = string.Empty;

        [JsonPropertyName("recentReleases")]
        public List<ReleaseEntry> RecentReleases { get; set; } = new List<ReleaseEntry>();
    }

    public sealed class UpdateManifest
    {
        [JsonPropertyName("schemaVersion")]
        public int SchemaVersion { get; set; } = 1;

        [JsonPropertyName("latestVersion")]
        public string LatestVersion { get; set; } = string.Empty;

        [JsonPropertyName("installerFile")]
        public string InstallerFile { get; set; } = string.Empty;

        [JsonPropertyName("installerUrl")]
        public string InstallerUrl { get; set; } = string.Empty;

        [JsonPropertyName("sha256")]
        public string Sha256 { get; set; } = string.Empty;

        [JsonPropertyName("sizeBytes")]
        public long SizeBytes { get; set; }

        [JsonPropertyName("releaseUrl")]
        public string ReleaseUrl { get; set; } = string.Empty;

        [JsonPropertyName("releases")]
        public List<ReleaseEntry> Releases { get; set; } = new List<ReleaseEntry>();
    }

    public sealed class AvailableUpdateInfo
    {
        [JsonPropertyName("version")]
        public string Version { get; set; } = string.Empty;

        [JsonPropertyName("installerFile")]
        public string InstallerFile { get; set; } = string.Empty;

        [JsonPropertyName("installerUrl")]
        public string InstallerUrl { get; set; } = string.Empty;

        [JsonPropertyName("sha256")]
        public string Sha256 { get; set; } = string.Empty;

        [JsonPropertyName("sizeBytes")]
        public long SizeBytes { get; set; }

        [JsonPropertyName("releaseUrl")]
        public string ReleaseUrl { get; set; } = string.Empty;

        [JsonPropertyName("releases")]
        public List<ReleaseEntry> Releases { get; set; } = new List<ReleaseEntry>();

        [JsonPropertyName("detectedAtUtc")]
        public DateTime DetectedAtUtc { get; set; }
    }

    public sealed class PendingPostInstallRecord
    {
        [JsonPropertyName("fromVersion")]
        public string FromVersion { get; set; } = string.Empty;

        [JsonPropertyName("toVersion")]
        public string ToVersion { get; set; } = string.Empty;

        [JsonPropertyName("releases")]
        public List<ReleaseEntry> Releases { get; set; } = new List<ReleaseEntry>();
    }

    /// <summary>
    /// Marker written before the installer starts and cleared only after the installed files
    /// report the target version. It lets a later background check finish an interrupted update.
    /// </summary>
    public sealed class PendingInstallRecord
    {
        [JsonPropertyName("fromVersion")]
        public string FromVersion { get; set; } = string.Empty;

        [JsonPropertyName("toVersion")]
        public string ToVersion { get; set; } = string.Empty;

        [JsonPropertyName("installerPath")]
        public string InstallerPath { get; set; } = string.Empty;

        [JsonPropertyName("sha256")]
        public string Sha256 { get; set; } = string.Empty;

        [JsonPropertyName("startedAtUtc")]
        public DateTime StartedAtUtc { get; set; }

        [JsonPropertyName("attempts")]
        public int Attempts { get; set; }
    }

    public sealed class AppliedUpdateRecord
    {
        [JsonPropertyName("fromVersion")]
        public string FromVersion { get; set; } = string.Empty;

        [JsonPropertyName("toVersion")]
        public string ToVersion { get; set; } = string.Empty;

        [JsonPropertyName("installedAtUtc")]
        public DateTime InstalledAtUtc { get; set; }

        [JsonPropertyName("releases")]
        public List<ReleaseEntry> Releases { get; set; } = new List<ReleaseEntry>();

        [JsonPropertyName("seenInPane")]
        public bool SeenInPane { get; set; }
    }

    public sealed class UpdateState
    {
        [JsonPropertyName("lastCheckedUtc")]
        public DateTime? LastCheckedUtc { get; set; }

        [JsonPropertyName("autoCheckEnabled")]
        public bool AutoCheckEnabled { get; set; } = true;

        [JsonPropertyName("autoInstallEnabled")]
        public bool AutoInstallEnabled { get; set; } = false;

        [JsonPropertyName("skippedVersion")]
        public string? SkippedVersion { get; set; }

        [JsonPropertyName("availableUpdate")]
        public AvailableUpdateInfo? AvailableUpdate { get; set; }

        [JsonPropertyName("pendingPostInstall")]
        public PendingPostInstallRecord? PendingPostInstall { get; set; }

        [JsonPropertyName("lastAppliedUpdate")]
        public AppliedUpdateRecord? LastAppliedUpdate { get; set; }

        [JsonPropertyName("preferredLanguage")]
        public string? PreferredLanguage { get; set; }

        [JsonPropertyName("lastNotifiedVersion")]
        public string? LastNotifiedVersion { get; set; }

        [JsonPropertyName("lastNotifiedUtc")]
        public DateTime? LastNotifiedUtc { get; set; }
    }
}
