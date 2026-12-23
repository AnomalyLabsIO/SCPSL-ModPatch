using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using SCPSL.ModPatch.Format;
using Method = SCPSL.ModPatch.Format.PatchReceipt.Method;
using Write = SCPSL.ModPatch.Format.PatchReceipt.Write;

namespace SCPSL_ModPatch.PatchUtils;

internal static class PatchStamp
{
    private sealed record Stamp(int SchemaVersion, string BaseDllSha256, string ModPatchVersion, string PatchInfoSha256,
        string Profile, string? GameVersion, string? GameBuildType, string? UnityVersion, int MetadataVersion, List<Method> Patches);

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal static string Save(string path, byte[] image, string expectedHash, string inputHash, string feedHash,
        VersionRangeInfo profile, GameVersion? version, IReadOnlyList<AppliedWrite> writes, string? stagedPath = null,
        bool allowEmptyPlan = false)
    {
        using var original = stagedPath == null
            ? new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete)
            : File.OpenRead(path);
        using var hash = SHA256.Create();
        if (Convert.ToHexString(hash.ComputeHash(original)) != expectedHash)
            throw new InvalidDataException("GameAssembly.dll changed on disk after loading. Load the game again before saving.");
        var prior = PatchReceipt.Read(original);
        var methods = prior?.Methods ?? new List<Method>();
        // Only version edits can precede the one supported game patch. Carry their net effects forward.
        if (methods.SelectMany(m => m.Writes).Any(w => w.Source != "gameVersionEdit"))
            throw new InvalidDataException("GameAssembly.dll has already been patched. Restore the clean DLL before patching again.");
        if (!allowEmptyPlan && writes.Count == 0)
        {
            if (stagedPath != null)
            {
                original.Position = 0;
                using var copy = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                original.CopyTo(copy);
            }
            return expectedHash;
        }
        foreach (var write in writes) Record(methods, write);
        methods.RemoveAll(method => method.Writes.Count == 0);
        string baseHash = prior?.BaseDllSha256 ?? Unpacker.GetBaseHash(path, inputHash).ToLowerInvariant();
        var stamp = new Stamp(1, baseHash, typeof(PatchStamp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion,
            feedHash, profile.ToString(), version?.ToString(), version?.type?.ToString(),
            PatchSession.ReadUnityVersion(Path.GetDirectoryName(Path.GetFullPath(path))!), profile.metadataVersion, methods);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(stamp, Json);

        string stage = stagedPath ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $".modpatch-{Guid.NewGuid():N}.dll");
        bool cleanup = false;
        try
        {
            using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                cleanup = true;
                output.Write(image);
            }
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
            if (stagedPath == null)
                File.Replace(stage, path, null);
            cleanup = false;
            return finalHash;
        }
        finally { if (cleanup) File.Delete(stage); }
    }

    private static void Record(List<Method> methods, AppliedWrite applied)
    {
        var group = methods.FirstOrDefault(method => method.MethodName == applied.Method);
        if (group == null) methods.Add(group = new Method(applied.Method, new List<Write>()));
        // A configured patch can supersede an earlier version byte anywhere in its resolved range.
        var before = (byte[])applied.Before.Clone();
        foreach (var method in methods)
        {
            foreach (var old in method.Writes.Where(w => w.FileOffset >= applied.Offset &&
                w.FileOffset < (long)applied.Offset + applied.After.Length).ToArray())
            {
                if (old.Source != "gameVersionEdit")
                    throw new InvalidDataException("A patch overlaps an earlier configured write.");
                before[old.FileOffset!.Value - applied.Offset] = Convert.FromHexString(old.BeforeHex!)[0];
                method.Writes.Remove(old);
            }
        }
        if (applied.Source != "gameVersionEdit" || !before.AsSpan().SequenceEqual(applied.After))
            group.Writes.Add(new Write(applied.PatchMethodIndex, applied.Source, applied.Offset,
                Convert.ToHexString(before).ToLowerInvariant(), Convert.ToHexString(applied.After).ToLowerInvariant()));
    }

    private static void VerifyBytes(FileStream file, int offset, byte[] expected)
    {
        file.Position = offset;
        using var reader = new BinaryReader(file, System.Text.Encoding.UTF8, leaveOpen: true);
        if (!reader.ReadBytes(expected.Length).AsSpan().SequenceEqual(expected))
            throw new InvalidDataException("A recorded patch write does not match the finished DLL.");
    }

}
