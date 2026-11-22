using AsmResolver.DotNet.Builder;
using AssetRipper.Primitives;
using Cpp2IL.Core;
using Cpp2IL.Core.OutputFormats;
using Cpp2IL.Core.ProcessingLayers;
using Cpp2IL.Core.Utils.AsmResolver;
using LibCpp2IL;
using SCPSL_ModPatch.PatchUtils;

namespace SCPSL_ModPatch.IL2Cpp;

internal static class MetadataV39Exporter
{
    // Cpp2IL and LibCpp2IL keep parser and assembly-building state in static fields.
    private static readonly object ExportLock = new();

    static MetadataV39Exporter() => new Cpp2IlCorePlugin().OnLoad();

    public static void Export(byte[] image, byte[] metadata, string gamePath, string dataDirectory)
    {
        string? label = PatchSession.ReadUnityVersion(gamePath);
        if (!UnityVersion.TryParse(label ?? "", out var version, out _))
            version = Cpp2IlApi.DetermineUnityVersion(Path.Combine(gamePath, "UnityPlayer.dll"), dataDirectory);
        if (version.Major == 0)
            throw new InvalidDataException("Cannot determine the Unity version for the v39 dummy DLL export.");

        lock (ExportLock)
        {
            string destination = Path.GetFullPath(Path.Combine(dataDirectory, "Managed"));
            string staging = destination + ".export-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(staging);
            try
            {
                // The game buffers also belong to the active ModPatch session.
                Cpp2IlApi.InitializeLibCpp2Il((byte[])image.Clone(), (byte[])metadata.Clone(), version);
                var context = Cpp2IlApi.CurrentAppContext!;
                V39DeclarationRepair.RestoreConstraintIndices(context);
                new AttributeAnalysisProcessingLayer().Process(context);
                var returnAttributes = V39Attributes.Prepare(context);
                var assemblies = new AsmResolverDllOutputFormatEmpty().BuildAssemblies(context);
                returnAttributes.RestoreReturns();
                V39DeclarationRepair.RestoreMethodImplementationFlags(context);
                V39DeclarationRepair.RestoreScalarFieldInitializers(context);
                V39DeclarationRepair.RestoreFixedStringMarshaling(context);
                V39DeclarationRepair.RestoreAssemblyReferences(context);
                V39ManifestExports.Restore(context, dataDirectory);
                V39Interop.Restore(context, image);
                foreach (var assembly in assemblies)
                {
                    var module = assembly.ManifestModule ?? throw new InvalidDataException("Missing manifest module.");
                    string name = module.Name?.ToString() ?? "";
                    if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                        !name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Invalid dummy DLL file name '{name}'.");
                    string path = Path.Combine(staging, name);
                    using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                    module.Write(output, new ManagedPEImageBuilder(MetadataBuilderFlags.PreserveAssemblyReferenceIndices));
                }
                Publish(staging, destination);
            }
            finally
            {
                TypeDefinitionsAsmResolver.Reset();
                Cpp2IlApi.ResetInternalState();
                LibCpp2IlMain.Binary = null;
                LibCpp2IlMain.TheMetadata = null;
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
            }
        }
    }

    // Replace the generated Managed directory only after every module has been serialized.
    private static void Publish(string staging, string destination)
    {
        if (!Directory.Exists(destination))
        {
            Directory.Move(staging, destination);
            return;
        }
        string previous = destination + ".previous-" + Guid.NewGuid().ToString("N");
        Directory.Move(destination, previous);
        try
        {
            Directory.Move(staging, destination);
        }
        catch
        {
            if (!Directory.Exists(destination)) Directory.Move(previous, destination);
            throw;
        }
        Directory.Delete(previous, true);
    }
}
