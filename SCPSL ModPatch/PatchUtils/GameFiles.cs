using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using SCPSL.ModPatch.Format;
using SCPSL_ModPatch.CommandLine;

namespace SCPSL_ModPatch.PatchUtils;

/// <summary>Portable recovery state for the files ModPatch changed. Never follows paths supplied by a receipt.</summary>
internal sealed record GameInstallation(string Status, bool Managed, bool HasBackup, bool CanUnpatch, bool DllOnly,
    string? GameVersion, string? GameBuildType, int? MetadataVersion, string? UnityVersion,
    string? Profile, string? PatchInfoSha256, string? ModPatchVersion, bool PlayerCompatible)
{
    internal static GameInstallation Inspect(string gamePath, bool verify = false) => new GameFiles(gamePath).Inspect(verify);
    internal static bool Unpatch(string gamePath) => new GameFiles(gamePath).Unpatch();
}

internal sealed class GameFiles
{
    private const string Dll = "GameAssembly.dll", Player = "SCPSL.exe";
    private const string Metadata = "SCPSL_Data/il2cpp_data/Metadata/global-metadata.dat";
    private const string Bundle = UnityBundleVersionCorrection.RelativePath;
    private const string State = ".modpatch/state.json";
    private const string ManagedState = ".modlaunch/backup-state.json";
    private static readonly string[] Paths = { Dll, Player, Metadata, Bundle };
    internal static IEnumerable<string> NativeInputs => Paths.Append("UnityPlayer.dll");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _root;

    // Input is the pre-transaction value. Before always identifies the original, even across multiple edits.
    private sealed record Entry(string Path, string? BeforeSha256, string? InputSha256, string? AfterSha256);
    private sealed record Journal(int SchemaVersion, string Phase, bool DllOnly, Entry[] Files);

    internal GameFiles(string root) => _root = Path.GetFullPath(root);

    private string Local(string relative)
    {
        string path = _root;
        foreach (var component in relative.Split('/'))
        {
            path = Path.Combine(path, component);
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException($"A game or backup file is a link: {path}");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return path;
    }

    private string Backup(string hash) => Local(".modpatch/originals/" + hash);
    private string Temporary() => Local($".modpatch-{Guid.NewGuid():N}.tmp");

    private FileStream Lock()
    {
        if (!Directory.Exists(_root)) throw new DirectoryNotFoundException(_root);
        return new FileStream(Local(".modpatch.lock"), FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    internal static string? Hash(string path)
    {
        if (Directory.Exists(path)) throw new IOException($"Expected a file at {path}.");
        if (!File.Exists(path)) return null;
        using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream));
    }

    private static void Require(string path, string? expected)
    {
        if (Hash(path) != expected)
            throw new IOException($"File changed or missing: {path}. No unrecognized changes will be overwritten.");
    }

    private Journal? Read()
    {
        string path = Local(State);
        if (!File.Exists(path)) return null;
        var state = JsonSerializer.Deserialize<Journal>(File.ReadAllBytes(path), Json);
        static bool Valid(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit) && hash == hash.ToUpperInvariant();
        if (state == null || state.SchemaVersion != 1 || state.Phase is not ("pending" or "applied" or "restoring") ||
            state.Files is not { Length: >= 1 and <= 4 } || state.Files.Any(e => e == null || !Paths.Contains(e.Path) ||
                !Valid(e.AfterSha256) || !(e.Path == Player && e.BeforeSha256 == null || Valid(e.BeforeSha256)) ||
                !(e.Path == Player && e.InputSha256 == null || Valid(e.InputSha256))) ||
            !state.Files.Any(e => e.Path == Dll) || state.Files.Select(e => e.Path).Distinct().Count() != state.Files.Length)
            throw new InvalidDataException("Invalid ModPatch recovery inventory.");
        return state;
    }

    private void Publish(Journal? state)
    {
        string path = Local(State);
        if (state == null) { File.Delete(path); return; }
        string temp = Temporary();
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, state, Json);
                output.Flush(true);
            }
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    internal GameInstallation Inspect(bool verify)
    {
        bool managed = File.Exists(Local(ManagedState));
        var state = managed ? null : Read();
        bool pending = state != null && state.Phase != "applied";
        var receipt = PatchReceipt.Read(Local(Dll));
        bool changed = !pending && state != null && (receipt == null ||
            state.Files.Any(e => Hash(Local(e.Path)) != e.AfterSha256) ||
            !string.Equals(receipt.BaseDllSha256, state.Files.Single(e => e.Path == Dll).BeforeSha256, StringComparison.OrdinalIgnoreCase));
        if (verify)
        {
            if (changed || pending) throw new InvalidDataException("Game files changed or an operation is incomplete.");
            if (state != null) VerifyBackups(state);
            else if (!managed && receipt != null) _ = receipt.Recover(Local(Dll));
        }
        string status = pending ? "recovery-required" : changed ? "changed" : receipt?.Status ?? "original";
        return new GameInstallation(status, managed, state != null,
            !managed && !changed && (state != null || receipt != null), state?.DllOnly ?? (!managed && receipt != null),
            receipt?.GameVersion, receipt?.GameBuildType, receipt?.MetadataVersion, receipt?.UnityVersion ?? PatchSession.ReadUnityVersion(_root),
            receipt?.Profile, receipt?.PatchInfoSha256, receipt?.ModPatchVersion, !changed && !pending && receipt?.PlayerCompatible == true);
    }

    private void VerifyBackups(Journal state)
    {
        foreach (var entry in state.Files)
            if (entry.BeforeSha256 is string hash) Require(Backup(hash), hash);
    }

    internal static void VerifyDefinitions(string root, VersionRangeInfo profile)
    {
        var record = PatchReceipt.Read(Path.Combine(root, Dll)) ?? throw new InvalidDataException("Missing patch receipt.");
        var definitions = profile.methods.patchMethods;
        var applied = new HashSet<int>();
        bool overridden = false;
        foreach (var group in record.Methods)
        foreach (var write in group.Writes)
        {
            if (write.PatchMethodIndex is int index)
            {
                if (index >= definitions.Length || group.MethodName != definitions[index].name)
                    throw new InvalidDataException("A recorded method does not match the selected definition.");
                applied.Add(index);
                var method = definitions[index];
                // Verification never executes an external assembler. Its output is covered by the file hashes.
                if (write.AfterHex == null || method.patchData.Contains("[FASM:")) continue;
                byte[] data = Convert.FromHexString(Patcher.PreparePatchData(method.patchData, false));
                byte[] actual = Convert.FromHexString(write.AfterHex);
                if (actual.Length != (method.patchSize ?? data.Length) || !actual.AsSpan().StartsWith(data) ||
                    actual.Skip(data.Length).Any(b => b != 0x90))
                    throw new InvalidDataException($"Saved bytes disagree with the definition for {method.name}.");
            }
            else if (write.Source == "buildTypeOverride")
            {
                if (overridden || group.MethodName != profile.methods.gameVersionMethod?.name ||
                    profile.buildTypeOverride != Convert.FromHexString(write.AfterHex!)[0])
                    throw new InvalidDataException("The saved build type disagrees with the definition.");
                overridden = true;
            }
        }
        if (overridden != profile.buildTypeOverride.HasValue)
            throw new InvalidDataException("The saved build-type override is incomplete.");
        for (int i = 0; i < definitions.Length; i++)
            if (!applied.Contains(i) && !definitions[i].nowarning && string.IsNullOrEmpty(definitions[i].patchifnotexists))
                throw new InvalidDataException($"Required patch is absent: {definitions[i].name}.");
    }

    // Only an active ModLaunch attempt may delegate file ownership to its own verified backup.
    private bool Managed(string? report)
    {
        if (!File.Exists(Local(ManagedState))) return false;
        if (report != null)
        {
            using var state = JsonDocument.Parse(File.ReadAllBytes(Local(ManagedState)));
            if (state.RootElement.TryGetProperty("pendingPatch", out var pending) && pending.ValueKind == JsonValueKind.Object &&
                pending.TryGetProperty("attempt", out var value) && value.GetString() is string id && Guid.TryParseExact(id, "N", out _) &&
                string.Equals(Local($".modlaunch/patch-reports/{id}.json.engine.json"), report, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        throw new InvalidOperationException("ModLaunch manages this game copy. Use ModLaunch to patch or restore it.");
    }

    private void Retain(string source, string hash)
    {
        string path = Backup(hash);
        if (!File.Exists(path))
        {
            string temp = Temporary();
            try
            {
                File.Copy(source, temp);
                Require(temp, hash);
                File.Move(temp, path);
            }
            finally { File.Delete(temp); }
        }
        Require(path, hash);
    }

    internal void Apply(Patcher patcher, string assemblyHash, string metadataHash, string patchInfoHash,
        byte[]? launcher, int? metadataVersion, UnityBundleVersionCorrection? bundle, string? report,
        Action<IReadOnlyList<FileChange>>? checkpoint)
    {
        using var held = Lock();
        bool managed = Managed(report);
        var prior = managed ? null : Read();
        if (prior != null)
        {
            if (prior.Phase != "applied") throw new IOException("Run Unpatch to recover the interrupted operation first.");
            foreach (var e in prior.Files) Require(Local(e.Path), e.AfterSha256);
            VerifyBackups(prior);
        }
        CheckDestinations();
        Require(Local(Metadata), metadataHash);
        Require(Local(Dll), assemblyHash);
        var stage = new Dictionary<string, string>();
        string Stage(string name) => stage[name] = Temporary();
        try
        {
            string playerPath = Local(Player);
            string? playerHash = launcher == null ? null : Hash(playerPath);
            string outputHash = patcher.StageAssembly(patchInfoHash, Stage(Dll));
            Require(stage[Dll], outputHash);
            var stamp = PatchReceipt.Read(stage[Dll]) ?? throw new InvalidDataException("Missing staged patch receipt.");
            if (managed && !stamp.PlayerCompatible)
                throw new InvalidDataException("The staged patch lacks a numeric game version or a configured method write.");
            if (stamp.Status == "reverted" && !patcher.IsPatch && prior != null)
            {
                Restore(prior);
                patcher.Saved(Hash(Local(Dll))!);
                return;
            }
            if (metadataVersion.HasValue)
            {
                byte[] data = File.ReadAllBytes(Local(Metadata));
                if (PatchTargetResolver.ComputeSha256(data) != metadataHash) throw new IOException("Metadata changed before saving.");
                BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), metadataVersion.Value);
                File.WriteAllBytes(Stage(Metadata), data);
            }
            if (launcher != null) File.WriteAllBytes(Stage(Player), launcher);
            if (bundle?.Status == "applied") File.WriteAllBytes(Stage(Bundle), bundle.Output);

            var entries = prior?.Files.ToDictionary(e => e.Path, e => e with { InputSha256 = e.AfterSha256 }) ?? new();
            var changes = new List<FileChange>();
            bool dllOnly = prior?.DllOnly ?? false;
            if (!managed) Directory.CreateDirectory(Local(".modpatch/originals"));
            foreach (var pair in stage)
            {
                string name = pair.Key, path = Local(name);
                string? input = name switch { Dll => assemblyHash, Metadata => metadataHash, Player => playerHash, _ => bundle!.OriginalSha256 };
                Require(path, input);
                string next = Hash(pair.Value)!;
                if (input == next) continue;
                string? original = input;
                if (entries.TryGetValue(name, out var previous)) original = previous.BeforeSha256;
                else if (!managed && input != null)
                {
                    if (name == Dll && !string.Equals(input, stamp.BaseDllSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        original = stamp.BaseDllSha256.ToUpperInvariant();
                        var legacy = PatchReceipt.Read(path);
                        dllOnly = legacy != null;
                        if (legacy == null)
                        {
                            string backup = Directory.EnumerateFiles(_root, $"GameAssembly.dll.before-unpack-{input}-{original}-*.bak").First();
                            Retain(Local(Path.GetFileName(backup)), original);
                        }
                        else RetainRecovered(legacy);
                    }
                    else Retain(path, input);
                }
                entries[name] = new(name, original, input, next);
                changes.Add(new(path, input, next));
            }
            if (changes.Count == 0) return;
            if (entries[Dll].BeforeSha256 != stamp.BaseDllSha256.ToUpperInvariant())
                throw new InvalidDataException("Original DLL identity changed during preparation.");
            Require(Local(Metadata), metadataHash);
            if (bundle != null) Require(Local(Bundle), bundle.OriginalSha256);
            CheckDestinations();
            var journal = new Journal(1, "pending", dllOnly, entries.Values.ToArray());
            if (managed) (checkpoint ?? throw new InvalidOperationException("Missing ModLaunch checkpoint."))(changes);
            else Publish(journal);
            Install(stage, journal, prior, managed);
            patcher.Saved(outputHash);
        }
        finally { foreach (string file in stage.Values) File.Delete(file); }
    }

    private void CheckDestinations() =>
        HeadlessCommand.EnsureDistinctNativeFiles(NativeInputs.Select(Local).ToArray());

    private void Install(Dictionary<string, string> stage, Journal journal, Journal? prior, bool managed)
    {
        var written = new Stack<(Entry Entry, string? Displaced)>();
        try
        {
            // Publish the DLL receipt last, after all companion files are in place.
            foreach (var entry in journal.Files.OrderBy(e => e.Path == Dll))
            {
                if (entry.InputSha256 == entry.AfterSha256) continue;
                string path = Local(entry.Path);
                Require(path, entry.InputSha256);
                string? old = entry.InputSha256 == null ? null : Temporary();
                if (old == null) File.Move(stage[entry.Path], path);
                else File.Replace(stage[entry.Path], path, old);
                written.Push((entry, old));
                if (old != null) Require(old, entry.InputSha256);
            }
            foreach (var entry in journal.Files) Require(Local(entry.Path), entry.AfterSha256);
            if (!managed) Publish(journal with { Phase = "applied" });
        }
        catch
        {
            foreach (var (entry, old) in written)
            {
                string path = Local(entry.Path);
                Require(path, entry.AfterSha256);
                if (old == null) File.Delete(path);
                else File.Replace(old, path, null);
                Require(path, entry.InputSha256);
            }
            if (!managed) Publish(prior);
            throw;
        }
        foreach (var (_, old) in written) if (old != null) File.Delete(old);
    }

    private void RetainRecovered(PatchReceipt receipt)
    {
        string temp = Temporary();
        try
        {
            File.WriteAllBytes(temp, receipt.Recover(Local(Dll)));
            Retain(temp, receipt.BaseDllSha256.ToUpperInvariant());
        }
        finally { File.Delete(temp); }
    }

    internal bool Unpatch()
    {
        using var held = Lock();
        Managed(null);
        CheckDestinations();
        var state = Read();
        if (state == null)
        {
            string path = Local(Dll);
            string current = Hash(path) ?? throw new FileNotFoundException(path);
            var receipt = PatchReceipt.Read(path) ?? throw new InvalidDataException("No ModPatch receipt or backup was found.");
            Directory.CreateDirectory(Local(".modpatch/originals"));
            RetainRecovered(receipt);
            state = new Journal(1, "applied", true, new[] { new Entry(Dll, receipt.BaseDllSha256.ToUpperInvariant(), current, current) });
        }
        Restore(state);
        return state.DllOnly;
    }

    private void Restore(Journal state)
    {
        VerifyBackups(state);
        if (state.Phase == "applied" && !string.Equals(PatchReceipt.Read(Local(Dll))?.BaseDllSha256,
                state.Files.Single(e => e.Path == Dll).BeforeSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The receipt does not match the saved DLL baseline.");
        var live = new Dictionary<string, string?>();
        foreach (var entry in state.Files)
        {
            string? hash = live[entry.Path] = Hash(Local(entry.Path));
            if (hash != entry.AfterSha256 && (state.Phase == "applied" ||
                hash != entry.InputSha256 && hash != entry.BeforeSha256))
                throw new IOException($"Unexpected changes to {entry.Path}. Restore refused.");
        }
        Publish(state with { Phase = "restoring" });
        foreach (var entry in state.Files)
        {
            string path = Local(entry.Path);
            if (live[entry.Path] == entry.BeforeSha256) continue;
            if (entry.BeforeSha256 == null)
            {
                Require(path, entry.AfterSha256);
                File.Delete(path);
            }
            else
            {
                string temp = Temporary();
                try
                {
                    File.Copy(Backup(entry.BeforeSha256), temp);
                    Require(temp, entry.BeforeSha256);
                    Require(path, live[entry.Path]);
                    File.Move(temp, path, true);
                }
                finally { File.Delete(temp); }
            }
        }
        foreach (var entry in state.Files) Require(Local(entry.Path), entry.BeforeSha256);
        Publish(null);
    }
}
