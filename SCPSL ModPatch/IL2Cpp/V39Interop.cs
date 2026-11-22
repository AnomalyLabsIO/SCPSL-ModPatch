using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Text;
using AsmResolver.DotNet;
using AsmResolver.PE.DotNet.Metadata.Tables;
using Cpp2IL.Core.Model.Contexts;
using Iced.Intel;
using PEImage = AsmResolver.PE.PEImage;

namespace SCPSL_ModPatch.IL2Cpp;

// Unity 6000.4 Win64 emits a guarded call to il2cpp_codegen_resolve with a
// PInvokeArguments value (libil2cpp/il2cpp-pinvoke-support.h) in each dynamic import wrapper.
internal sealed class V39Interop
{
    private readonly byte[] _image;
    private readonly SectionHeader[] _sections;
    private readonly Dictionary<ulong, string> _win32Imports = new();
    private readonly Dictionary<ulong, bool> _lastErrorHelpers = new();

    internal static void Restore(ApplicationAnalysisContext context, byte[] image)
    {
        using var pe = new PEReader(new MemoryStream(image, writable: false));
        if (pe.PEHeaders.CoffHeader.Machine != Machine.Amd64 || pe.PEHeaders.PEHeader?.Magic != PEMagic.PE32Plus)
            return;
        var reader = new V39Interop(image, pe.PEHeaders.SectionHeaders.ToArray());
        foreach (var type in context.AllTypes)
        foreach (var method in type.Methods)
        {
            if (method.Definition == null || method.GetExtraData<MethodDefinition>("AsmResolverMethod") is not
                { IsPInvokeImpl: true, ImplementationMap: null } target || method.Rva == 0 ||
                reader.ReadImport(method.Rva) is not { } import) continue;

            var references = target.DeclaringType!.DeclaringModule!.ModuleReferences;
            var reference = references.FirstOrDefault(r => r.Name?.ToString() == import.Library);
            if (reference == null)
            {
                reference = new ModuleReference(import.Library);
                references.Add(reference);
            }
            target.ImplementationMap = new ImplementationMap(reference, import.Entry, import.Flags);
        }
    }

    private V39Interop(byte[] image, SectionHeader[] sections)
    {
        _image = image;
        _sections = sections;
        foreach (var library in PEImage.FromBytes(image).Imports)
        {
            if (!string.Equals(library.Name, "kernel32.dll", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(library.Name, "kernelbase.dll", StringComparison.OrdinalIgnoreCase) &&
                library.Name?.StartsWith("api-ms-win-", StringComparison.OrdinalIgnoreCase) != true) continue;
            foreach (var symbol in library.Symbols)
                if (symbol.Name is "GetLastError" or "TlsGetValue" && symbol.AddressTableEntry != null)
                    _win32Imports[symbol.AddressTableEntry.Rva] = symbol.Name;
        }
    }

    private sealed record Import(string Library, string Entry, ImplementationMapAttributes Flags);

    private Import? ReadImport(ulong rva)
    {
        var code = Instructions(rva);
        if (code.Count == 0) return null;
        // Track only the frame aliases used in the MSVC prologue. The cache guard must
        // jump over exactly the resolver and its store back to the same cache slot.
        var frames = new Dictionary<Register, long> { [Register.RSP] = 0 };
        ulong cache = 0;
        ulong initFlag = 0;
        Register cacheRegister = Register.None;
        bool tested = false;
        int branch = 0;
        for (; branch < code.Count; branch++)
        {
            var i = code[branch];
            if (i.Mnemonic == Mnemonic.Jne)
            {
                if (tested && cache != 0) break;
                // Some wrappers first initialize runtime metadata under a separate
                // one-byte guard. Resume at its join only for the matching flag store.
                int join = code.FindIndex(branch + 1, op => op.IP == i.NearBranchTarget);
                if (initFlag == 0 || join < branch + 4 || (join - branch) % 2 != 0) return null;
                for (int load = branch + 1; load < join - 1; load += 2)
                    if (code[load].Mnemonic != Mnemonic.Lea || code[load].Op0Register != Register.RCX ||
                        !code[load].IsIPRelativeMemoryOperand ||
                        code[load + 1].Mnemonic != Mnemonic.Call || !IsRelativeBranch(code[load + 1])) return null;
                var write = code[join - 1];
                if (write.Mnemonic != Mnemonic.Mov || !write.IsIPRelativeMemoryOperand ||
                    write.IPRelativeMemoryAddress != initFlag || write.MemorySize.GetSize() != 1 ||
                    !IsImmediate(write.Op1Kind) || write.GetImmediate(1) != 1) return null;
                branch = join - 1;
                initFlag = cache = 0;
                cacheRegister = Register.None;
                continue;
            }
            if (i.FlowControl != FlowControl.Next) return null;
            if (i.Mnemonic == Mnemonic.Push) frames[Register.RSP] -= 8;
            else if (i.Mnemonic == Mnemonic.Sub && i.Op0Register == Register.RSP && IsImmediate(i.Op1Kind))
                frames[Register.RSP] -= (long)i.GetImmediate(1);
            else if (i.Mnemonic == Mnemonic.Mov && i.Op0Kind == OpKind.Register && i.Op1Kind == OpKind.Register)
            {
                if (frames.TryGetValue(i.Op1Register, out long frame)) frames[i.Op0Register] = frame;
                else frames.Remove(i.Op0Register);
            }
            if (i.Mnemonic == Mnemonic.Mov && i.Op0Kind == OpKind.Register && i.IsIPRelativeMemoryOperand && i.MemorySize.GetSize() == 8)
            {
                cacheRegister = i.Op0Register;
                cache = i.IPRelativeMemoryAddress;
                tested = false;
            }
            else if (i.Mnemonic == Mnemonic.Test && i.Op0Kind == OpKind.Register && i.Op0Register == cacheRegister &&
                i.Op1Register == cacheRegister) tested = true;
            else if (i.Mnemonic == Mnemonic.Cmp && i.IsIPRelativeMemoryOperand && IsImmediate(i.Op1Kind) && i.GetImmediate(1) == 0)
            {
                tested = false;
                initFlag = i.MemorySize.GetSize() == 1 ? i.IPRelativeMemoryAddress : 0;
                if (i.MemorySize.GetSize() != 8) continue;
                cache = i.IPRelativeMemoryAddress;
                cacheRegister = Register.None;
                tested = true;
            }
            else if (i.RflagsModified != RflagsBits.None) tested = false;
        }
        if (cache == 0 || branch >= code.Count) return null;
        ulong ready = code[branch].NearBranchTarget;
        var values = new Dictionary<Register, ulong>();
        if (cacheRegister != Register.None) values[cacheRegister] = 0; // The cache miss branch tested this value.
        var bytes = new Dictionary<long, byte>();
        long? argument = null;
        for (int j = branch + 1; j + 1 < code.Count && code[j].IP < ready; j++)
        {
            var i = code[j];
            if (i.Mnemonic == Mnemonic.Call && IsRelativeBranch(i))
            {
                int storeIndex = j + 1;
                var copy = code[storeIndex];
                if (cacheRegister != Register.None && copy.Mnemonic == Mnemonic.Mov &&
                    copy.Op0Register == cacheRegister && copy.Op1Register == Register.RAX) storeIndex++;
                if (storeIndex >= code.Count) return null;
                var store = code[storeIndex];
                if (argument is not long a || store.Mnemonic != Mnemonic.Mov || !store.IsIPRelativeMemoryOperand ||
                    store.IPRelativeMemoryAddress != cache || store.Op1Register != Register.RAX || store.NextIP != ready)
                    return null;
                var import = DecodeArguments(bytes, a);
                if (import != null && HasStoreLastError(code, storeIndex + 1, cache))
                    import = import with { Flags = import.Flags | ImplementationMapAttributes.SupportsLastError };
                return import;
            }
            if (i.Mnemonic == Mnemonic.Lea && i.Op0Kind == OpKind.Register && i.IsIPRelativeMemoryOperand)
                values[i.Op0Register] = i.IPRelativeMemoryAddress;
            else if (i.Mnemonic == Mnemonic.Lea && i.Op0Register == Register.RCX && StackAddress(i, frames, out long address))
                argument = address;
            else if (i.Mnemonic == Mnemonic.Xor && i.Op0Kind == OpKind.Register && i.Op0Register == i.Op1Register)
                values[i.Op0Register.GetFullRegister()] = 0;
            else if (i.Mnemonic == Mnemonic.Mov && i.Op0Kind == OpKind.Memory && StackAddress(i, frames, out long destination))
            {
                ulong value;
                if (IsImmediate(i.Op1Kind)) value = i.GetImmediate(1);
                else if (i.Op1Kind != OpKind.Register || !values.TryGetValue(i.Op1Register.GetFullRegister(), out value)) return null;
                int size = i.MemorySize.GetSize();
                if (size is not (1 or 2 or 4 or 8)) return null;
                for (int k = 0; k < size; k++) bytes[destination + k] = (byte)(value >> (8 * k));
            }
            else return null;
        }
        return null;
    }

    private static bool StackAddress(Instruction i, Dictionary<Register, long> frames, out long address)
    {
        address = 0;
        if (i.MemoryIndex != Register.None || !frames.TryGetValue(i.MemoryBase, out long frame)) return false;
        address = frame + unchecked((long)i.MemoryDisplacement64);
        return true;
    }

    private Import? DecodeArguments(Dictionary<long, byte> stack, long address)
    {
        // Two StringViews (pointer and size_t each), then call convention, effective
        // character set, parameter stack size and no-mangle. Ignore C++ tail padding.
        Span<byte> args = stackalloc byte[45];
        for (int i = 0; i < args.Length; i++)
            if (!stack.TryGetValue(address + i, out args[i])) return null;
        string? library = ReadString(args[..16], wide: true);
        string? entry = ReadString(args.Slice(16, 16), wide: false);
        uint convention = BinaryPrimitives.ReadUInt32LittleEndian(args[32..]);
        uint charset = BinaryPrimitives.ReadUInt32LittleEndian(args[36..]);
        if (library == null || entry == null || convention > 4 || charset > 2 || args[44] > 1 ||
            BinaryPrimitives.ReadInt32LittleEndian(args[40..]) < 0) return null;
        var flags = convention switch
        {
            0 => ImplementationMapAttributes.CallConvWinapi,
            1 => ImplementationMapAttributes.CallConvCdecl,
            2 => ImplementationMapAttributes.CallConvStdcall,
            3 => ImplementationMapAttributes.CallConvThiscall,
            _ => ImplementationMapAttributes.CallConvFastcall
        };
        // Unity projects both original Auto and Unicode onto Unicode on this target.
        // BestFitMapping and ThrowOnUnmappableChar are absent from PInvokeArguments.
        flags |= charset switch { 0 => ImplementationMapAttributes.CharSetAnsi, 1 => ImplementationMapAttributes.CharSetUnicode, _ => 0 };
        if (args[44] != 0) flags |= ImplementationMapAttributes.NoMangle;
        return new(library, entry, flags);
    }

    private string? ReadString(ReadOnlySpan<byte> view, bool wide)
    {
        ulong pointer = BinaryPrimitives.ReadUInt64LittleEndian(view);
        ulong count = BinaryPrimitives.ReadUInt64LittleEndian(view[8..]);
        if (count is 0 or > 4096 || !Map(pointer, executable: false, out int offset, out int available)) return null;
        int width = wide ? 2 : 1;
        int bytes = (int)count * width;
        if (bytes + width > available || _image[offset + bytes] != 0 || (wide && _image[offset + bytes + 1] != 0))
            return null;
        try
        {
            var encoding = wide ? (Encoding)new UnicodeEncoding(false, false, true) : new UTF8Encoding(false, true);
            string value = encoding.GetString(_image, offset, bytes);
            return value.Any(char.IsControl) ? null : value;
        }
        catch (DecoderFallbackException) { return null; }
    }

    private bool HasStoreLastError(List<Instruction> instructions, int start, ulong cache)
    {
        bool calledImport = false, cachedInRax = true;
        for (int i = start; i < instructions.Count; i++)
        {
            var op = instructions[i];
            if (op.Mnemonic == Mnemonic.Call)
            {
                if ((op.IsIPRelativeMemoryOperand && op.IPRelativeMemoryAddress == cache) ||
                    (op.Op0Register == Register.RAX && cachedInRax)) calledImport = true;
                else if (calledImport && IsRelativeBranch(op) && IsStoreLastError(op.NearBranchTarget)) return true;
                cachedInRax = false;
            }
            else if (op.Op0Kind == OpKind.Register && op.Op0Register.GetFullRegister() == Register.RAX)
                cachedInRax = op.Mnemonic == Mnemonic.Mov && op.IsIPRelativeMemoryOperand && op.IPRelativeMemoryAddress == cache;
        }
        return false;
    }

    private bool IsStoreLastError(ulong address)
    {
        if (_lastErrorHelpers.TryGetValue(address, out bool cached)) return cached;
        var code = Instructions(address);
        if (code.Count > 0 && code[0].Mnemonic == Mnemonic.Jmp && IsRelativeBranch(code[0]))
            code = Instructions(code[0].NearBranchTarget);
        // LastError::StoreLastError captures the OS error before retrieving thread-local
        // storage. Require both imported APIs and the saved 32-bit value written to memory.
        Register saved = Register.None;
        bool readError = false, readTls = false, stored = false;
        foreach (var op in code)
        {
            if (!readError && op.Mnemonic == Mnemonic.Call)
            {
                if (ImportName(op) != "GetLastError") break;
                readError = true;
            }
            else if (readError && !readTls && op.Mnemonic == Mnemonic.Mov && op.Op1Register == Register.EAX)
                saved = op.Op0Register;
            else if (readError && saved != Register.None && op.Mnemonic == Mnemonic.Call && ImportName(op) == "TlsGetValue")
                readTls = true;
            else if (readTls && op.Mnemonic == Mnemonic.Mov && op.Op0Kind == OpKind.Memory && op.Op1Register == saved)
                stored = true;
        }
        _lastErrorHelpers[address] = stored;
        return stored;
    }

    private string? ImportName(Instruction call)
    {
        if (call.IsIPRelativeMemoryOperand) return _win32Imports.GetValueOrDefault(call.IPRelativeMemoryAddress);
        if (!IsRelativeBranch(call)) return null;
        var thunk = Instructions(call.NearBranchTarget);
        return thunk.Count > 0 && thunk[0].Mnemonic == Mnemonic.Jmp && thunk[0].IsIPRelativeMemoryOperand
            ? _win32Imports.GetValueOrDefault(thunk[0].IPRelativeMemoryAddress) : null;
    }

    private List<Instruction> Instructions(ulong rva)
    {
        var result = new List<Instruction>();
        if (!Map(rva, executable: true, out int offset, out int length)) return result;
        // Only inspect an initial bounded instruction sequence. Never read through a
        // terminating return/jump or a PE section boundary. Unrecognized shapes stay unset.
        var decoder = Iced.Intel.Decoder.Create(64, new ByteArrayCodeReader(_image, offset, Math.Min(length, 2048)), rva);
        while (result.Count < 256)
        {
            decoder.Decode(out var instruction);
            if (instruction.IsInvalid || instruction.Mnemonic == Mnemonic.Int3) break;
            result.Add(instruction);
            if (instruction.FlowControl is FlowControl.Return or FlowControl.UnconditionalBranch or FlowControl.IndirectBranch) break;
        }
        return result;
    }

    private bool Map(ulong rva, bool executable, out int offset, out int available)
    {
        offset = available = 0;
        foreach (var section in _sections)
        {
            if (((section.SectionCharacteristics & SectionCharacteristics.MemExecute) != 0) != executable) continue;
            int size = Math.Min(section.VirtualSize, section.SizeOfRawData);
            if (size <= 0 || rva < (ulong)section.VirtualAddress || rva - (ulong)section.VirtualAddress >= (ulong)size) continue;
            int displacement = (int)(rva - (ulong)section.VirtualAddress);
            long raw = (long)section.PointerToRawData + displacement;
            if (raw < 0 || raw >= _image.Length) return false;
            offset = (int)raw;
            available = Math.Min(_image.Length - offset, size - displacement);
            return true;
        }
        return false;
    }

    private static bool IsImmediate(OpKind kind) => kind >= OpKind.Immediate8 && kind <= OpKind.Immediate32to64;
    private static bool IsRelativeBranch(Instruction instruction) => instruction.Op0Kind == OpKind.NearBranch64;
}
