namespace Mirror.Cloud.Objects.EditorMappings;

/* Just enough x86-64 to read the code a compiler writes to fill in tables at startup.
 *
 * The decoder knows the length of any ordinary instruction (legacy, REX, 0F / 0F38 / 0F3A maps,
 * VEX and EVEX), so a function can be walked from its first byte to its last. The emulator then
 * follows the few things that code does: load addresses and constants into registers, copy
 * pointers out of tables, and store all of it into memory. Everything else only makes the
 * registers it touches unknown. */
internal struct X64Instruction
{
    public int Length;
    public int Map;              // 0 one-byte, 1 = 0F, 2 = 0F38, 3 = 0F3A
    public byte Opcode;
    public bool HasModRm;
    public int Mod, Reg, Rm;     // Reg and Rm include REX/VEX extension bits
    public bool HasSib;
    public int Base = -1, Index = -1, Scale = 1;
    public long Displacement;
    public bool RipRelative;
    public long Immediate;
    public int ImmediateSize;
    public bool RexW;
    public bool Operand16;       // 66 prefix
    public bool RepF3, RepF2;
    public bool Vex;
    public int VexL, VexVvvv;

    public X64Instruction() { }

    /* Memory operand present (ModRM with mod != 3) */
    public readonly bool HasMemory => HasModRm && Mod != 3;
}

internal static class X64
{
    public static bool Decode(PeImage image, ulong address, out X64Instruction instruction)
    {
        Span<byte> bytes = stackalloc byte[16];
        instruction = new X64Instruction();
        if (!image.TryRead(address, bytes)) return false;

        var at = 0;
        var rex = 0;

        /* Legacy prefixes */
        for (; at < 15; at++)
        {
            var prefix = bytes[at];
            if (prefix == 0x66) instruction.Operand16 = true;
            else if (prefix == 0xF3) instruction.RepF3 = true;
            else if (prefix == 0xF2) instruction.RepF2 = true;
            else if (prefix is 0xF0 or 0x2E or 0x36 or 0x3E or 0x26 or 0x64 or 0x65 or 0x67) { }
            else break;
        }

        if (bytes[at] is >= 0x40 and <= 0x4F)
        {
            rex = bytes[at];
            at++;
        }

        instruction.RexW = (rex & 8) != 0;
        var rexR = (rex & 4) != 0 ? 8 : 0;
        var rexX = (rex & 2) != 0 ? 8 : 0;
        var rexB = (rex & 1) != 0 ? 8 : 0;

        var opcode = bytes[at++];
        int map = 0;

        if (opcode is 0xC4 or 0xC5)
        {
            /* VEX: always valid in 64-bit mode */
            instruction.Vex = true;
            if (opcode == 0xC5)
            {
                var b1 = bytes[at++];
                rexR = (b1 & 0x80) == 0 ? 8 : 0;
                instruction.VexVvvv = (~b1 >> 3) & 15;
                instruction.VexL = (b1 >> 2) & 1;
                SetPp(ref instruction, b1 & 3);
                map = 1;
            }
            else
            {
                var b1 = bytes[at++];
                var b2 = bytes[at++];
                rexR = (b1 & 0x80) == 0 ? 8 : 0;
                rexX = (b1 & 0x40) == 0 ? 8 : 0;
                rexB = (b1 & 0x20) == 0 ? 8 : 0;
                map = b1 & 0x1F;
                instruction.RexW = (b2 & 0x80) != 0;
                instruction.VexVvvv = (~b2 >> 3) & 15;
                instruction.VexL = (b2 >> 2) & 1;
                SetPp(ref instruction, b2 & 3);
            }

            opcode = bytes[at++];
        }
        else if (opcode == 0x62)
        {
            /* EVEX */
            instruction.Vex = true;
            var p0 = bytes[at++];
            var p1 = bytes[at++];
            at++; // p2
            rexR = (p0 & 0x80) == 0 ? 8 : 0;
            rexX = (p0 & 0x40) == 0 ? 8 : 0;
            rexB = (p0 & 0x20) == 0 ? 8 : 0;
            map = p0 & 3;
            instruction.RexW = (p1 & 0x80) != 0;
            SetPp(ref instruction, p1 & 3);
            opcode = bytes[at++];
        }
        else if (opcode == 0x0F)
        {
            map = 1;
            opcode = bytes[at++];
            if (opcode == 0x38) { map = 2; opcode = bytes[at++]; }
            else if (opcode == 0x3A) { map = 3; opcode = bytes[at++]; }
        }

        instruction.Map = map;
        instruction.Opcode = opcode;

        var hasModRm = HasModRm(map, opcode);
        instruction.HasModRm = hasModRm;

        if (hasModRm)
        {
            if (at >= 15) return false;
            var modrm = bytes[at++];
            instruction.Mod = modrm >> 6;
            instruction.Reg = ((modrm >> 3) & 7) | rexR;
            var rm = modrm & 7;

            if (instruction.Mod != 3 && rm == 4)
            {
                instruction.HasSib = true;
                var sib = bytes[at++];
                instruction.Scale = 1 << (sib >> 6);
                var index = ((sib >> 3) & 7) | rexX;
                instruction.Index = index == 4 ? -1 : index;
                var @base = sib & 7;
                if (@base == 5 && instruction.Mod == 0)
                {
                    instruction.Base = -1;
                    instruction.Displacement = BitConverter.ToInt32(bytes.Slice(at, 4));
                    at += 4;
                }
                else
                {
                    instruction.Base = @base | rexB;
                }

                instruction.Rm = 4 | rexB;
            }
            else if (instruction.Mod == 0 && rm == 5)
            {
                instruction.RipRelative = true;
                instruction.Displacement = BitConverter.ToInt32(bytes.Slice(at, 4));
                instruction.Rm = 5;
                at += 4;
            }
            else
            {
                instruction.Rm = rm | rexB;
                if (instruction.Mod != 3) instruction.Base = rm | rexB;
            }

            if (instruction.Mod == 1)
            {
                instruction.Displacement = (sbyte) bytes[at];
                at += 1;
            }
            else if (instruction.Mod == 2)
            {
                instruction.Displacement = BitConverter.ToInt32(bytes.Slice(at, 4));
                at += 4;
            }
        }
        else
        {
            instruction.Rm = (opcode & 7) | rexB;
        }

        var immediate = ImmediateSize(map, opcode, instruction, instruction.Reg & 7);
        if (immediate > 0)
        {
            if (at + immediate > 16) return false;
            instruction.ImmediateSize = immediate;
            instruction.Immediate = immediate switch
            {
                1 => (sbyte) bytes[at],
                2 => BitConverter.ToInt16(bytes.Slice(at, 2)),
                4 => BitConverter.ToInt32(bytes.Slice(at, 4)),
                8 => BitConverter.ToInt64(bytes.Slice(at, 8)),
                3 => BitConverter.ToUInt16(bytes.Slice(at, 2)) | ((long) bytes[at + 2] << 16),
                _ => 0
            };
            at += immediate;
        }

        instruction.Length = at;
        return at <= 15;
    }

    private static void SetPp(ref X64Instruction instruction, int pp)
    {
        if (pp == 1) instruction.Operand16 = true;
        else if (pp == 2) instruction.RepF3 = true;
        else if (pp == 3) instruction.RepF2 = true;
    }

    private static bool HasModRm(int map, byte opcode)
    {
        if (map == 2 || map == 3) return true;
        if (map == 1)
        {
            return !(opcode is 0x05 or 0x06 or 0x07 or 0x08 or 0x09 or 0x0B or 0x0E or 0x30 or 0x31 or 0x32 or 0x33 or 0x34 or 0x35 or 0x37 or 0x77
                     or (>= 0x80 and <= 0x8F) or 0xA0 or 0xA1 or 0xA2 or 0xA8 or 0xA9 or 0xAA or (>= 0xC8 and <= 0xCF));
        }

        return opcode switch
        {
            <= 0x3F => (opcode & 7) < 4 && opcode is not (0x26 or 0x2E or 0x36 or 0x3E),
            0x62 or 0x63 or 0x69 or 0x6B => true,
            >= 0x80 and <= 0x8F => true,
            0xC0 or 0xC1 or 0xC6 or 0xC7 => true,
            >= 0xD0 and <= 0xD3 => true,
            >= 0xD8 and <= 0xDF => true,
            0xF6 or 0xF7 or 0xFE or 0xFF => true,
            _ => false
        };
    }

    private static int ImmediateSize(int map, byte opcode, in X64Instruction instruction, int regField)
    {
        var operand32 = instruction.Operand16 ? 2 : 4;

        if (map == 3) return 1;
        if (map == 2) return 0;
        if (map == 1)
        {
            return opcode switch
            {
                >= 0x80 and <= 0x8F => 4,
                0x70 or 0x71 or 0x72 or 0x73 or 0xA4 or 0xAC or 0xBA or 0xC2 or 0xC4 or 0xC5 or 0xC6 => 1,
                _ => 0
            };
        }

        return opcode switch
        {
            <= 0x3F when (opcode & 7) == 4 => 1,
            <= 0x3F when (opcode & 7) == 5 => operand32,
            0x68 or 0x69 => operand32,
            0x6A or 0x6B => 1,
            >= 0x70 and <= 0x7F => 1,
            0x80 or 0x82 or 0x83 => 1,
            0x81 => operand32,
            >= 0xA0 and <= 0xA3 => 8,
            0xA8 => 1,
            0xA9 => operand32,
            >= 0xB0 and <= 0xB7 => 1,
            >= 0xB8 and <= 0xBF => instruction.RexW ? 8 : operand32,
            0xC0 or 0xC1 or 0xC6 => 1,
            0xC7 => operand32,
            0xC2 or 0xCA => 2,
            0xC8 => 3,
            0xCD => 1,
            >= 0xE0 and <= 0xE7 => 1,
            0xE8 or 0xE9 => 4,
            0xEB => 1,
            0xF6 => regField < 2 ? 1 : 0,
            0xF7 => regField < 2 ? operand32 : 0,
            _ => 0
        };
    }
}

/* Runs straight-line startup code and keeps what it writes.
 *
 * Registers hold a value when the code put a known one there and nothing since has made it
 * unknown. Branches are not followed: initializers that build constant tables are a single run of
 * loads and stores, and a store whose value is unknown is simply not made. */
internal sealed class X64Emulator(PeImage image)
{
    private readonly ulong?[] registers = new ulong?[16];
    private readonly byte[]?[] vectors = new byte[]?[32];

    /* The function's own stack, so values it spills and reloads keep their value */
    private const ulong StackTop = 0x00007FF000000000UL;
    private readonly Dictionary<ulong, byte> stack = new();

    private static bool OnStack(ulong address) => address >= StackTop - 0x100000 && address < StackTop + 0x10000;

    public int Instructions { get; private set; }
    public int Stores { get; private set; }

    public void Run(ulong start, ulong end)
    {
        Array.Clear(registers);
        Array.Clear(vectors);
        stack.Clear();
        registers[4] = StackTop;

        for (var address = start; address < end;)
        {
            if (!X64.Decode(image, address, out var instruction) || instruction.Length == 0) return;
            var next = address + (ulong) instruction.Length;
            Instructions++;

            /* An unconditional jump forward skips the other side of an if/else: running both one
             * after the other would leave the registers as the second side set them */
            if (instruction.Map == 0 && instruction.Opcode is 0xEB or 0xE9)
            {
                var target = next + (ulong) instruction.Immediate;
                address = target > address && target < end ? target : next;
                continue;
            }

            Step(instruction, next);
            address = next;
        }
    }

    private ulong? Address(in X64Instruction instruction, ulong next)
    {
        if (instruction.RipRelative) return next + (ulong) instruction.Displacement;
        if (!instruction.HasMemory) return null;

        ulong value = (ulong) instruction.Displacement;
        if (instruction.Base >= 0)
        {
            if (registers[instruction.Base] is not { } @base) return null;
            value += @base;
        }

        if (instruction.Index >= 0)
        {
            if (registers[instruction.Index] is not { } index) return null;
            value += index * (ulong) instruction.Scale;
        }

        return value;
    }

    private void Store(ulong? address, ulong? value, int size)
    {
        if (address is not { } at) return;

        if (OnStack(at))
        {
            for (var index = 0; index < size; index++)
            {
                if (value is { } spilled) stack[at + (ulong) index] = (byte) (spilled >> (8 * index));
                else stack.Remove(at + (ulong) index);
            }

            return;
        }

        if (value is not { } known) return;

        Span<byte> bytes = stackalloc byte[8];
        BitConverter.TryWriteBytes(bytes, known);
        image.Write(at, bytes[..size]);
        Stores++;
    }

    private ulong? Load(ulong? address, int size)
    {
        if (address is not { } at) return null;

        /* An import slot holds the imported function once the loader has run; here it stands for
         * the import itself, so a record copied from it can still be resolved by name */
        if (size == 8 && image.Imports.ContainsKey(at)) return ReflectionReader.ImportTokenBase + (at - image.ImageBase);

        if (OnStack(at))
        {
            ulong value = 0;
            for (var index = 0; index < size; index++)
            {
                if (!stack.TryGetValue(at + (ulong) index, out var one)) return null;
                value |= (ulong) one << (8 * index);
            }

            return value;
        }

        Span<byte> bytes = stackalloc byte[8];
        bytes.Clear();
        return image.TryRead(at, bytes[..size]) ? BitConverter.ToUInt64(bytes) : null;
    }

    private void SetRegister(int register, ulong? value, int size)
    {
        registers[register] = value is { } known ? size switch
        {
            4 => known & 0xFFFFFFFF,
            _ => known
        } : null;
    }

    private void Step(in X64Instruction ins, ulong next)
    {
        var size = ins.RexW ? 8 : ins.Operand16 ? 2 : 4;

        if (ins.Map == 0)
        {
            switch (ins.Opcode)
            {
                case 0x8D: // lea r, m
                    registers[ins.Reg] = Address(ins, next);
                    return;
                case 0x89: // mov r/m, r
                    if (ins.Mod == 3) SetRegister(ins.Rm, registers[ins.Reg], size);
                    else Store(Address(ins, next), registers[ins.Reg], size);
                    return;
                case 0x88: // mov r/m8, r8
                    if (ins.Mod == 3) registers[ins.Rm] = null;
                    else Store(Address(ins, next), registers[ins.Reg], 1);
                    return;
                case 0x8B: // mov r, r/m
                    SetRegister(ins.Reg, ins.Mod == 3 ? registers[ins.Rm] : Load(Address(ins, next), size), size);
                    return;
                case 0xC7: // mov r/m, imm
                    var value = ins.RexW ? (ulong) ins.Immediate : size == 2 ? (ulong) (ushort) ins.Immediate : (uint) ins.Immediate;
                    if (ins.Mod == 3) SetRegister(ins.Rm, value, size);
                    else Store(Address(ins, next), value, size);
                    return;
                case 0xC6: // mov r/m8, imm8
                    if (ins.Mod == 3) registers[ins.Rm] = null;
                    else Store(Address(ins, next), (byte) ins.Immediate, 1);
                    return;
                case >= 0xB8 and <= 0xBF: // mov r, imm
                    SetRegister(ins.Rm, ins.RexW ? (ulong) ins.Immediate : (uint) ins.Immediate, ins.RexW ? 8 : 4);
                    return;
                case 0x31 or 0x33 when ins.Mod == 3 && ins.Reg == ins.Rm: // xor r, r
                    registers[ins.Reg] = 0;
                    return;
                case 0x83 or 0x81 when ins.Mod == 3: // add/or/and/sub r, imm
                {
                    var current = registers[ins.Rm];
                    var operand = (ulong) ins.Immediate;
                    registers[ins.Rm] = current is not { } c ? null : (ins.Reg & 7) switch
                    {
                        0 => c + operand,
                        1 => c | operand,
                        4 => c & operand,
                        5 => c - operand,
                        6 => c ^ operand,
                        _ => null
                    };
                    if (registers[ins.Rm] is { } result && !ins.RexW) registers[ins.Rm] = result & 0xFFFFFFFF;
                    return;
                }
                case >= 0x50 and <= 0x57: // push r
                    registers[4] = registers[4] - 8;
                    Store(registers[4], registers[ins.Rm], 8);
                    return;
                case >= 0x58 and <= 0x5F: // pop r
                    registers[ins.Rm] = Load(registers[4], 8);
                    registers[4] = registers[4] + 8;
                    return;
                case 0xE8: // call: the callee may change any volatile register
                    foreach (var volatileRegister in new[] { 0, 1, 2, 8, 9, 10, 11 }) registers[volatileRegister] = null;
                    for (var vector = 0; vector < 6; vector++) vectors[vector] = null;
                    return;
                case 0xFF when (ins.Reg & 7) is 2 or 3:
                    foreach (var volatileRegister in new[] { 0, 1, 2, 8, 9, 10, 11 }) registers[volatileRegister] = null;
                    for (var vector = 0; vector < 6; vector++) vectors[vector] = null;
                    return;
            }
        }
        else if (ins.Map == 1)
        {
            switch (ins.Opcode)
            {
                /* movups / movupd / movss / movsd / movaps / movdqa / movdqu: loads and stores of a vector register */
                case 0x10 or 0x28 or 0x6F:
                    vectors[ins.Reg] = ins.Mod == 3 ? vectors[ins.Rm] : LoadVector(Address(ins, next), VectorSize(ins));
                    return;
                case 0x11 or 0x29 or 0x7F:
                    if (ins.Mod == 3) vectors[ins.Rm] = vectors[ins.Reg];
                    else StoreVector(Address(ins, next), vectors[ins.Reg], VectorSize(ins));
                    return;
                case 0xD6 when ins.Operand16: // movq m64, xmm
                    StoreVector(Address(ins, next), vectors[ins.Reg], 8);
                    return;
                case 0x57 or 0xEF when ins.Mod == 3 && (ins.Vex ? ins.VexVvvv == ins.Rm : ins.Reg == ins.Rm): // xorps / pxor x, x
                    vectors[ins.Reg] = new byte[32];
                    return;
                case 0x6E when ins.Operand16: // movd/movq xmm, r/m
                {
                    var value = ins.Mod == 3 ? registers[ins.Rm] : Load(Address(ins, next), ins.RexW ? 8 : 4);
                    vectors[ins.Reg] = value is { } v ? BitConverter.GetBytes(v).Concat(new byte[24]).ToArray() : null;
                    return;
                }
                case 0xB6 or 0xB7 or 0xBE or 0xBF: // movzx / movsx
                    registers[ins.Reg] = null;
                    return;
            }
        }

        /* Anything else: the destination register, when there is one, is no longer known */
        if (ins.HasModRm && ins.Mod == 3 && ins.Map == 0) registers[ins.Reg] = null;
        if (ins.HasModRm && ins.Map == 0 && ins.Mod == 3) registers[ins.Rm] = null;
        if (ins.HasModRm && ins.Map == 0 && ins.Mod != 3 && ins.Opcode is 0x03 or 0x0B or 0x13 or 0x1B or 0x23 or 0x2B or 0x33 or 0x63 or 0x69 or 0x6B)
            registers[ins.Reg] = null;
        if (ins.Map is 1 or 2 or 3 && ins.HasModRm) vectors[ins.Reg] = null;
    }

    private static int VectorSize(in X64Instruction instruction)
    {
        if (instruction.Map == 1 && instruction.Opcode is 0x10 or 0x11)
        {
            if (instruction.RepF3) return 4;
            if (instruction.RepF2) return 8;
        }

        return instruction.Vex && instruction.VexL == 1 ? 32 : 16;
    }

    private byte[]? LoadVector(ulong? address, int size)
    {
        if (address is not { } at) return null;

        var bytes = new byte[32];
        if (OnStack(at))
        {
            for (var index = 0; index < size; index++)
            {
                if (!stack.TryGetValue(at + (ulong) index, out bytes[index])) return null;
            }

            return bytes;
        }

        return image.TryRead(at, bytes.AsSpan(0, size)) ? bytes : null;
    }

    private void StoreVector(ulong? address, byte[]? value, int size)
    {
        if (address is not { } at) return;

        if (OnStack(at))
        {
            for (var index = 0; index < size; index++)
            {
                if (value is not null) stack[at + (ulong) index] = value[index];
                else stack.Remove(at + (ulong) index);
            }

            return;
        }

        if (value is null) return;

        image.Write(at, value.AsSpan(0, size));
        Stores++;
    }
}
