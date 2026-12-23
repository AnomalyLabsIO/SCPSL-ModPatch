using SCPSL_ModPatch.PatchUtils;
using System.Reflection;

namespace SCPSL_ModPatch.CommandLine
{
    internal sealed class HeadlessResult
    {
        public int SchemaVersion { get; } = 1;
        public bool Success { get; set; }
        public int ExitCode { get; set; }
        public string Command { get; set; } = string.Empty;
        public string Stage { get; set; } = "args";
        public DateTimeOffset StartedUtc { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset CompletedUtc { get; set; }
        public string? ModPatchVersion { get; } = typeof(HeadlessResult).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        public string? PatchInfoSha256 { get; set; }
        public int? ProfileCount { get; set; }
        public string? GameVersion { get; set; }
        public string? OriginalGameBuildType { get; set; }
        public string? GameBuildType { get; set; }
        public string? Backend { get; set; }
        public string? Profile { get; set; }
        public int ProfileIndex { get; set; } = -1;
        public string? UnityVersion { get; set; }
        public int MetadataVersion { get; set; }
        public int? OriginalMetadataVersion { get; set; }
        public string? MetadataMode { get; set; }
        public bool MetadataNormalizedForParser { get; set; }
        public string? LauncherMode { get; set; }
        public string? BundleVersionMode { get; set; }
        public BundleVersionChange? BundleVersion { get; set; }
        public GameInstallation? Installation { get; set; }
        public string? RestoreScope { get; set; }
        public CommandError? Error { get; set; }
        public string? Help { get; set; }
        public List<PatchOutcome> Patches { get; } = new List<PatchOutcome>();
        public List<string> PlannedFiles { get; } = new();
        public List<FileChange> ModifiedFiles { get; } = new List<FileChange>();
        public List<string> Warnings { get; } = new List<string>();

        // A failed or incomplete final observation must leave ModLaunch's recovery evidence intact.
        internal IReadOnlyList<FileChange>? Checkpoint { get; set; }
        internal bool CanPublish => Checkpoint == null ||
            Success && Warnings.Count == 0 && ModifiedFiles.Count == Checkpoint.Count && Checkpoint.All(ModifiedFiles.Contains);
    }

    internal sealed record BundleVersionChange(string Path, string Before, string After, string Status);
}
