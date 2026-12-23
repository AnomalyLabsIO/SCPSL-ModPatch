#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SCPSL.ModPatch.Format;

/// <summary>Reads a native PE file on disk. This file can be linked directly into a .NET 6 consumer.</summary>
public static class ModPatchResourceReader
{
    public const string ResourceName = "SCPSL_MODPATCH";
    public const int MaxPayloadSize = 1024 * 1024;
    internal const int RawDataType = 10;
    private const uint DirectoryFlag = 0x80000000;

    /// <summary>Returns null if the neutral ModPatch resource is absent. The caller owns the document.</summary>
    public static JsonDocument? Read(string dllPath)
    {
        using var file = File.Open(dllPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        byte[]? data = ReadPayload(file);
        return data == null ? null : JsonDocument.Parse(data);
    }

    internal static byte[]? ReadPayload(Stream file)
    {
        using var pe = new PEReader(file, PEStreamOptions.LeaveOpen);
        var directory = pe.PEHeaders.PEHeader?.ResourceTableDirectory ?? default;
        if (directory.Size == 0) return null;
        var section = pe.GetSectionData(directory.RelativeVirtualAddress);
        if (directory.Size < 0 || directory.Size > section.Length)
            throw new InvalidDataException("Invalid PE resource directory size.");
        var tree = section.GetContent(0, directory.Size).AsSpan();
        int type = FindEntry(tree, 0, RawDataType, null, subdirectory: true);
        if (type < 0) return null;
        int name = FindEntry(tree, type, 0, ResourceName, subdirectory: true);
        if (name < 0) return null;
        int leaf = FindEntry(tree, name, 0, null, subdirectory: false);
        if (leaf < 0) return null;
        var entry = Slice(tree, leaf, 16);
        int rva = BinaryPrimitives.ReadInt32LittleEndian(entry);
        int size = BinaryPrimitives.ReadInt32LittleEndian(entry.Slice(4));
        if (size > MaxPayloadSize) throw new InvalidDataException("ModPatch resource exceeds the player limit of 1 MiB.");
        var block = pe.GetSectionData(rva);
        if (size <= 0 || size > block.Length) throw new InvalidDataException("Invalid ModPatch resource size.");
        return block.GetReader(0, size).ReadBytes(size);
    }

    private static int FindEntry(ReadOnlySpan<byte> tree, int offset, uint id, string? name, bool subdirectory)
    {
        var header = Slice(tree, offset, 16);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(12))
                  + BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(14));
        var entries = Slice(tree, checked(offset + 16), count * 8);
        for (int i = 0; i < entries.Length; i += 8)
        {
            uint key = BinaryPrimitives.ReadUInt32LittleEndian(entries.Slice(i));
            if (name == null ? key != id : !NameMatches(tree, key, name)) continue;
            uint target = BinaryPrimitives.ReadUInt32LittleEndian(entries.Slice(i + 4));
            if (((target & DirectoryFlag) != 0) != subdirectory)
                throw new InvalidDataException("Invalid ModPatch resource directory entry.");
            return (int)(target & ~DirectoryFlag);
        }
        return -1;
    }

    private static bool NameMatches(ReadOnlySpan<byte> tree, uint key, string name)
    {
        if ((key & DirectoryFlag) == 0) return false;
        int offset = (int)(key & ~DirectoryFlag);
        int chars = BinaryPrimitives.ReadUInt16LittleEndian(Slice(tree, offset, 2));
        return chars == name.Length && Encoding.Unicode.GetString(Slice(tree, offset + 2, chars * 2)) == name;
    }

    private static ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> tree, int offset, int size)
    {
        if (offset < 0 || offset > tree.Length - size) throw new InvalidDataException("Invalid PE resource offset.");
        return tree.Slice(offset, size);
    }
}

/// <summary>A validated schema-1 receipt. Reading and recovery never execute the game DLL.</summary>
public sealed record PatchReceipt
{
    internal sealed record Method([property: JsonPropertyName("method")] string MethodName, List<Write> Writes);
    internal sealed record Write(
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PatchMethodIndex,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Source,
        int? FileOffset, string? BeforeHex, string? AfterHex);
    internal List<Method> Methods { get; } = new();
    private readonly byte[] _payloadHash;

    public string BaseDllSha256 { get; }
    public string PatchInfoSha256 { get; }
    public string ModPatchVersion { get; }
    public string Profile { get; }
    public string? GameVersion { get; }
    public string? GameBuildType { get; }
    public string? UnityVersion { get; }
    public int MetadataVersion { get; }
    public bool HasConfiguredPatches { get; }
    public string Status => HasConfiguredPatches ? "patched" : Methods.Count == 0 ? "reverted" : "version-edited";

    /// <summary>Whether the receipt meets the custom player's startup requirements. Does not verify a profile or installation.</summary>
    public bool PlayerCompatible => HasConfiguredPatches && GameVersion?.Split('.') is { Length: 3 } parts &&
        parts.All(p => p.Length is >= 1 and <= 3 && p.All(c => c >= '0' && c <= '9') && byte.TryParse(p, out _));

    public static PatchReceipt? Read(string dllPath)
    {
        using var file = File.OpenRead(dllPath);
        return Read(file);
    }

    internal static PatchReceipt? Read(Stream file)
    {
        try
        {
            file.Position = 0;
            var payload = ModPatchResourceReader.ReadPayload(file);
            if (payload == null) return null;
            using var document = JsonDocument.Parse(payload);
            return new PatchReceipt(document.RootElement, SHA256.HashData(payload), file);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or
            FormatException or ArgumentException or OverflowException or BadImageFormatException)
        {
            throw new InvalidDataException($"Invalid ModPatch resource: {ex.Message}", ex);
        }
    }

    private PatchReceipt(JsonElement root, byte[] payloadHash, Stream file)
    {
        _payloadHash = payloadHash;
        CheckObject(root);
        if (root.GetProperty("schemaVersion").GetInt32() != 1)
            throw new InvalidDataException("Unsupported ModPatch resource schema.");
        BaseDllSha256 = Text(root, "baseDllSha256");
        PatchInfoSha256 = Text(root, "patchInfoSha256");
        if (!IsHash(BaseDllSha256) || !IsHash(PatchInfoSha256))
            throw new InvalidDataException("Invalid SHA-256 in ModPatch resource.");
        ModPatchVersion = Text(root, "modPatchVersion");
        Profile = Text(root, "profile");
        GameVersion = OptionalText(root, "gameVersion");
        GameBuildType = OptionalText(root, "gameBuildType");
        UnityVersion = OptionalText(root, "unityVersion");
        MetadataVersion = root.GetProperty("metadataVersion").GetInt32();
        if (MetadataVersion <= 0) throw new InvalidDataException("Invalid ModPatch metadata version.");

        var names = new HashSet<string>(StringComparer.Ordinal);
        var indices = new HashSet<int>();
        foreach (var group in root.GetProperty("patches").EnumerateArray())
        {
            CheckObject(group);
            var method = new Method(Text(group, "method"), new List<Write>());
            if (!names.Add(method.MethodName)) throw new InvalidDataException("Duplicate ModPatch method group.");
            foreach (var entry in group.GetProperty("writes").EnumerateArray())
            {
                CheckObject(entry);
                if (entry.TryGetProperty("verified", out var legacy) && legacy.ValueKind != JsonValueKind.True)
                    throw new InvalidDataException("Invalid legacy verified field in ModPatch resource.");
                int? index = null;
                string? source = null;
                if (entry.TryGetProperty("patchMethodIndex", out var number))
                {
                    index = number.GetInt32();
                    if (index < 0 || !indices.Add(index.Value) || entry.TryGetProperty("source", out _))
                        throw new InvalidDataException("Invalid or repeated ModPatch definition index.");
                    // Early schema-1 configured patches recorded only the index.
                    if (!entry.TryGetProperty("fileOffset", out _) && !entry.TryGetProperty("beforeHex", out _) &&
                        !entry.TryGetProperty("afterHex", out _))
                    {
                        method.Writes.Add(new Write(index, null, null, null, null));
                        continue;
                    }
                }
                else
                {
                    source = Text(entry, "source");
                    if (source is not ("gameVersionEdit" or "buildTypeOverride"))
                        throw new InvalidDataException("Unknown ModPatch version write.");
                }
                int offset = entry.GetProperty("fileOffset").GetInt32();
                string before = Text(entry, "beforeHex"), after = Text(entry, "afterHex");
                if (before.Length != after.Length || before.Length % 2 != 0 || !before.All(Uri.IsHexDigit) ||
                    (source != null && before.Length != 2))
                    throw new InvalidDataException("Invalid ModPatch byte range.");
                method.Writes.Add(new Write(index, source, offset, before, after));
            }
            if (method.Writes.Count == 0) throw new InvalidDataException("Empty ModPatch method group.");
            Methods.Add(method);
        }
        HasConfiguredPatches = indices.Count != 0;
        long end = 0;
        using var reader = new BinaryReader(file, Encoding.UTF8, leaveOpen: true);
        foreach (var write in Methods.SelectMany(m => m.Writes).OrderBy(w => w.FileOffset))
        {
            if (write.FileOffset is not int offset) continue;
            byte[] after = Convert.FromHexString(write.AfterHex!);
            if (offset < end || offset > file.Length - after.Length)
                throw new InvalidDataException("Overlapping or out-of-bounds ModPatch byte range.");
            file.Position = offset;
            if (!reader.ReadBytes(after.Length).AsSpan().SequenceEqual(after))
                throw new InvalidDataException($"ModPatch write at offset {offset} does not match GameAssembly.dll.");
            end = file.Position;
        }
    }

    private static void CheckObject(JsonElement item)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in item.EnumerateObject())
            if (!seen.Add(property.Name)) throw new InvalidDataException($"Repeated ModPatch field '{property.Name}'.");
    }

    private static bool IsHash(string hash) => hash.Length == 64 && hash.All(Uri.IsHexDigit);

    private static string? OptionalText(JsonElement item, string key) =>
        item.GetProperty(key).ValueKind == JsonValueKind.Null ? null : Text(item, key);

    private static string Text(JsonElement item, string key)
    {
        string? value = item.GetProperty(key).GetString();
        return string.IsNullOrWhiteSpace(value) ? throw new InvalidDataException($"Invalid ModPatch field '{key}'.") : value;
    }

    /// <summary>Returns the exact original DLL, or throws if it cannot be proven. No files are modified.</summary>
    public byte[] Recover(string dllPath)
    {
        string path = Path.GetFullPath(dllPath);
        using var file = File.OpenRead(path);
        var current = Read(file);
        if (current == null || !_payloadHash.AsSpan().SequenceEqual(current._payloadHash))
            throw new InvalidDataException("The ModPatch receipt changed before recovery.");

        // An unpacked image cannot reproduce the original protected DLL by undoing patch bytes.
        string prefix = Path.GetFileName(path) + ".before-unpack-";
        foreach (string backup in Directory.EnumerateFiles(Path.GetDirectoryName(path)!, prefix + "*.bak"))
        {
            var parts = Path.GetFileNameWithoutExtension(backup).Substring(prefix.Length).Split('-');
            if (parts.Length != 3 || !IsHash(parts[0]) || !BaseDllSha256.Equals(parts[1], StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParseExact(parts[2], "N", out _) || File.GetAttributes(backup).HasFlag(FileAttributes.ReparsePoint))
                continue;
            var original = File.ReadAllBytes(backup);
            if (Matches(original)) return original;
        }

        if (current.Methods.Any(m => m.Writes.Any(w => w.FileOffset == null)))
            throw new InvalidDataException("This legacy ModPatch receipt lacks original bytes. Supply a verified backup.");
        try
        {
            file.Position = 0;
            return current.Reconstruct(file);
        }
        catch (Exception ex) when (ex is BadImageFormatException or OverflowException or ArgumentException)
        {
            throw new InvalidDataException("Cannot reconstruct this GameAssembly.dll layout. Supply a verified backup.", ex);
        }
    }

    private bool Matches(byte[] data) =>
        BaseDllSha256.Equals(Convert.ToHexString(SHA256.HashData(data)), StringComparison.OrdinalIgnoreCase);

    // Windows inserts a resource section into resource-free Unity DLLs. Rebuild the pre-insertion
    // section table and data directories. The full original digest is authoritative even for a
    // reverted edit, where there are no remaining native byte ranges to undo.
    private byte[] Reconstruct(Stream file)
    {
        using var pe = new PEReader(file, PEStreamOptions.LeaveOpen);
        var headers = pe.PEHeaders;
        var sections = headers.SectionHeaders;
        var optional = headers.PEHeader;
        if (optional == null || optional.Magic != PEMagic.PE32Plus || optional.NumberOfRvaAndSizes < 6 ||
            optional.FileAlignment <= 0 || optional.SectionAlignment <= 0)
            throw new BadImageFormatException();

        int index = 0;
        while (index < sections.Length && sections[index].VirtualAddress != optional.ResourceTableDirectory.RelativeVirtualAddress)
            ++index;
        if (index == 0 || index >= sections.Length || sections[index].Name != ".rsrc" || sections.Length - index > 2)
            throw new BadImageFormatException();
        var resource = sections[index];
        int start = resource.PointerToRawData;
        int size = resource.SizeOfRawData;
        int limit = checked(start + size);
        if (size <= 0 || resource.VirtualSize <= 0 || start < optional.SizeOfHeaders || limit > file.Length)
            throw new BadImageFormatException();

        byte[] original = new byte[checked((int)(file.Length - size))];
        ReadAt(0, original.AsSpan(0, start));
        ReadAt(limit, original.AsSpan(start));
        foreach (var write in Methods.SelectMany(m => m.Writes))
        {
            int offset = write.FileOffset!.Value;
            var bytes = Convert.FromHexString(write.BeforeHex!);
            if (offset > start - bytes.Length) throw new BadImageFormatException();
            bytes.CopyTo(original, offset);
        }

        int header = headers.PEHeaderStartOffset;
        int directories = header + 112; // PE32+ data directories
        int entry = checked(header + headers.CoffHeader.SizeOfOptionalHeader + index * 40);
        BinaryPrimitives.WriteUInt16LittleEndian(original.AsSpan(headers.CoffHeaderStartOffset + 2),
            checked((ushort)(sections.Length - 1)));
        original.AsSpan(directories + 2 * 8, 8).Clear(); // resource table
        Put(header + 56, checked(optional.SizeOfImage - Align(resource.VirtualSize, optional.SectionAlignment)));
        var certificate = optional.CertificateTableDirectory;
        if (certificate.Size != 0)
        {
            // The certificate directory is the only directory addressed by raw file position.
            if (certificate.Size < 0 || certificate.RelativeVirtualAddress < limit ||
                certificate.RelativeVirtualAddress > file.Length - certificate.Size)
                throw new BadImageFormatException();
            Put(directories + 4 * 8, certificate.RelativeVirtualAddress - size);
        }
        if (index + 1 < sections.Length)
        {
            var next = sections[index + 1];
            if (next.Name != ".reloc" || next.PointerToRawData != limit ||
                next.VirtualAddress != optional.BaseRelocationTableDirectory.RelativeVirtualAddress)
                throw new BadImageFormatException();
            original.AsSpan(entry + 40, 40).CopyTo(original.AsSpan(entry));
            Put(entry + 12, resource.VirtualAddress);
            Put(entry + 20, start);
            Put(directories + 5 * 8, resource.VirtualAddress);
            entry += 40;
        }
        original.AsSpan(entry, 40).Clear();

        // The Microsoft linker includes the zero-filled portion of initialized sections.
        var initialized = sections.Where((s, i) => i != index &&
            s.SectionCharacteristics.HasFlag(SectionCharacteristics.ContainsInitializedData)).ToArray();
        int linkedSize = initialized.Sum(s => Align(s.VirtualSize, optional.FileAlignment));
        int rawSize = initialized.Sum(s => s.SizeOfRawData);
        foreach (int count in new[] { linkedSize, rawSize }.Distinct())
        {
            Put(header + 8, count);
            Put(header + 64, unchecked((int)optional.CheckSum));
            if (Matches(original)) return original;
            Put(header + 64, 0);
            if (optional.CheckSum != 0 && Matches(original)) return original;
            int checksum = Checksum(original);
            if (unchecked((uint)checksum) == optional.CheckSum) continue;
            Put(header + 64, checksum);
            if (Matches(original)) return original;
        }
        throw new InvalidDataException("Recovered GameAssembly.dll does not match the recorded base SHA-256. Supply a verified backup.");

        static int Align(int value, int alignment) => checked((value + alignment - 1) / alignment * alignment);
        void Put(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(original.AsSpan(offset), value);
        void ReadAt(int offset, Span<byte> bytes)
        {
            file.Position = offset;
            while (!bytes.IsEmpty)
            {
                int read = file.Read(bytes);
                if (read == 0) throw new EndOfStreamException();
                bytes = bytes.Slice(read);
            }
        }
    }

    private static int Checksum(ReadOnlySpan<byte> image)
    {
        ulong sum = 0;
        for (int i = 0; i < image.Length - 1; i += 2)
            sum += BinaryPrimitives.ReadUInt16LittleEndian(image.Slice(i));
        if ((image.Length & 1) != 0) sum += image[^1];
        while (sum > 0xffff) sum = (sum & 0xffff) + (sum >> 16);
        return unchecked((int)sum + image.Length);
    }
}
