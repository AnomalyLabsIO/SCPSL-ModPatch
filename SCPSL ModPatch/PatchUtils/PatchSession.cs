using SCPSL_ModPatch.IL2Cpp;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace SCPSL_ModPatch.PatchUtils
{
    /// <summary>
    /// Loads and verifies a patch configuration for the original game files.
    /// </summary>
    internal sealed class PatchSession
    {
        public byte[] AssemblyData { get; }
        public Il2cppManager Manager { get; }
        public VersionRangeInfo Target { get; }
        public GameVersion? DetectedVersion { get; }
        public string MetadataPath { get; }
        public string OriginalMetadataSha256 { get; }
        public bool MetadataNormalizedForParser => OriginalMetadataSha256 != _normalizedMetadataSha256;
        private readonly string _normalizedMetadataSha256;
        private readonly int _metadataVersion;
        private string _savedMetadataSha256;
        private string? _patchInfoSha256;

        private PatchSession(byte[] assemblyData, Il2cppManager manager, VersionRangeInfo target,
            GameVersion? detectedVersion, string metadataPath, string originalMetadataSha256, string normalizedMetadataSha256)
        {
            AssemblyData = assemblyData;
            Manager = manager;
            Target = target;
            DetectedVersion = detectedVersion;
            MetadataPath = metadataPath;
            OriginalMetadataSha256 = originalMetadataSha256;
            _metadataVersion = target.metadataVersion;
            _normalizedMetadataSha256 = normalizedMetadataSha256;
            _savedMetadataSha256 = originalMetadataSha256;
        }

        /// <summary>
        /// Loads the game files and selects their complete patch configuration.
        /// </summary>
        public static async Task<PatchSession> LoadAsync(string gamePath, PatchInfo info, VersionRangeInfo? bootstrap,
            bool interactive = true)
        {
            gamePath = Path.GetFullPath(gamePath);
            PatchTargetResolver.Validate(info);
            string assemblyPath = Path.Combine(gamePath, "GameAssembly.dll");
            byte[] assemblyData = await Patcher.GetGameAssemblyDataAsync(assemblyPath).ConfigureAwait(false);
            Il2cppManager manager = new Il2cppManager(assemblyData, interactive);
            string originalSha256 = manager.OriginalAssemblySha256;
            VersionRangeInfo? hashTarget = PatchTargetResolver.ResolveHash(info, originalSha256);
            bool automatic = hashTarget == null && bootstrap == null;
            string? unityVersion = automatic ? ReadUnityVersion(gamePath) : null;

            string metadataPath = Path.Combine(gamePath, "SCPSL_Data", "il2cpp_data", "Metadata", "global-metadata.dat");
            byte[] metadata = await File.ReadAllBytesAsync(metadataPath).ConfigureAwait(false);
            if (metadata.Length < 8)
                throw new InvalidDataException("global-metadata.dat must contain at least 8 bytes for its signature and metadata version.");
            if (BinaryPrimitives.ReadUInt32LittleEndian(metadata) != 0xFAB11BAF)
                throw new InvalidDataException("Invalid global-metadata.dat signature.");
            string originalMetadataSha256 = PatchTargetResolver.ComputeSha256(metadata);
            // An explicit bootstrap can resolve to a different profile with the same schema.
            VersionRangeInfo[] candidates = hashTarget != null ? new[] { hashTarget } :
                GetUnityCandidates(info, unityVersion);
            bootstrap = hashTarget ?? bootstrap ?? ResolveBootstrap(candidates, BitConverter.ToInt32(metadata, 4));
            if (bootstrap == null)
                throw new InvalidDataException("No initial parser configuration matches the Unity player and metadata; select an initial patch profile.");
            if (hashTarget == null && bootstrap.gameAssemblySha256 != null)
                throw new InvalidDataException("The selected SHA-256 target does not match GameAssembly.dll.");

            var compatible = candidates.Where(candidate => candidate.metadataVersion == bootstrap.metadataVersion);
            if (!candidates.Contains(bootstrap))
                compatible = compatible.Append(bootstrap);
            string normalizedHash = await LoadManagerAsync(manager, metadata, bootstrap.metadataVersion,
                originalMetadataSha256, compatible).ConfigureAwait(false);
            GameVersion? detectedVersion;
            VersionRangeInfo target;
            if (automatic)
            {
                (target, detectedVersion) = ResolveDetectedTarget(info, originalSha256, compatible,
                    candidate => ReadGameVersion(assemblyPath, assemblyData, manager, candidate, interactive, verifyNativeReader: true));
            }
            else
            {
                detectedVersion = ReadGameVersion(assemblyPath, assemblyData, manager, bootstrap, interactive);
                target = PatchTargetResolver.Resolve(info, originalSha256, GetNumericVersion(detectedVersion));
            }
            if (!ReferenceEquals(target, bootstrap))
            {
                if (target.metadataVersion != bootstrap.metadataVersion)
                {
                    // The first parser owns its writable buffer. Verify a fresh input before retrying.
                    metadata = await File.ReadAllBytesAsync(metadataPath).ConfigureAwait(false);
                    if (PatchTargetResolver.ComputeSha256(metadata) != originalMetadataSha256)
                        throw new IOException("Metadata changed while selecting the patch target.");
                    normalizedHash = await LoadManagerAsync(manager, metadata, target.metadataVersion,
                        originalMetadataSha256, new[] { target }).ConfigureAwait(false);
                }
                GameVersion? confirmedVersion = ReadGameVersion(assemblyPath, assemblyData, manager, target, interactive, verifyNativeReader: automatic);
                if (detectedVersion.HasValue && confirmedVersion.HasValue && !detectedVersion.Value.Equals(confirmedVersion.Value))
                    throw new InvalidDataException("The selected patch target's version reader disagrees with the detected game version.");
                detectedVersion = confirmedVersion ?? detectedVersion;
            }
            if (!ReferenceEquals(PatchTargetResolver.Resolve(info, originalSha256, GetNumericVersion(detectedVersion)), target))
                throw new InvalidDataException("The patch target changed after reloading its configuration.");

            return new PatchSession(assemblyData, manager, target, detectedVersion, metadataPath,
                originalMetadataSha256, normalizedHash) { _patchInfoSha256 = info.SourceSha256 };
        }

        /// <summary>
        /// Saves an explicitly prepared GUI edit, checking metadata before either file changes.
        /// Loading alone never writes the original metadata. This is not a multi-file transaction.
        /// </summary>
        public void SaveGameAssemblyAndMetadata(Patcher patcher)
        {
            bool writeMetadata = _normalizedMetadataSha256 != _savedMetadataSha256;
            using FileStream metadata = new FileStream(MetadataPath, FileMode.Open,
                writeMetadata ? FileAccess.ReadWrite : FileAccess.Read, FileShare.None);
            using SHA256 hash = SHA256.Create();
            if (Convert.ToHexString(hash.ComputeHash(metadata)) != _savedMetadataSha256)
                throw new IOException("Metadata changed on disk after loading. Press Load game again before saving.");

            SaveGameAssembly(patcher);
            if (writeMetadata)
            {
                WriteMetadataVersion(metadata);
                metadata.Flush();
                _savedMetadataSha256 = _normalizedMetadataSha256;
            }
        }

        internal void SaveGameAssembly(Patcher patcher) => patcher.SaveGameAssembly(_patchInfoSha256);

        internal void WriteMetadataVersion(FileStream metadata)
        {
            Span<byte> version = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(version, _metadataVersion);
            metadata.Position = 4;
            metadata.Write(version);
        }

        private static async Task<string> LoadManagerAsync(Il2cppManager manager, byte[] metadata, int schema,
            string originalHash, IEnumerable<VersionRangeInfo> candidates)
        {
            // Capture the save identity before handing the only metadata buffer to the parser.
            string normalizedHash = originalHash;
            if (BitConverter.ToInt32(metadata, 4) != schema)
            {
                BinaryPrimitives.WriteInt32LittleEndian(metadata.AsSpan(4), schema);
                normalizedHash = PatchTargetResolver.ComputeSha256(metadata);
            }
            var requested = schema is 31 or 39 ? RequestedMethods(candidates) : null;
            await manager.LoadSessionAsync(metadata, requested).ConfigureAwait(false);
            return normalizedHash;
        }

        internal static HashSet<string> RequestedMethods(IEnumerable<VersionRangeInfo> candidates)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var profile in candidates)
            {
                if (profile.methods.gameVersionMethod is { } reader) names.Add(reader.name);
                foreach (var method in profile.methods.patchMethods)
                {
                    names.Add(method.name);
                    if (!string.IsNullOrEmpty(method.patchifnotexists)) names.Add(method.patchifnotexists);
                }
            }
            return names;
        }

        private static GameVersion? ReadGameVersion(string assemblyPath, byte[] assemblyData, Il2cppManager manager,
            VersionRangeInfo target, bool interactive, bool verifyNativeReader = false)
        {
            if (target.methods.gameVersionMethod == null)
                return null;
            Patcher reader = new Patcher(assemblyPath, assemblyData, manager, target, interactive);
            if (target.methods.gameVersionMethod.autoFindOffsets)
                reader.AutoFindGameVersionOffsets();
            if (verifyNativeReader)
                reader.VerifyGameVersionReader();
            return reader.GetGameVersion();
        }

        private static Version? GetNumericVersion(GameVersion? version)
        {
            if (!version.HasValue)
                return null;
            return new Version(version.Value.major, version.Value.minor, version.Value.revision);
        }

        /// <summary>
        /// Gets the Unity version from the game player library.
        /// </summary>
        internal static string? ReadUnityVersion(string gamePath)
        {
            string playerPath = Path.Combine(gamePath, "UnityPlayer.dll");
            if (!File.Exists(playerPath))
                return null;
            return ParseUnityVersion(FileVersionInfo.GetVersionInfo(playerPath).ProductVersion);
        }

        /// <summary>
        /// Preserves either Unity's release label or its numeric Windows resource version.
        /// The fourth numeric component is a build identifier, not an f/b release number.
        /// </summary>
        internal static string? ParseUnityVersion(string? productVersion)
        {
            string version = Regex.Match(productVersion ?? string.Empty,
                @"^\d+\.\d+\.\d+(?:[abfp]\d+|\.\d+)?(?=$|[^0-9A-Za-z.])").Value;
            return version.Length == 0 ? null : version;
        }

        private static bool MatchesUnityVersion(string launcherPath, string unityVersion)
        {
            bool numeric = Regex.IsMatch(unityVersion, @"^\d+\.\d+\.\d+(?:\.\d+)?$");
            string numericPrefix = string.Join(".", unityVersion.Split('.').Take(3));
            return launcherPath.Replace('\\', '/').Split('/').Any(component =>
                numeric ? ParseUnityVersion(component) is string version &&
                    Regex.Match(version, @"^\d+\.\d+\.\d+").Value == numericPrefix
                    : component == unityVersion);
        }

        internal static VersionRangeInfo[] GetUnityCandidates(PatchInfo info, string? unityVersion)
        {
            // Unity identifies parser candidates, never the final game target or launcher.
            return info.versionRanges.Where(target => target.gameAssemblySha256 == null &&
                (string.IsNullOrEmpty(unityVersion) || MatchesUnityVersion(target.cleanLauncherPath, unityVersion))).ToArray();
        }

        /// <summary>
        /// Chooses shared parser settings independently of native version-reader offsets.
        /// </summary>
        internal static VersionRangeInfo? ResolveUnityBootstrap(PatchInfo info, string? unityVersion, int? metadataVersion = null)
        {
            return ResolveBootstrap(GetUnityCandidates(info, unityVersion), metadataVersion);
        }

        private static VersionRangeInfo? ResolveBootstrap(VersionRangeInfo[] candidates, int? metadataVersion)
        {
            if (candidates.Length == 0)
                return null;
            int schema = candidates[0].metadataVersion;
            if (candidates.Any(target => target.metadataVersion != schema))
                return candidates.FirstOrDefault(target => target.metadataVersion == metadataVersion);
            return candidates[0];
        }

        private static (string Name, bool Auto, int Major, int Minor, int Revision, int Type, bool DemoTypes)? ReaderIdentity(VersionRangeInfo target)
        {
            GameVersionMethodInfo? reader = target.methods.gameVersionMethod;
            if (reader == null)
                return null;
            // Auto-discovered offsets are mutable results, not reader configuration.
            return (reader.name, reader.autoFindOffsets,
                reader.autoFindOffsets ? 0 : reader.majorOffset,
                reader.autoFindOffsets ? 0 : reader.minorOffset,
                reader.autoFindOffsets ? 0 : reader.revisionOffset,
                reader.autoFindOffsets ? 0 : reader.typeOffset, reader.hasDemoBuildTypes);
        }

        /// <summary>
        /// Accepts only a native identity read by the configuration of its resolved target.
        /// Multiple self-consistent identities are a real ambiguity, not a profile-order tie.
        /// </summary>
        internal static (VersionRangeInfo Target, GameVersion? Version) ResolveDetectedTarget(PatchInfo info, string originalSha256,
            IEnumerable<VersionRangeInfo> parserCandidates, Func<VersionRangeInfo, GameVersion?> readVersion)
        {
            VersionRangeInfo? hashTarget = PatchTargetResolver.ResolveHash(info, originalSha256);
            if (hashTarget != null)
                return (hashTarget, readVersion(hashTarget));
            VersionRangeInfo[] candidates = parserCandidates.ToArray();
            VersionRangeInfo? selected = null;
            GameVersion? detected = null;
            foreach (var readers in candidates.GroupBy(ReaderIdentity))
            {
                if (readers.Key == null)
                    continue;
                GameVersion? version;
                try
                {
                    version = readVersion(readers.First());
                }
                catch (Exception error) when (error is GameVersionNotFoundException or IndexOutOfRangeException or InvalidDataException)
                {
                    // A reader for another native layout is not evidence of this game version.
                    continue;
                }
                if (!version.HasValue)
                    continue;
                VersionRangeInfo? target = PatchTargetResolver.ResolveOrDefault(info, originalSha256, GetNumericVersion(version));
                if (target == null || !candidates.Contains(target) || ReaderIdentity(target) != readers.Key)
                    continue;
                if (selected != null)
                    throw new InvalidDataException("Native version readers identify multiple patch targets; select an initial patch profile.");
                selected = target;
                detected = version;
            }
            if (selected == null)
                throw new InvalidDataException("No native version reader identifies a matching patch target.");
            return (selected, detected);
        }
    }
}
