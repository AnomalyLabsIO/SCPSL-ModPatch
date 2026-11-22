using System.Buffers.Binary;
using System.Text;
using AsmResolver;
using AsmResolver.DotNet;
using AsmResolver.PE.DotNet.Metadata.Tables;
using Cpp2IL.Core.Model.Contexts;
using LibCpp2IL.Metadata;

namespace SCPSL_ModPatch.IL2Cpp;

internal static class V39ManifestExports
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static void Restore(ApplicationAnalysisContext context, string dataDirectory)
    {
        var metadata = context.Metadata;
        if (metadata.MetadataVersion != 39) throw new InvalidDataException("Expected IL2CPP metadata v39.");
        var table = metadata.metadataHeader.exportedTypeDefinitions;
        if (table.Count < 0 || table.Offset < 0 || (long)table.Count * sizeof(int) != table.Size ||
            (long)table.Offset + table.Size > metadata.Length)
            throw new InvalidDataException("Invalid v39 exported type table.");
        // GlobalMetadata::GetExportedTypeHandleFromIndex reads fixed-width TypeDefinitionIndex rows.
        var typeIndices = metadata.ReadClassArrayAtRawAddr<int>(table.Offset, table.Count);
        string directory = Path.Combine(dataDirectory, "il2cpp_data", "Resources");
        var files = Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "*-resources.dat").ToDictionary(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var assembly in context.Assemblies.Where(a => a.Definition != null))
        {
            var image = assembly.Definition!.Image;
            var module = Manifest(assembly);
            RestoreForwarders(context, assembly, module, image, typeIndices);
            if (files.TryGetValue(image.Name + "-resources.dat", out string? file))
                RestoreResources(module, file);
        }
    }

    private static ModuleDefinition Manifest(AssemblyAnalysisContext assembly) =>
        assembly.GetExtraData<AssemblyDefinition>("AsmResolverAssembly")?.ManifestModule
        ?? throw new InvalidDataException($"Missing reconstructed manifest module for {assembly.Name}.");

    private static void RestoreForwarders(ApplicationAnalysisContext context, AssemblyAnalysisContext source,
        ModuleDefinition module, Il2CppImageDefinition image, int[] typeIndices)
    {
        if (image.exportedTypeCount == 0) return;
        int start = image.exportedTypeStart.Value;
        if (start < 0 || (long)start + image.exportedTypeCount > typeIndices.Length)
            throw new InvalidDataException($"Invalid exported type range in {image.Name}.");
        var targets = new HashSet<TypeAnalysisContext>();
        int unresolved = 0;
        for (int i = 0; i < image.exportedTypeCount; i++)
        {
            int targetIndex = typeIndices[start + i];
            if (targetIndex == -1)
            {
                // Unity's ExportedTypeWriter emits only -1 when it cannot resolve a forwarding target.
                unresolved++;
                continue;
            }
            if ((uint)targetIndex >= (uint)context.Metadata.TypeDefinitionCount)
                throw new InvalidDataException($"Invalid forwarded type index {targetIndex} in {image.Name}.");
            var definition = context.Metadata.GetTypeDefinitionFromIndex(
                Il2CppVariableWidthIndex<Il2CppTypeDefinition>.MakeTemporaryForFixedWidthUsage(targetIndex));
            var target = context.ResolveContextForType(definition)
                ?? throw new InvalidDataException($"Missing forwarded type {targetIndex} in {image.Name}.");
            // A type in the same assembly may be exported via another file. V39 drops the File row.
            if (target.DeclaringAssembly == source) unresolved++;
            else targets.Add(target);
        }
        if (unresolved != 0)
            Console.WriteLine($"{image.Name} has {unresolved} exported type rows without a recoverable forwarding target.");

        var exports = new Dictionary<TypeAnalysisContext, ExportedType>();
        foreach (var target in targets) AddExport(target);

        ExportedType AddExport(TypeAnalysisContext target)
        {
            if (exports.TryGetValue(target, out var existing)) return existing;
            IImplementation implementation;
            if (target.DeclaringType is { } parent)
            {
                // A nested ExportedType uses the enclosing ExportedType as its implementation.
                implementation = AddExport(parent);
            }
            else
            {
                var destination = Manifest(target.DeclaringAssembly).Assembly!;
                var reference = module.AssemblyReferences.FirstOrDefault(r =>
                    string.Equals(r.FullName, destination.FullName, StringComparison.OrdinalIgnoreCase));
                if (reference == null)
                {
                    reference = new AssemblyReference(destination);
                    module.AssemblyReferences.Add(reference);
                }
                implementation = reference;
            }
            var export = new ExportedType(implementation, target.Namespace, target.Name);
            if (target.DeclaringType == null) export.Attributes = TypeAttributes.Forwarder;
            module.ExportedTypes.Add(export);
            exports.Add(target, export);
            return export;
        }
    }

    private static void RestoreResources(ModuleDefinition module, string path)
    {
        // Unity ResourceWriter and RuntimeAssembly::GetResourceRecords use a length-prefixed directory
        // of (payload size, UTF-8 name size, name) followed by contiguous embedded resource payloads.
        byte[] file = File.ReadAllBytes(path);
        int cursor = 0;
        int directorySize = ReadInt(file.Length);
        if (directorySize < sizeof(int) || directorySize > file.Length - sizeof(int)) throw Invalid();
        int directoryEnd = sizeof(int) + directorySize;
        int count = ReadInt(directoryEnd);
        if (count < 0 || count > (directoryEnd - cursor) / (2 * sizeof(int))) throw Invalid();
        int payload = directoryEnd;
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            int size = ReadInt(directoryEnd);
            int nameSize = ReadInt(directoryEnd);
            if (size < 0 || size > file.Length - payload || nameSize <= 0 || nameSize > directoryEnd - cursor) throw Invalid();
            string name = Utf8.GetString(file, cursor, nameSize);
            if (name.Contains('\0') || !names.Add(name)) throw Invalid();
            cursor += nameSize;
            // The player exposes every embedded record. The sidecar discards original visibility.
            module.Resources.Add(new ManifestResource(name, ManifestResourceAttributes.Public,
                new DataSegment(file.AsSpan(payload, size).ToArray())));
            payload += size;
        }
        if (cursor != directoryEnd || payload != file.Length) throw Invalid();

        int ReadInt(int end)
        {
            if (end - cursor < sizeof(int)) throw Invalid();
            int value = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(cursor));
            cursor += sizeof(int);
            return value;
        }

        InvalidDataException Invalid() => new($"Malformed Unity embedded resource file: {path}");
    }
}
