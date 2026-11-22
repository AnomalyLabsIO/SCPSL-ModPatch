using System.Text;
using AsmResolver.DotNet;
using Cpp2IL.Core.Extensions;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Model.CustomAttributes;
using LibCpp2IL.BinaryStructures;

namespace SCPSL_ModPatch.IL2Cpp;

internal sealed class V39Attributes
{
    private readonly List<(MethodAnalysisContext Method, int Count)> _returnAttributes = new();

    private sealed class ReturnParameter : HasCustomAttributes
    {
        public override AssemblyAnalysisContext CustomAttributeAssembly { get; }
        protected override int CustomAttributeIndex => -1;

        public ReturnParameter(MethodAnalysisContext method, uint token) : base(token, method.AppContext)
        {
            CustomAttributeAssembly = method.CustomAttributeAssembly;
            InitCustomAttributeData();
            AnalyzeCustomAttributeData();
        }
    }

    // The pinned Cpp2IL exporter supports assembly/type/member/parameter owners but omits
    // the separate Param row for a method's return type. Use its normal attribute encoder,
    // then transfer those attributes to sequence zero once it has created the methods.
    public static V39Attributes Prepare(ApplicationAnalysisContext context)
    {
        var result = new V39Attributes();
        foreach (var assembly in context.Assemblies)
        {
            RestoreEmptyStrings(assembly);
            foreach (var type in assembly.Types)
            {
                RestoreEmptyStrings(type);
                foreach (var field in type.Fields) RestoreEmptyStrings(field);
                foreach (var property in type.Properties) RestoreEmptyStrings(property);
                foreach (var ev in type.Events) RestoreEmptyStrings(ev);
                foreach (var method in type.Methods)
                {
                    RestoreEmptyStrings(method);
                    foreach (var parameter in method.Parameters) RestoreEmptyStrings(parameter);
                    uint token = method.Definition?.returnParameterToken ?? 0;
                    if ((token & 0x00ffffff) == 0) continue;
                    var returned = new ReturnParameter(method, token);
                    if (returned.CustomAttributes is not { Count: > 0 } attributes) continue;
                    RestoreEmptyStrings(returned);
                    if (attributes.Any(a => !a.IsSuitableForEmission))
                        throw new InvalidDataException($"Incomplete return attribute on {method}.");
                    method.CustomAttributes!.AddRange(attributes);
                    result._returnAttributes.Add((method, attributes.Count));
                }
            }
        }
        return result;
    }

    public void RestoreReturns()
    {
        foreach (var (source, count) in _returnAttributes)
        {
            var method = source.GetExtraData<MethodDefinition>("AsmResolverMethod")
                ?? throw new InvalidDataException($"Missing emitted method {source}.");
            var output = method.Parameters.ReturnParameter.GetOrCreateDefinition().CustomAttributes;
            var attributes = method.CustomAttributes;
            int first = attributes.Count - count;
            for (int i = 0; i < count; i++)
            {
                var attr = attributes[first];
                attributes.RemoveAt(first);
                output.Add(attr);
            }
            source.CustomAttributes!.RemoveRange(source.CustomAttributes.Count - count, count);
        }
    }

    private static bool AmbiguousString(BaseCustomAttributeParameter argument) => argument switch
    {
        CustomAttributePrimitiveParameter p => p.PrimitiveType == Il2CppTypeEnum.IL2CPP_TYPE_STRING && p.PrimitiveValue == null,
        CustomAttributeArrayParameter a => a.ArrayElements.Any(AmbiguousString),
        _ => false
    };

    // The blob stores signed string lengths: -1 is null, 0 is empty. Cpp2IL preview 21
    // folds both to null. Revisit just the blobs with ambiguous values, including arrays
    // and named arguments. Delegate all other primitive values to Cpp2IL's decoder.
    private static void RestoreEmptyStrings(HasCustomAttributes owner)
    {
        if (owner.CustomAttributes == null || !owner.CustomAttributes.Any(a =>
            a.ConstructorParameters.Any(AmbiguousString) || a.Fields.Any(f => AmbiguousString(f.Value)) ||
            a.Properties.Any(p => AmbiguousString(p.Value)))) return;

        using var stream = new MemoryStream(owner.RawIl2CppCustomAttributeData.ToArray(), false);
        using var reader = new BinaryReader(stream, Encoding.Unicode);
        uint constructors = stream.ReadUnityCompressedUint();
        if (constructors != owner.CustomAttributes.Count) throw new InvalidDataException("Attribute count mismatch.");
        stream.Seek(checked(4L * constructors), SeekOrigin.Current);
        foreach (var attr in owner.CustomAttributes)
        {
            if (stream.ReadUnityCompressedUint() != attr.ConstructorParameters.Count ||
                stream.ReadUnityCompressedUint() != attr.Fields.Count ||
                stream.ReadUnityCompressedUint() != attr.Properties.Count)
                throw new InvalidDataException("Attribute argument count mismatch.");
            foreach (var p in attr.ConstructorParameters) ReadValue(reader, p, owner.AppContext, true);
            foreach (var p in attr.Fields.Select(f => f.Value).Concat(attr.Properties.Select(p => p.Value)))
            {
                ReadValue(reader, p, owner.AppContext, true);
                if (stream.ReadUnityCompressedInt() < 0) stream.ReadUnityCompressedUint(); // Inherited member owner.
            }
        }
    }

    private static void ReadValue(BinaryReader reader, BaseCustomAttributeParameter arg, ApplicationAnalysisContext context, bool prefixed)
    {
        var stream = reader.BaseStream;
        if (prefixed && (Il2CppTypeEnum)reader.ReadByte() == Il2CppTypeEnum.IL2CPP_TYPE_ENUM)
            stream.ReadUnityCompressedInt();
        if (arg is CustomAttributePrimitiveParameter p && p.PrimitiveType == Il2CppTypeEnum.IL2CPP_TYPE_STRING)
        {
            int length = stream.ReadUnityCompressedInt();
            if (length < -1 || length > stream.Length - stream.Position) throw new InvalidDataException("Invalid attribute string length.");
            if (length == 0) p.PrimitiveValue = string.Empty;
            else if (length > 0) stream.Seek(length, SeekOrigin.Current);
        }
        else if (arg is CustomAttributeArrayParameter array)
        {
            int length = stream.ReadUnityCompressedInt();
            if (length == -1 && array.IsNullArray) return;
            if (length != array.ArrayElements.Count) throw new InvalidDataException("Invalid attribute array length.");
            if ((Il2CppTypeEnum)reader.ReadByte() == Il2CppTypeEnum.IL2CPP_TYPE_ENUM) stream.ReadUnityCompressedInt();
            bool taggedElements = reader.ReadBoolean();
            foreach (var element in array.ArrayElements) ReadValue(reader, element, context, taggedElements);
        }
        else arg.ReadFromV29Blob(reader, context);
    }
}
