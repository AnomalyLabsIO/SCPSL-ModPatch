namespace SCPSL_ModPatch.CommandLine
{
    internal sealed class CliOptions
    {
        internal const string PATCHINFO_FILENAME = "patchinfo.json";
        public string Command { get; private init; } = "help";
        public bool Help { get; private init; }
        public string GameDirectory { get; private init; } = string.Empty;
        public string PatchInfoPath { get; private init; } = string.Empty;
        public bool ExplicitPatchInfo { get; private init; }
        public string? Profile { get; private init; }
        public bool PatchOnly { get; private init; }
        public string? CleanLauncherPath { get; private init; }
        public string? ResultPath { get; private init; }
        public string MetadataMode { get; private init; } = "write";
        public string BundleVersionMode { get; private init; } = "preserve";

        public static CliOptions Parse(string[] args)
        {
            string command = args.FirstOrDefault() ?? string.Empty;
            bool patch = command is "patch" or "plan";
            bool help = command is "--help" or "-h" or "help";
            if (!help && !patch && command is not ("inspect" or "verify" or "validate" or "unpatch"))
                throw new CliUsageException("Expected 'patch', 'plan', 'inspect', 'verify', 'validate', 'unpatch' or '--help'.");
            if (args.Length == 2 && !help && args[1] is "--help" or "-h")
                return new CliOptions { Help = true };

            Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 1; i < args.Length; i++)
            {
                string option = args[i];
                bool allowed = option switch
                {
                    "--result" => true,
                    "--game-dir" => !help && command != "validate",
                    "--patch-info" => patch || command is "validate" or "verify" or "inspect",
                    "--profile" or "--patch-only" or "--clean-launcher" or "--metadata-mode" or "--bundle-version-mode" => patch,
                    _ => false
                };
                if (!allowed)
                    throw new CliUsageException($"Unknown option '{option}'.");
                string value = string.Empty;
                if (option != "--patch-only")
                {
                    if (++i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))
                        throw new CliUsageException($"Option {option} requires a value.");
                    value = args[i];
                }
                if (!values.TryAdd(option, value))
                    throw new CliUsageException($"Option {option} was supplied more than once.");
            }

            if (!help && command != "validate" && !values.ContainsKey("--game-dir"))
                throw new CliUsageException("Required option --game-dir is missing.");
            if (!help && !values.ContainsKey("--result"))
                throw new CliUsageException("Required option --result is missing.");

            string metadataMode = values.GetValueOrDefault("--metadata-mode") ?? "write";
            if (metadataMode is not "write" and not "preserve")
                throw new CliUsageException("--metadata-mode must be 'write' or 'preserve'.");
            string bundleVersionMode = values.GetValueOrDefault("--bundle-version-mode") ?? "preserve";
            if (bundleVersionMode is not "correct" and not "preserve")
                throw new CliUsageException("--bundle-version-mode must be 'correct' or 'preserve'.");
            return new CliOptions
            {
                Command = help ? "help" : command,
                Help = help,
                MetadataMode = metadataMode,
                BundleVersionMode = bundleVersionMode,
                ExplicitPatchInfo = values.ContainsKey("--patch-info"),
                GameDirectory = values.TryGetValue("--game-dir", out string? game) ? Path.GetFullPath(game) : string.Empty,
                PatchInfoPath = Path.GetFullPath(values.GetValueOrDefault("--patch-info") ?? Path.Combine(AppContext.BaseDirectory, PATCHINFO_FILENAME)),
                Profile = values.GetValueOrDefault("--profile"),
                PatchOnly = values.ContainsKey("--patch-only"),
                CleanLauncherPath = values.TryGetValue("--clean-launcher", out string? launcher) ? Path.GetFullPath(launcher) : null,
                ResultPath = values.TryGetValue("--result", out string? result) ? Path.GetFullPath(result) : null
            };
        }
    }
}
