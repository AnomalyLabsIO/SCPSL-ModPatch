using Il2CppDumper;

namespace SCPSL_ModPatch.IL2Cpp;

/// <summary>
/// Reads the same method names and RVAs as the v31 script generator, including generic
/// instantiations in their original order. Modern version readers need no C++ signatures.
/// </summary>
internal static class V31MethodMap
{
    internal static ScriptJson Create(Metadata metadata, Il2Cpp binary, HashSet<string>? requested = null)
    {
        var executor = new Il2CppExecutor(metadata, binary);
        var script = new ScriptJson();
        foreach (var image in metadata.imageDefs)
        {
            string imageName = metadata.GetStringFromIndex(image.nameIndex);
            int end = checked(image.typeStart + (int)image.typeCount);
            for (int typeIndex = image.typeStart; typeIndex < end; typeIndex++)
            {
                var type = metadata.typeDefs[typeIndex];
                string typeName = executor.GetTypeDefName(type, true, true);
                for (int j = 0; j < type.method_count; j++)
                {
                    int index = metadata.GetMethodIndexFromTypeDefinition(typeIndex, j);
                    var method = metadata.methodDefs[index];
                    ulong pointer = binary.GetMethodPointer(imageName, method);
                    if (pointer != 0)
                        Add(typeName, metadata.GetStringFromIndex(method.nameIndex), pointer);

                    if (!binary.methodDefinitionMethodSpecs.TryGetValue(index, out var specs))
                        continue;
                    foreach (var spec in specs)
                    {
                        ulong generic = binary.methodSpecGenericMethodPointers[spec];
                        if (generic == 0) continue;
                        var (owner, name) = executor.GetMethodSpecName(spec, true);
                        Add(owner, name, generic);
                    }
                }
            }
        }
        script.Addresses = script.ScriptMethod.Select(method => method.Address).Distinct().OrderBy(rva => rva).ToArray();
        return script;

        void Add(string type, string method, ulong pointer)
        {
            string name = type + "$$" + method;
            if (requested == null || requested.Contains(name))
                script.ScriptMethod.Add(new ScriptMethod { Name = name, Address = binary.GetRVA(pointer), Signature = "", TypeSignature = "" });
        }
    }
}
