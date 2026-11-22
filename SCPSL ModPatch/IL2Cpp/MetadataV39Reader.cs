using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Text;
using Il2CppDumper;
using SectionHeader = System.Reflection.PortableExecutable.SectionHeader;
using SectionCharacteristics = System.Reflection.PortableExecutable.SectionCharacteristics;

namespace SCPSL_ModPatch.IL2Cpp
{
    /// <summary>
    /// Reads definition method pointers from unencrypted v39 metadata and an on-disk AMD64 PE.
    /// This is a patch-target map, not a replacement for Il2CppDumper's type reconstruction:
    /// generic instantiations, signatures, runtime metadata and dummy assemblies are not emitted.
    /// Layout references: LibCpp2IL/Metadata/Il2CppGlobalMetadataSectionHeader.cs,
    /// Il2CppVariableWidthIndex.cs, Il2CppTypeDefinition.cs and Il2CppMethodDefinition.cs,
    /// and BinaryStructures/Il2CppCodeGenModule.cs in https://github.com/SamboyCoding/Cpp2IL.
    /// </summary>
    internal static class MetadataV39Reader
    {
        const int HeaderSize = 380;
        const int SectionCount = 31;
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        public static ScriptJson Read(byte[] metadata, byte[] image) => Read(metadata, image, null);

        // Qualification needs to distinguish overloads and definitions with a null native slot.
        internal static ScriptJson Read(byte[] metadata, byte[] image, Action<string, uint, string, ulong>? observeMethod,
            Action<string>? observeImage = null)
        {
            ArgumentNullException.ThrowIfNull(metadata);
            ArgumentNullException.ThrowIfNull(image);
            try
            {
                return new Reader(metadata, image).Read(observeMethod, observeImage);
            }
            catch (OverflowException ex)
            {
                throw new InvalidDataException("IL2CPP v39: a metadata or native address calculation overflowed.", ex);
            }
            catch (DecoderFallbackException ex)
            {
                throw new InvalidDataException("IL2CPP v39: a metadata name is not valid UTF-8.", ex);
            }
        }

        static InvalidDataException Invalid(string message) => new InvalidDataException("IL2CPP v39: " + message);
        static int Width(int count) => count <= byte.MaxValue ? 1 : count <= ushort.MaxValue ? 2 : 4;
        static void CheckIndex(int index, int count, string label, bool optional = false)
        {
            if (index < (optional ? -1 : 0) || index >= count)
                throw Invalid($"{label} index {index} is outside its {count} records.");
        }
        static void CheckRange(int start, int count, int total, string label)
        {
            if (count < 0 || start < -1 || (count != 0 && start < 0) ||
                start > total || (start >= 0 && (long)start + count > total))
                throw Invalid($"{label} range ({start}, {count}) is outside its {total} records.");
        }

        readonly record struct Section(int Offset, int Size, int Count)
        {
            public int Stride(string name)
            {
                if (Count == 0)
                {
                    if (Size != 0) throw Invalid($"{name} contains bytes but declares no records.");
                    return 0;
                }
                if (Size % Count != 0) throw Invalid($"{name} has a fractional record size.");
                return Size / Count;
            }

            public void RequireStride(int expected, string name)
            {
                int actual = Stride(name);
                if (Count != 0 && actual != expected)
                    throw Invalid($"{name} record size {actual} does not match the v39 layout ({expected}).");
            }
        }

        sealed class TypeRow
        {
            public string Name = "";
            public string Namespace = "";
            public int Image = -1;
            public int Parent = -1;
            public int MethodStart;
            public int MethodCount;
            public int NestedStart;
            public int NestedCount;
        }

        readonly record struct ImageRow(string Name, int TypeStart, int TypeCount, int MethodCount);
        readonly record struct MethodRow(string Name, int DeclaringType, uint Token);
        readonly record struct Module(ulong Address, int PointerOffset, int Count);

        sealed class Reader
        {
            readonly byte[] _metadata;
            readonly byte[] _image;
            readonly Section[] _sections = new Section[SectionCount];
            readonly Dictionary<int, string> _strings = new Dictionary<int, string>();
            int _typeWidth;
            int _definitionWidth;
            int _containerWidth;
            int _parameterWidth;
            TypeRow[] _types = Array.Empty<TypeRow>();
            ImageRow[] _images = Array.Empty<ImageRow>();
            MethodRow[] _methods = Array.Empty<MethodRow>();

            public Reader(byte[] metadata, byte[] image)
            {
                _metadata = metadata;
                _image = image;
            }

            int Int(int at) => BinaryPrimitives.ReadInt32LittleEndian(_metadata.AsSpan(at, 4));
            uint UInt(int at) => BinaryPrimitives.ReadUInt32LittleEndian(_metadata.AsSpan(at, 4));
            ushort Short(int at) => BinaryPrimitives.ReadUInt16LittleEndian(_metadata.AsSpan(at, 2));
            int Index(int at, int width) => width switch
            {
                1 => _metadata[at] == byte.MaxValue ? -1 : _metadata[at],
                2 => Short(at) == ushort.MaxValue ? -1 : Short(at),
                4 => Int(at),
                _ => throw Invalid("An index width is unsupported.")
            };

            string Name(int index)
            {
                if (_strings.TryGetValue(index, out string? existing)) return existing;
                Section strings = _sections[2];
                CheckIndex(index, strings.Size, "String");
                int start = strings.Offset + index;
                int end = Array.IndexOf(_metadata, (byte)0, start, strings.Size - index);
                if (end < 0) throw Invalid($"String at index {index} is not terminated in the string table.");
                string result = Utf8.GetString(_metadata, start, end - start);
                _strings.Add(index, result);
                return result;
            }

            public ScriptJson Read(Action<string, uint, string, ulong>? observeMethod, Action<string>? observeImage)
            {
                ReadHeader();
                ReadTypes();
                ReadImages();
                ReadMethods();
                string[] names = TypeNames();
                var pe = new NativeImage(_image);
                Module[] modules = ResolveModules(pe);
                VerifyModuleRegistration(pe, modules);
                if (observeImage != null)
                    foreach (var image in _images) observeImage(image.Name);
                var result = new ScriptJson();
                foreach (MethodRow method in _methods)
                {
                    int image = _types[method.DeclaringType].Image;
                    Module module = modules[image];
                    int slot = checked((int)(method.Token & 0x00FFFFFF) - 1);
                    ulong address = pe.Pointer(module.PointerOffset + slot * 8);
                    if (address != 0 && !pe.TryMap(address, 1, out _, executable: true))
                        throw Invalid($"Method {names[method.DeclaringType]}$${method.Name} points outside executable file-backed PE data.");
                    if (address == 0 && observeMethod == null) continue;
                    string name = names[method.DeclaringType] + "$$" + method.Name;
                    ulong rva = address == 0 ? 0 : address - pe.ImageBase;
                    observeMethod?.Invoke(_images[image].Name, method.Token, name, rva);
                    if (address == 0) continue;
                    result.ScriptMethod.Add(new ScriptMethod
                    {
                        Address = rva,
                        Name = name,
                        Signature = "",
                        TypeSignature = ""
                    });
                }
                result.Addresses = result.ScriptMethod.Select(method => method.Address).Distinct().OrderBy(address => address).ToArray();
                return result;
            }

            void ReadHeader()
            {
                if (_metadata.Length < HeaderSize || UInt(0) != 0xFAB11BAF)
                    throw Invalid("The metadata magic or header length is invalid.");
                if (Int(4) != 39) throw Invalid("This reader requires metadata version 39.");
                for (int i = 0; i < SectionCount; i++)
                {
                    int at = 8 + i * 12;
                    var section = new Section(Int(at), Int(at + 4), Int(at + 8));
                    if (section.Offset < 0 || (section.Size > 0 && section.Offset < HeaderSize) || section.Size < 0 || section.Count < 0 ||
                        (long)section.Offset + section.Size > _metadata.Length)
                        throw Invalid($"Header section {i} is outside the metadata file.");
                    _sections[i] = section;
                }
                if (_sections[0].Offset != HeaderSize) throw Invalid("The counted v39 header has an unexpected size.");
                Section[] occupied = _sections.Where(section => section.Size != 0).OrderBy(section => section.Offset).ToArray();
                for (int i = 1; i < occupied.Length; i++)
                    if ((long)occupied[i - 1].Offset + occupied[i - 1].Size > occupied[i].Offset)
                        throw Invalid("Metadata sections overlap.");

                _definitionWidth = Width(_sections[19].Count);
                _containerWidth = Width(_sections[14].Count);
                _parameterWidth = Width(_sections[10].Count);
                _typeWidth = _sections[18].Count != 0
                    ? _sections[18].Stride("Interface offsets") - 4
                    : (_sections[19].Stride("Types") - 68 - _containerWidth) / 3;
                if (_typeWidth is not (1 or 2 or 4)) throw Invalid("The native type-index width cannot be determined.");
                _sections[0].RequireStride(4, "String literal offsets");
                _sections[3].RequireStride(20 + _typeWidth, "Events");
                _sections[4].RequireStride(20, "Properties");
                _sections[5].RequireStride(20 + _definitionWidth + _typeWidth + _parameterWidth + _containerWidth, "Methods");
                _sections[6].RequireStride(_parameterWidth + _typeWidth + 4, "Parameter defaults");
                _sections[7].RequireStride(8 + _typeWidth, "Field defaults");
                _sections[9].RequireStride(8 + _typeWidth, "Marshaled fields");
                _sections[10].RequireStride(8 + _typeWidth, "Parameters");
                _sections[11].RequireStride(8 + _typeWidth, "Fields");
                _sections[12].RequireStride(12 + _containerWidth, "Generic parameters");
                _sections[13].RequireStride(_typeWidth, "Generic constraints");
                _sections[14].RequireStride(16, "Generic containers");
                _sections[15].RequireStride(4, "Nested types");
                _sections[16].RequireStride(_typeWidth, "Interfaces");
                _sections[17].RequireStride(4, "Virtual methods");
                _sections[18].RequireStride(4 + _typeWidth, "Interface offsets");
                _sections[19].RequireStride(68 + 3 * _typeWidth + _containerWidth, "Types");
                _sections[20].RequireStride(32 + 2 * _definitionWidth, "Images");
                _sections[21].RequireStride(68, "Assemblies");
                _sections[22].RequireStride(4 + _typeWidth, "Field references");
                _sections[23].RequireStride(4, "Assembly references");
                _sections[25].RequireStride(8, "Attribute ranges");
                _sections[26].RequireStride(_typeWidth, "Indirect-call types");
                _sections[27].RequireStride(8, "Indirect-call ranges");
                _sections[30].RequireStride(4, "Exported types");
                if (_sections[19].Count == 0 || _sections[20].Count == 0 || _sections[20].Count > 4096)
                    throw Invalid("The metadata has no types/images or exceeds the supported 4096-image limit.");
                if (_sections[21].Count != _sections[20].Count)
                    throw Invalid("The image and assembly counts disagree.");
                if (_sections[0].Count != checked(_sections[1].Count + 1))
                    throw Invalid("The string literal table is missing its terminal offset.");
                uint previous = 0;
                for (int i = 0; i < _sections[0].Count; i++)
                {
                    uint offset = UInt(_sections[0].Offset + i * 4);
                    if ((i == 0 && offset != 0) || offset < previous || offset > _sections[1].Size)
                        throw Invalid("String literal offsets are not ordered within their data section.");
                    previous = offset;
                }
                if (previous != _sections[1].Size) throw Invalid("The terminal string literal offset does not match the data size.");
            }

            void ReadTypes()
            {
                Section table = _sections[19];
                int stride = table.Stride("Types");
                _types = new TypeRow[table.Count];
                for (int i = 0; i < _types.Length; i++)
                {
                    int at = table.Offset + i * stride;
                    int starts = at + 12 + 3 * _typeWidth + _containerWidth;
                    int counts = starts + 32;
                    CheckIndex(Index(at + 8 + 3 * _typeWidth, _containerWidth), _sections[14].Count, "Type generic container", optional: true);
                    var row = new TypeRow
                    {
                        Name = Name(Int(at)), Namespace = Name(Int(at + 4)),
                        MethodStart = Int(starts + 4), MethodCount = Short(counts),
                        NestedStart = Int(starts + 16), NestedCount = Short(counts + 8)
                    };
                    if (row.Name.Length == 0) throw Invalid($"Type {i} has an empty name.");
                    CheckRange(row.MethodStart, row.MethodCount, _sections[5].Count, "Type methods");
                    CheckRange(row.NestedStart, row.NestedCount, _sections[15].Count, "Nested types");
                    CheckRange(Int(starts), Short(counts + 4), _sections[11].Count, "Type fields");
                    CheckRange(Int(starts + 8), Short(counts + 6), _sections[3].Count, "Type events");
                    CheckRange(Int(starts + 12), Short(counts + 2), _sections[4].Count, "Type properties");
                    CheckRange(Int(starts + 20), Short(counts + 12), _sections[16].Count, "Type interfaces");
                    CheckRange(Int(starts + 24), Short(counts + 10), _sections[17].Count, "Type virtual methods");
                    CheckRange(Int(starts + 28), Short(counts + 14), _sections[18].Count, "Type interface offsets");
                    _types[i] = row;
                }
                for (int i = 0; i < _types.Length; i++)
                {
                    TypeRow owner = _types[i];
                    for (int j = 0; j < owner.NestedCount; j++)
                    {
                        int child = Int(_sections[15].Offset + (owner.NestedStart + j) * 4);
                        CheckIndex(child, _types.Length, "Nested type");
                        if (child == i || _types[child].Parent != -1) throw Invalid("A nested type is self-referential or has multiple owners.");
                        _types[child].Parent = i;
                    }
                }
            }

            void ReadImages()
            {
                Section table = _sections[20];
                int stride = table.Stride("Images");
                _images = new ImageRow[table.Count];
                var names = new HashSet<string>(StringComparer.Ordinal);
                var assemblies = new HashSet<int>();
                for (int i = 0; i < table.Count; i++)
                {
                    int at = table.Offset + i * stride;
                    string name = Name(Int(at));
                    if (name.Length == 0 || name.Length > 4096 || !names.Add(name))
                        throw Invalid("Image names must be nonempty, unique and at most 4096 characters.");
                    int assembly = Int(at + 4);
                    CheckIndex(assembly, _sections[21].Count, "Image assembly");
                    if (!assemblies.Add(assembly) || Int(_sections[21].Offset + assembly * 68) != i)
                        throw Invalid("Image/assembly ownership is inconsistent.");
                    int start = Index(at + 8, _definitionWidth);
                    int count = checked((int)UInt(at + 8 + _definitionWidth));
                    CheckRange(start, count, _types.Length, "Image types");
                    int methodCount = 0;
                    for (int j = 0; j < count; j++)
                    {
                        TypeRow type = _types[start + j];
                        if (type.Image != -1) throw Invalid("Images have overlapping type ranges.");
                        type.Image = i;
                        methodCount = checked(methodCount + type.MethodCount);
                    }
                    _images[i] = new ImageRow(name, start, count, methodCount);
                }
                foreach (TypeRow type in _types)
                    if (type.Image < 0 || (type.Parent >= 0 && _types[type.Parent].Image != type.Image))
                        throw Invalid("A type has no image or its enclosing type belongs to another image.");
            }

            void ReadMethods()
            {
                Section table = _sections[5];
                int stride = table.Stride("Methods");
                _methods = new MethodRow[table.Count];
                int[] owners = Enumerable.Repeat(-1, table.Count).ToArray();
                for (int i = 0; i < _types.Length; i++)
                    for (int j = 0; j < _types[i].MethodCount; j++)
                    {
                        int method = _types[i].MethodStart + j;
                        if (owners[method] != -1) throw Invalid("Type method ranges overlap.");
                        owners[method] = i;
                    }
                var tokens = _images.Select(_ => new HashSet<uint>()).ToArray();
                for (int i = 0; i < table.Count; i++)
                {
                    int at = table.Offset + i * stride;
                    string name = Name(Int(at));
                    int owner = Index(at + 4, _definitionWidth);
                    CheckIndex(owner, _types.Length, "Method declaring type");
                    if (owner != owners[i]) throw Invalid("Method declaring types and type method ranges disagree.");
                    if (name.Length == 0) throw Invalid("A method has an empty name.");
                    int parameterAt = at + 8 + _definitionWidth + _typeWidth;
                    CheckRange(Index(parameterAt, _parameterWidth), Short(at + stride - 2), _sections[10].Count, "Method parameters");
                    int containerAt = parameterAt + _parameterWidth;
                    CheckIndex(Index(containerAt, _containerWidth), _sections[14].Count, "Method generic container", optional: true);
                    uint token = UInt(containerAt + _containerWidth);
                    int image = _types[owner].Image;
                    uint row = token & 0x00FFFFFF;
                    if ((token & 0xFF000000) != 0x06000000 || row == 0 || row > _images[image].MethodCount || !tokens[image].Add(token))
                        throw Invalid($"Method {i} has a duplicate or out-of-range MethodDef token 0x{token:X8}.");
                    _methods[i] = new MethodRow(name, owner, token);
                }
            }

            string[] TypeNames()
            {
                string[] names = new string[_types.Length];
                byte[] state = new byte[_types.Length];
                for (int i = 0; i < _types.Length; i++)
                {
                    var path = new List<int>();
                    int current = i;
                    while (current != -1 && state[current] == 0)
                    {
                        state[current] = 1;
                        path.Add(current);
                        current = _types[current].Parent;
                    }
                    if (current != -1 && state[current] == 1) throw Invalid("Nested type ownership contains a cycle.");
                    for (int j = path.Count - 1; j >= 0; j--)
                    {
                        int index = path[j];
                        TypeRow type = _types[index];
                        string prefix = type.Parent >= 0 ? names[type.Parent] : type.Namespace;
                        if ((long)prefix.Length + type.Name.Length > 65536) throw Invalid("A nested type name exceeds the supported length.");
                        names[index] = prefix.Length == 0 ? type.Name : prefix + "." + type.Name;
                        state[index] = 2;
                    }
                }
                return names;
            }

            Module[] ResolveModules(NativeImage pe)
            {
                var namePointers = new Dictionary<ulong, int>();
                for (int i = 0; i < _images.Length; i++)
                {
                    byte[] needle = Utf8.GetBytes(_images[i].Name + "\0");
                    foreach (NativeSection section in pe.Sections)
                    {
                        int searched = 0;
                        while (searched < section.Length)
                        {
                            int relative = _image.AsSpan(section.Offset + searched, section.Length - searched).IndexOf(needle);
                            if (relative < 0) break;
                            searched += relative;
                            namePointers.Add(pe.ImageBase + section.Rva + (ulong)searched, i);
                            searched++;
                        }
                    }
                }
                Module?[] modules = new Module?[_images.Length];
                foreach (NativeSection section in pe.Sections)
                {
                    for (int relative = section.AlignedStart; relative <= section.Length - 24; relative += 8)
                    {
                        int offset = section.Offset + relative;
                        if (!namePointers.TryGetValue(pe.Pointer(offset), out int image)) continue;
                        int count = _images[image].MethodCount;
                        if (pe.UInt(offset + 8) != count) continue;
                        ulong pointers = pe.Pointer(offset + 16);
                        int pointerOffset = 0;
                        if (count != 0 && !pe.TryMap(pointers, checked(count * 8), out pointerOffset)) continue;
                        // No body is represented by a zero slot; every other slot must map to code.
                        bool valid = true;
                        for (int slot = 0; slot < count; slot++)
                        {
                            ulong address = pe.Pointer(pointerOffset + slot * 8);
                            if (address != 0 && !pe.TryMap(address, 1, out _, executable: true)) { valid = false; break; }
                        }
                        if (!valid) continue;
                        if (modules[image].HasValue) throw Invalid($"Multiple native code-generation modules match {_images[image].Name}.");
                        modules[image] = new Module(pe.ImageBase + section.Rva + (ulong)relative, pointerOffset, count);
                    }
                }
                return modules.Select((module, i) => module ?? throw Invalid($"No native code-generation module matches {_images[i].Name} and its method count.")).ToArray();
            }

            void VerifyModuleRegistration(NativeImage pe, Module[] modules)
            {
                var expected = modules.Select(module => module.Address).ToHashSet();
                int matches = 0;
                foreach (NativeSection section in pe.Sections)
                {
                    for (int relative = section.AlignedStart; relative <= section.Length - 16; relative += 8)
                    {
                        int offset = section.Offset + relative;
                        if (pe.UInt(offset) != modules.Length || !pe.TryMap(pe.Pointer(offset + 8), checked(modules.Length * 8), out int table)) continue;
                        var seen = new HashSet<ulong>();
                        for (int i = 0; i < modules.Length; i++)
                        {
                            ulong entry = pe.Pointer(table + i * 8);
                            if (!expected.Contains(entry) || !seen.Add(entry)) break;
                        }
                        if (seen.Count == modules.Length && ++matches > 1)
                            throw Invalid("Multiple native registration tables list the code-generation modules.");
                    }
                }
                if (matches != 1) throw Invalid("A unique native registration table for all metadata images was not found.");
            }
        }

        readonly record struct NativeSection(ulong Rva, int Offset, int Length, bool Executable)
        {
            public int AlignedStart => (int)((8 - Rva % 8) % 8);
        }

        sealed class NativeImage
        {
            readonly byte[] _bytes;
            public ulong ImageBase { get; }
            public NativeSection[] Sections { get; }

            public NativeImage(byte[] bytes)
            {
                _bytes = bytes;
                using var stream = new MemoryStream(bytes, writable: false);
                using var reader = new PEReader(stream);
                PEHeaders headers = reader.PEHeaders;
                PEHeader? optional = headers.PEHeader;
                if (optional == null || optional.Magic != PEMagic.PE32Plus || headers.CoffHeader.Machine != Machine.Amd64)
                    throw new NotSupportedException("IL2CPP v39 mapping currently supports only AMD64 PE32+ game assemblies.");
                ImageBase = optional.ImageBase;
                if (ImageBase == 0 || ImageBase % 8 != 0 || optional.SizeOfHeaders <= 0 || optional.SizeOfHeaders > bytes.Length || optional.SizeOfImage <= 0)
                    throw Invalid("PE image base/header bounds are invalid.");
                var sections = new List<NativeSection>();
                SectionHeader[] virtualOrder = headers.SectionHeaders.OrderBy(section => section.VirtualAddress).ToArray();
                SectionHeader[] rawOrder = headers.SectionHeaders.Where(section => section.SizeOfRawData > 0)
                    .OrderBy(section => section.PointerToRawData).ToArray();
                // The downstream Il2CppDumper PE mapper includes the virtual end address.
                // Reject touching extents as well as overlaps so it cannot select a preceding
                // section for the first byte of another section, including zero-filled tails.
                for (int i = 1; i < virtualOrder.Length; i++)
                    if ((long)virtualOrder[i - 1].VirtualAddress + virtualOrder[i - 1].VirtualSize >= virtualOrder[i].VirtualAddress)
                        throw Invalid("PE virtual section ranges overlap or touch at an ambiguous mapping boundary.");
                for (int i = 1; i < rawOrder.Length; i++)
                    if ((long)rawOrder[i - 1].PointerToRawData + rawOrder[i - 1].SizeOfRawData > rawOrder[i].PointerToRawData)
                        throw Invalid("PE raw section ranges overlap.");
                foreach (SectionHeader section in headers.SectionHeaders)
                {
                    if (section.VirtualAddress < optional.SizeOfHeaders || section.VirtualSize < 0 || section.SizeOfRawData < 0 ||
                        (section.SizeOfRawData > 0 && section.VirtualSize == 0) ||
                        (section.SizeOfRawData > 0 && section.PointerToRawData < optional.SizeOfHeaders) ||
                        (long)section.PointerToRawData + section.SizeOfRawData > bytes.Length)
                        throw Invalid("A PE section has invalid file or virtual bounds.");
                    int memorySize = section.VirtualSize == 0 ? section.SizeOfRawData : section.VirtualSize;
                    if ((long)section.VirtualAddress + memorySize > optional.SizeOfImage)
                        throw Invalid("A PE section extends past SizeOfImage.");
                    int length = Math.Min(memorySize, section.SizeOfRawData);
                    if (length != 0)
                        sections.Add(new NativeSection((ulong)section.VirtualAddress, section.PointerToRawData, length,
                            (section.SectionCharacteristics & SectionCharacteristics.MemExecute) != 0));
                }
                Sections = sections.OrderBy(section => section.Rva).ToArray();
                for (int i = 1; i < Sections.Length; i++)
                    if (Sections[i - 1].Rva + (ulong)Sections[i - 1].Length > Sections[i].Rva)
                        throw Invalid("File-backed PE section addresses overlap.");
                NativeSection[] raw = Sections.OrderBy(section => section.Offset).ToArray();
                for (int i = 1; i < raw.Length; i++)
                    if ((long)raw[i - 1].Offset + raw[i - 1].Length > raw[i].Offset)
                        throw Invalid("File-backed PE section ranges overlap.");
                checked { _ = ImageBase + (ulong)optional.SizeOfImage; }
            }

            public ulong Pointer(int offset) => BinaryPrimitives.ReadUInt64LittleEndian(_bytes.AsSpan(offset, 8));
            public uint UInt(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(_bytes.AsSpan(offset, 4));

            public bool TryMap(ulong address, int length, out int offset, bool executable = false)
            {
                offset = 0;
                if (address < ImageBase || length <= 0) return false;
                ulong rva = address - ImageBase;
                foreach (NativeSection section in Sections)
                {
                    if (rva < section.Rva || (executable && !section.Executable)) continue;
                    ulong displacement = rva - section.Rva;
                    if (displacement > (ulong)section.Length || (ulong)length > (ulong)section.Length - displacement) continue;
                    offset = checked(section.Offset + (int)displacement);
                    return true;
                }
                return false;
            }
        }
    }
}
