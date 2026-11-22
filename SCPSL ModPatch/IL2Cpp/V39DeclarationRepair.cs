using System.Buffers.Binary;
using AsmResolver;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Metadata.Tables;
using Cpp2IL.Core.Model.Contexts;
using LibCpp2IL.BinaryStructures;
using LibCpp2IL.Metadata;

namespace SCPSL_ModPatch.IL2Cpp
{
    internal static class V39DeclarationRepair
    {
        internal static void RestoreMethodImplementationFlags(ApplicationAnalysisContext context)
        {
            foreach (var type in context.AllTypes)
            foreach (var method in type.Methods)
            {
                if (method.Definition is not { } source ||
                    (source.iflags & (ushort)MethodImplAttributes.InternalCall) == 0 ||
                    method.GetExtraData<MethodDefinition>("AsmResolverMethod") is not { } target)
                    continue;

                // Preview 21 masks 0xF000 as Unity-specific flags, including ECMA InternalCall.
                target.ImplAttributes |= MethodImplAttributes.InternalCall;
                target.CilMethodBody = null;
            }
        }

        internal static void RestoreScalarFieldInitializers(ApplicationAnalysisContext context)
        {
            var data = context.Metadata.metadataHeader.fieldAndParameterDefaultValueData;
            foreach (var type in context.AllTypes)
            foreach (var field in type.Fields)
            {
                var source = field.BackingData?.Field;
                if (source?.RawFieldType is not { } fieldType ||
                    field.GetExtraData<FieldDefinition>("AsmResolverField") is not { HasFieldRva: true } target ||
                    source.DefaultValue is not { dataIndex.IsNull: false } initialValue)
                    continue;

                // An RVA field's data is the little-endian field payload. The same table also
                // contains encoded constants for regular fields, which must use the normal reader.
                int length = fieldType.Type switch
                {
                    Il2CppTypeEnum.IL2CPP_TYPE_BOOLEAN or Il2CppTypeEnum.IL2CPP_TYPE_I1 or Il2CppTypeEnum.IL2CPP_TYPE_U1 => 1,
                    Il2CppTypeEnum.IL2CPP_TYPE_CHAR or Il2CppTypeEnum.IL2CPP_TYPE_I2 or Il2CppTypeEnum.IL2CPP_TYPE_U2 => 2,
                    Il2CppTypeEnum.IL2CPP_TYPE_I4 or Il2CppTypeEnum.IL2CPP_TYPE_U4 or Il2CppTypeEnum.IL2CPP_TYPE_R4 => 4,
                    Il2CppTypeEnum.IL2CPP_TYPE_I8 or Il2CppTypeEnum.IL2CPP_TYPE_U8 or Il2CppTypeEnum.IL2CPP_TYPE_R8 => 8,
                    _ => 0
                };
                if (length == 0) continue;
                int offset = initialValue.dataIndex.Value;
                if (offset < 0 || offset > data.Size - length)
                    throw new InvalidDataException($"Invalid v39 initializer range for {field.Name}.");
                target.FieldRva = new DataSegment(
                    context.Metadata.ReadByteArrayAtRawAddress(checked(data.Offset + offset), length));
            }
        }

        internal static void RestoreFixedStringMarshaling(ApplicationAnalysisContext context)
        {
            var table = context.Metadata.metadataHeader.fieldMarshaledSizes;
            if (table.Count == 0) return;
            int stride = table.Size / table.Count;
            if (stride is not (9 or 10 or 12) || (long)stride * table.Count != table.Size ||
                table.Offset < 0 || (long)table.Offset + table.Size > context.Metadata.Length)
                throw new InvalidDataException("Invalid v39 field marshaling size table.");

            var bytes = context.Metadata.ReadByteArrayAtRawAddress(table.Offset, table.Size);
            var sizes = new Dictionary<int, int>();
            for (int i = 0; i < table.Count; i++)
            {
                var row = bytes.AsSpan(i * stride, stride);
                int index = BinaryPrimitives.ReadInt32LittleEndian(row);
                int size = BinaryPrimitives.ReadInt32LittleEndian(row[^4..]);
                if (index < 0 || index >= context.Metadata.metadataHeader.fields.Count || !sizes.TryAdd(index, size))
                    throw new InvalidDataException("Invalid field index in the v39 marshaling size table.");
            }

            foreach (var type in context.AllTypes)
            foreach (var field in type.Fields)
            {
                if (field.BackingData?.Field is not { } source ||
                    source.RawFieldType?.Type != Il2CppTypeEnum.IL2CPP_TYPE_STRING ||
                    field.GetExtraData<FieldDefinition>("AsmResolverField") is not
                        { HasFieldMarshal: true, MarshalDescriptor: null } target ||
                    !sizes.TryGetValue(source.FieldIndex.Value, out int size) || size <= 0)
                    continue;

                // Unity's metadata collector uses the narrow charset here. Its string marshaler
                // returns a nonzero size only for ByValTStr, whose recorded size is the character count.
                target.MarshalDescriptor = new FixedSysStringMarshalDescriptor(size);
            }
        }

        // Call before any Cpp2IL processing or output layer caches the generic parameter constraints.
        internal static void RestoreConstraintIndices(ApplicationAnalysisContext context)
        {
            var metadata = context.Metadata;
            if (metadata.MetadataVersion != 39) throw new InvalidDataException("Expected IL2CPP metadata v39.");
            var table = metadata.metadataHeader.genericParameterConstraints;
            if (table.Count < 0 || table.Size < 0 || table.Offset < 0 ||
                (long)table.Offset + table.Size > metadata.Length)
                throw new InvalidDataException("The v39 generic constraint table is out of bounds.");

            // LibCpp2IL pre-release.21 reads Size / 4 indices. V39 stores Count indices of 1, 2 or 4 bytes.
            int width = table.Count == 0 ? 0 : table.Size / table.Count;
            if ((long)width * table.Count != table.Size || (table.Count != 0 && width is not (1 or 2 or 4)))
                throw new InvalidDataException("The v39 generic constraint table has an invalid index width.");
            var bytes = metadata.ReadByteArrayAtRawAddress(table.Offset, table.Size);
            var indices = new Il2CppVariableWidthIndex<Il2CppType>[table.Count];
            for (int i = 0; i < indices.Length; i++)
            {
                var row = bytes.AsSpan(i * width, width);
                int index = width switch
                {
                    1 => row[0],
                    2 => BinaryPrimitives.ReadUInt16LittleEndian(row),
                    _ => BinaryPrimitives.ReadInt32LittleEndian(row)
                };
                if (index < 0 || index >= context.Binary.NumTypes ||
                    (width == 1 && index == byte.MaxValue) || (width == 2 && index == ushort.MaxValue))
                    throw new InvalidDataException($"The v39 constraint at row {i} references invalid native type {index}.");
                indices[i] = Il2CppVariableWidthIndex<Il2CppType>.MakeTemporaryForFixedWidthUsage(index);
            }

            for (int i = 0; i < metadata.metadataHeader.genericParameters.Count; i++)
            {
                var index = Il2CppVariableWidthIndex<Il2CppGenericParameter>.MakeTemporaryForFixedWidthUsage(i);
                var parameter = metadata.GetGenericParameterFromIndex(index);
                if (parameter.constraintsCount < 0 || (parameter.constraintsCount != 0 &&
                    (parameter.constraintsStart < 0 || parameter.constraintsStart + parameter.constraintsCount > indices.Length)))
                    throw new InvalidDataException($"The v39 generic parameter at row {i} has an invalid constraint range.");
            }
            metadata.constraintIndices = indices;
        }

        // Call after Cpp2IL builds its AsmResolver assemblies. Write with PreserveAssemblyReferenceIndices.
        internal static void RestoreAssemblyReferences(ApplicationAnalysisContext context)
        {
            var metadata = context.Metadata;
            if (metadata.MetadataVersion != 39) throw new InvalidDataException("Expected IL2CPP metadata v39.");
            var assemblies = context.Assemblies.Where(a => a.Definition != null).ToDictionary(
                a => a.Definition!,
                a => a.GetExtraData<AssemblyDefinition>("AsmResolverAssembly")
                     ?? throw new InvalidDataException($"Cpp2IL did not emit assembly {a.Name}."));
            foreach (var pair in assemblies)
            {
                var source = pair.Key;
                var module = pair.Value.ManifestModule ?? throw new InvalidDataException("Missing assembly manifest module.");
                int start = source.ReferencedAssemblyStart;
                int count = source.ReferencedAssemblyCount;
                if (count < 0 || (count != 0 && (start < 0 || (long)start + count > metadata.referencedAssemblies.Length)))
                    throw new InvalidDataException($"Invalid v39 assembly reference range for {pair.Value.Name}.");
                for (int i = 0; i < count; i++)
                {
                    int index = metadata.referencedAssemblies[start + i];
                    if ((uint)index >= (uint)metadata.AssemblyDefinitions.Length ||
                        !assemblies.TryGetValue(metadata.AssemblyDefinitions[index], out var target))
                        throw new InvalidDataException($"Invalid v39 assembly reference {index} in {pair.Value.Name}.");
                    var reference = module.AssemblyReferences.FirstOrDefault(r =>
                        string.Equals(r.FullName, target.FullName, StringComparison.OrdinalIgnoreCase));
                    if (reference == null)
                    {
                        reference = new AssemblyReference(target);
                        module.AssemblyReferences.Add(reference);
                    }
                    // Unused references disappear with dummy method bodies. On a new module, even the
                    // preserve-indices builder needs a token assigned for otherwise unreachable rows.
                    if (reference.MetadataToken.Rid == 0)
                        module.TokenAllocator.AssignNextAvailableToken(reference);
                }
            }
        }
    }
}
