using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using SCPSL.ModPatch.Format;

namespace SCPSL_ModPatch.PatchUtils;

internal static class PatchStamp
{
    private sealed record Stamp(int SchemaVersion, string BaseDllSha256, string ModPatchVersion, string PatchInfoSha256,
        string Profile, string? GameVersion, string? GameBuildType, string? UnityVersion, int MetadataVersion, List<Method> Patches);
    private sealed record Method([property: JsonPropertyName("method")] string MethodName, List<Write> Writes);
    private sealed record Write(
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PatchMethodIndex,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Source,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? FileOffset,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BeforeHex,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AfterHex)
    {
        // Older schema-1 writers emitted this marker. Validate it only when reading an old record.
        [JsonPropertyName("verified")]
        public bool LegacyVerified
        {
            init
            {
                if (!value) throw new InvalidDataException("Invalid legacy verified field in ModPatch resource.");
            }
        }
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal static string Save(string path, byte[] image, string expectedHash, string inputHash, string feedHash,
        VersionRangeInfo profile, GameVersion? version, IReadOnlyList<AppliedWrite> writes)
    {
        using var original = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete);
        using var hash = SHA256.Create();
        if (Convert.ToHexString(hash.ComputeHash(original)) != expectedHash)
            throw new InvalidDataException("GameAssembly.dll changed on disk after loading. Load the game again before saving.");
        original.Position = 0;
        byte[]? previous = ModPatchResourceReader.ReadPayload(original);
        var prior = previous == null ? null : JsonSerializer.Deserialize<Stamp>(previous, Json)
            ?? throw new InvalidDataException("Invalid ModPatch resource.");
        if (prior != null && (prior.SchemaVersion != 1 || prior.Patches == null ||
            prior.BaseDllSha256 is not { Length: 64 } || !prior.BaseDllSha256.All(Uri.IsHexDigit)))
            throw new InvalidDataException("Unsupported or invalid ModPatch resource.");
        var methods = prior?.Patches ?? new List<Method>();
        // Only version edits can precede the one supported game patch. Carry their net effects forward.
        foreach (var method in methods)
        foreach (var write in method.Writes)
        {
            if (write.Source != "gameVersionEdit" || write.PatchMethodIndex != null)
                throw new InvalidDataException("GameAssembly.dll has already been patched. Restore the clean DLL before patching again.");
            if (write.FileOffset is not int offset || offset < 0 || offset >= original.Length ||
                write.BeforeHex?.Length != 2 || !write.BeforeHex.All(Uri.IsHexDigit) ||
                write.AfterHex?.Length != 2 || !write.AfterHex.All(Uri.IsHexDigit))
                throw new InvalidDataException("Invalid version edit in the existing ModPatch resource.");
            original.Position = offset;
            if (original.ReadByte() != Convert.FromHexString(write.AfterHex)[0])
                throw new InvalidDataException("The existing version edit does not match GameAssembly.dll.");
        }
        if (prior != null && writes.Count == 0 && feedHash == prior.PatchInfoSha256 && profile.ToString() == prior.Profile)
            return expectedHash;
        foreach (var write in writes) Record(methods, write);
        methods.RemoveAll(method => method.Writes.Count == 0);
        string baseHash = prior?.BaseDllSha256 ?? Unpacker.GetBaseHash(path, inputHash).ToLowerInvariant();
        var stamp = new Stamp(1, baseHash, typeof(PatchStamp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion,
            feedHash, profile.ToString(), version?.ToString(), version?.type?.ToString(),
            PatchSession.ReadUnityVersion(Path.GetDirectoryName(Path.GetFullPath(path))!), profile.metadataVersion, methods);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(stamp, Json);

        string stage = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $".modpatch-{Guid.NewGuid():N}.dll");
        try
        {
            using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                output.Write(image);
            PeResourceWriter.Update(stage, payload, image);
            string finalHash;
            using (var finished = File.OpenRead(stage))
            {
                if (!(ModPatchResourceReader.ReadPayload(finished) ?? Array.Empty<byte>()).AsSpan().SequenceEqual(payload))
                    throw new InvalidDataException("ModPatch resource failed readback.");
                finished.Position = 0;
                using var sourcePe = new PEReader(new MemoryStream(image));
                using var finalPe = new PEReader(finished, PEStreamOptions.LeaveOpen);
                foreach (var write in writes) VerifyWrite(write.Offset, write.After);
                foreach (var entry in methods.SelectMany(method => method.Writes))
                    if (entry.FileOffset is int offset) VerifyWrite(offset, Convert.FromHexString(entry.AfterHex!));
                finished.Position = 0;
                finalHash = Convert.ToHexString(hash.ComputeHash(finished));

                void VerifyWrite(int offset, byte[] expected)
                {
                    foreach (var section in sourcePe.PEHeaders.SectionHeaders)
                    {
                        int delta = offset - section.PointerToRawData;
                        if (delta < 0 || delta >= section.SizeOfRawData) continue;
                        var range = new DirectoryEntry(checked(section.VirtualAddress + delta), expected.Length);
                        if (!finalPe.PEHeaders.TryGetDirectoryOffset(range, out int mapped) || mapped != offset)
                            throw new InvalidDataException("A recorded patch range moved while writing PE resources.");
                        break;
                    }
                    VerifyBytes(finished, offset, expected);
                }
            }
            File.Replace(stage, path, null);
            return finalHash;
        }
        finally { File.Delete(stage); }
    }

    private static void Record(List<Method> methods, AppliedWrite applied)
    {
        var group = methods.FirstOrDefault(method => method.MethodName == applied.Method);
        if (group == null) methods.Add(group = new Method(applied.Method, new List<Write>()));
        // A configured patch can supersede an earlier version byte anywhere in its resolved range.
        string? before = null;
        foreach (var method in methods)
        {
            foreach (var old in method.Writes.Where(w => w.FileOffset >= applied.Offset &&
                w.FileOffset < (long)applied.Offset + applied.After.Length).ToArray())
            {
                if (applied.Source != null && old.FileOffset == applied.Offset) before = old.BeforeHex!;
                method.Writes.Remove(old);
            }
        }
        if (applied.PatchMethodIndex.HasValue)
            group.Writes.Add(new Write(applied.PatchMethodIndex, null, applied.Offset,
                Convert.ToHexString(applied.Before).ToLowerInvariant(), Convert.ToHexString(applied.After).ToLowerInvariant()));
        else
        {
            before ??= Convert.ToHexString(applied.Before).ToLowerInvariant();
            string after = Convert.ToHexString(applied.After).ToLowerInvariant();
            if (applied.Source != "gameVersionEdit" || before != after)
                group.Writes.Add(new Write(null, applied.Source, applied.Offset, before, after));
        }
    }

    private static void VerifyBytes(FileStream file, int offset, byte[] expected)
    {
        file.Position = offset;
        using var reader = new BinaryReader(file, System.Text.Encoding.UTF8, leaveOpen: true);
        if (!reader.ReadBytes(expected.Length).AsSpan().SequenceEqual(expected))
            throw new InvalidDataException("A recorded patch write does not match the finished DLL.");
    }

}
