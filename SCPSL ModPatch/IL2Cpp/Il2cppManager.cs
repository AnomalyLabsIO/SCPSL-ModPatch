using Il2CppDumper;
using SCPSL_ModPatch.PatchUtils;
using System.IO.Hashing;
using System.Security.Cryptography;

namespace SCPSL_ModPatch.IL2Cpp
{
    internal class Il2cppManager
    {
        public const string IL2CPP_LOAD_ERROR_MESSAGE = "The IL2CPP game files could not be loaded.\r\n" +
            "Check the game folder and initial patch profile.";

        static readonly System.Text.Json.JsonSerializerOptions _scriptJsonOptions = new System.Text.Json.JsonSerializerOptions()
        {
            IncludeFields = true,
        };

        Il2Cpp? _il2Cpp;
        Metadata? _metadata;
        readonly byte[] _gameAssemblyData;
        ScriptJson? _scriptJson;
        Dictionary<string, ScriptMethod>? _methodsDictionary;
        Dictionary<string, IReadOnlyCollection<ulong>>? _methodAddresses;
        NativeMethodMap? _nativeMethodMap;
        string? _nativeMethodMapSha256;
        readonly bool _interactive;
        public string OriginalAssemblySha256 { get; }
        internal string SavedAssemblySha256 { get; set; }
        public bool IsIl2cppLoaded { get => _il2Cpp != null; }
        public Il2Cpp IL2CPP
        {
            get
            {
                if (_il2Cpp == null)
                    throw new NullReferenceException("IL2CPP is not loaded or not loaded properly.");
                return _il2Cpp;
            }
        }
        public Metadata Metadata
        {
            get
            {
                if (_metadata == null)
                    throw new InvalidOperationException("Metadata is not loaded or not loaded properly.");
                return _metadata;
            }
        }
        public ScriptJson ScriptJson
        {
            get
            {
                if (_scriptJson == null)
                    throw new NullReferenceException("ScriptJson is not loaded or not loaded properly.");
                return _scriptJson;
            }
        }

        public IReadOnlyDictionary<string, ScriptMethod> MethodsDictionary
        {
            get
            {
                if (_methodsDictionary == null)
                    throw new NullReferenceException("MethodsDictionary is not loaded or not loaded properly.");
                return _methodsDictionary;
            }
        }

        public Il2cppManager(byte[] gameAssemblyData, bool interactive = true)
        {
            _gameAssemblyData = gameAssemblyData;
            _interactive = interactive;
            OriginalAssemblySha256 = Convert.ToHexString(SHA256.HashData(gameAssemblyData));
            SavedAssemblySha256 = OriginalAssemblySha256;
        }

        private void LoadOwnedMetadata(byte[] parserMetadata, double? metadataVersion, HashSet<string>? requestedMethods)
        {
            byte[] gameAssemblyData = _gameAssemblyData;
            if (gameAssemblyData == null || gameAssemblyData.Length == 0)
            {
                throw new ArgumentException("GameAssembly data is null or empty.");
            }

            Config il2cppConfig = new Config();
            if (metadataVersion != null)
            {
                il2cppConfig.ForceIl2CppVersion = true;
                il2cppConfig.ForceVersion = metadataVersion.Value;
            }

            byte[] originalHash = XxHash128.Hash(gameAssemblyData);
            _il2Cpp = null;
            _metadata = null;
            _scriptJson = null;
            _methodsDictionary = null;
            _methodAddresses = null;
            InvalidateNativeMethodMap();

            try
            {
                Il2CppDumperWorker.Init(gameAssemblyData, parserMetadata, il2cppConfig, out _metadata, out _il2Cpp, _interactive);
                if (_metadata.Version == 39)
                {
                    Console.WriteLine("Mapping IL2CPP metadata v39 methods...");
                    _scriptJson = V39MethodMap.Create(_metadata, _il2Cpp, gameAssemblyData, requestedMethods);
                    Console.WriteLine($"Retained {_scriptJson.ScriptMethod.Count} native methods.");
                }
                else if (_metadata.Version == 31 && requestedMethods != null)
                {
                    // Only a requested but missing default reader needs legacy labels and strings.
                    var methods = V31MethodMap.Create(_metadata, _il2Cpp, requestedMethods);
                    if (!requestedMethods.Contains(GameVersionMethodInfo.DefaultName) ||
                        methods.ScriptMethod.Any(method => method.Name == GameVersionMethodInfo.DefaultName))
                        _scriptJson = methods;
                }
            }
            catch (Exception ex) when (ex is not FileIsProtectedException)
            {
                _il2Cpp = null;
                throw new Il2cppInitException($"{IL2CPP_LOAD_ERROR_MESSAGE}{Environment.NewLine}{ex.Message}");
            }

            byte[] finalHash = XxHash128.Hash(gameAssemblyData);

            bool isHashTheSame = originalHash.SequenceEqual(finalHash);
            if (!isHashTheSame)
            {
                throw new Exception("The hash isn't the same. Looks like Il2cppDumper modified the GameAssembly data.");
            }
        }

        public void LoadIl2cpp(string metadataPath, double? metadataVersion = null, byte[]? metadataData = null)
        {
            // External callers keep their own buffer. The parser uses a writable stream.
            LoadOwnedMetadata(metadataData == null ? File.ReadAllBytes(metadataPath) : (byte[])metadataData.Clone(),
                metadataVersion, null);
        }

        public async Task LoadIl2cppAsync(string metadataPath, double? metadataVersion = null, byte[]? metadataData = null)
        {
            await Task.Run(() => LoadIl2cpp(metadataPath, metadataVersion, metadataData));
        }

        internal async Task LoadSessionAsync(byte[] parserMetadata, HashSet<string>? requestedMethods)
        {
            await Task.Run(() => LoadOwnedMetadata(parserMetadata, null, requestedMethods)).ConfigureAwait(false);
            if (_scriptJson == null)
                _scriptJson = await LoadLegacyDumpAsync().ConfigureAwait(false);
            GetMethodsDictionary();
        }

        private async Task<ScriptJson> LoadLegacyDumpAsync()
        {
            string directory = Path.Combine(Path.GetTempPath(), "SCPSL-ModPatch", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                Il2CppDumperWorker.Dump(Metadata, IL2CPP, directory + Path.DirectorySeparatorChar);
                // Release the legacy generator's large temporary graph before reading script.json.
                GC.Collect();
                GC.WaitForPendingFinalizers();
                using var stream = File.OpenRead(Path.Combine(directory, "script.json"));
                return await System.Text.Json.JsonSerializer.DeserializeAsync<ScriptJson>(stream, _scriptJsonOptions).ConfigureAwait(false)
                    ?? throw new InvalidDataException("Couldn't deserialize JSON file.");
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        public void GetMethodsDictionary()
        {
            _methodsDictionary = new Dictionary<string, ScriptMethod>();
            _methodAddresses = null;
            foreach (ScriptMethod method in ScriptJson.ScriptMethod)
                _methodsDictionary.TryAdd(method.Name, method);
        }

        /// <summary>
        /// Refreshes native addresses before using the exposed script method list.
        /// </summary>
        internal void RefreshMethodAddresses()
        {
            _methodAddresses = new Dictionary<string, IReadOnlyCollection<ulong>>();
            foreach (ScriptMethod method in ScriptJson.ScriptMethod)
                AddMethodAddress(method);
        }

        private void AddMethodAddress(ScriptMethod method)
        {
            if (!_methodAddresses!.TryGetValue(method.Name, out IReadOnlyCollection<ulong>? addresses))
                _methodAddresses.Add(method.Name, new ulong[] { method.Address });
            else if (addresses is HashSet<ulong> distinctAddresses)
                distinctAddresses.Add(method.Address);
            else if (!addresses.Contains(method.Address))
                _methodAddresses[method.Name] = new HashSet<ulong>(addresses) { method.Address };
        }

        /// <summary>
        /// Gets distinct native addresses without discarding ambiguous method names.
        /// </summary>
        internal IReadOnlyCollection<ulong> GetDistinctMethodAddresses(string methodName)
        {
            if (_methodAddresses == null)
                RefreshMethodAddresses();
            if (_methodAddresses!.TryGetValue(methodName, out IReadOnlyCollection<ulong>? addresses))
                return addresses;
            return Array.Empty<ulong>();
        }

        /// <summary>
        /// Reuses native ranges only while the supplied image is unchanged.
        /// </summary>
        internal NativeMethodMap GetNativeMethodMap(byte[] image)
        {
            if (!ReferenceEquals(image, _gameAssemblyData))
                return new NativeMethodMap(image);
            string sha256 = PatchTargetResolver.ComputeSha256(image);
            if (_nativeMethodMap == null || !string.Equals(_nativeMethodMapSha256, sha256, StringComparison.Ordinal))
            {
                NativeMethodMap methodMap = new NativeMethodMap(image);
                _nativeMethodMap = methodMap;
                _nativeMethodMapSha256 = sha256;
            }
            return _nativeMethodMap;
        }

        /// <summary>
        /// Discards native ranges before changing the loaded image.
        /// </summary>
        internal void InvalidateNativeMethodMap()
        {
            _nativeMethodMap = null;
            _nativeMethodMapSha256 = null;
        }

        public async Task GetMethodsDictionaryAsync()
        {
            await Task.Run(() => GetMethodsDictionary());
        }
    }
}
