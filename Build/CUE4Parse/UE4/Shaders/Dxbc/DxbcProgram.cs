// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Collections.Generic;

namespace CUE4Parse.UE4.Shaders.Dxbc;

public enum DxbcOperandType
{
    Temp = 0,
    Input = 1,
    Output = 2,
    IndexableTemp = 3,
    Immediate32 = 4,
    Immediate64 = 5,
    Sampler = 6,
    Resource = 7,
    ConstantBuffer = 8,
    ImmediateConstantBuffer = 9,
    Label = 10,
    InputPrimitiveId = 11,
    OutputDepth = 12,
    Null = 13,
    OutputCoverageMask = 15,
    UnorderedAccessView = 30,
    InputCoverageMask = 35,
    OutputDepthGreaterEqual = 38,
    OutputDepthLessEqual = 39,
    OutputStencilRef = 41,
    InnerCoverage = 42
}

public sealed class DxbcIndex
{
    public long Immediate;
    public DxbcOperand? Relative;
}

public sealed class DxbcOperand
{
    public DxbcOperandType Type;
    public int ComponentCount;
    public int SelectionMode = -1;
    public int Mask = 0xF;
    public int[] Swizzle = [0, 1, 2, 3];
    public DxbcIndex[] Indices = [];
    public bool Negate;
    public bool Absolute;
    public uint[] Immediates = [];

    public long Index(int i) => i < Indices.Length ? Indices[i].Immediate : -1;
    public bool IsRelative(int i) => i < Indices.Length && Indices[i].Relative != null;

    public int Select(int component) => ComponentCount == 1 ? 0 : SelectionMode == 0 ? component : Swizzle[component];
}

public sealed class DxbcInstruction
{
    public int Opcode;
    public uint Token;
    public bool Saturate;
    public bool TestNonZero;
    public int ResourceDimension;
    public int ResourceStride;
    public int[] ResourceReturnTypes = [];
    public int[] TexelOffset = [0, 0, 0];
    public List<DxbcOperand> Operands = [];

    public string Name => DxbcOpcodes.Name(Opcode);
}

public sealed class DxbcProgram
{
    public readonly List<DxbcInstruction> Instructions = [];
    public readonly Dictionary<int, int> ConstantBufferSizes = new();
    public readonly Dictionary<int, int> ResourceDimensions = new();
    public readonly Dictionary<int, int> ResourceStrides = new();
    public readonly Dictionary<int, (int Interpolation, int Mask)> InputDeclarations = new();
    public readonly Dictionary<int, int> IndexableTempSizes = new();
    public uint[] ImmediateConstantBuffer = [];
    public int TempCount;

    public static DxbcProgram Decode(uint[] program)
    {
        var result = new DxbcProgram();
        if (program.Length < 2) return result;

        var pos = 2;
        var length = Math.Min((int) program[1], program.Length);
        while (pos < length)
        {
            var token = program[pos];
            var opcode = (int) (token & 0x7FF);

            if (opcode == DxbcOpcodes.CustomData)
            {
                if (pos + 1 >= length) break;
                var customClass = (int) (token >> 11);
                var customLength = (int) program[pos + 1];
                if (customLength < 2) break;
                if (customClass == 3)
                {
                    var count = customLength - 2;
                    result.ImmediateConstantBuffer = new uint[count];
                    Array.Copy(program, pos + 2, result.ImmediateConstantBuffer, 0, Math.Min(count, length - pos - 2));
                }
                pos += customLength;
                continue;
            }

            var instructionLength = (int) ((token >> 24) & 0x7F);
            if (instructionLength == 0 || pos + instructionLength > length) break;
            var end = pos + instructionLength;

            var instruction = new DxbcInstruction
            {
                Opcode = opcode,
                Token = token,
                Saturate = (token & (1u << 13)) != 0,
                TestNonZero = (token & (1u << 18)) != 0
            };

            var p = pos + 1;
            var extended = (token & 0x80000000u) != 0;
            while (extended && p < end)
            {
                var ext = program[p++];
                switch (ext & 0x3F)
                {
                    case 1:
                        instruction.TexelOffset =
                        [
                            SignExtend4((int) ((ext >> 9) & 0xF)),
                            SignExtend4((int) ((ext >> 13) & 0xF)),
                            SignExtend4((int) ((ext >> 17) & 0xF))
                        ];
                        break;
                    case 2:
                        instruction.ResourceDimension = (int) ((ext >> 6) & 0x1F);
                        instruction.ResourceStride = (int) ((ext >> 11) & 0xFFF);
                        break;
                    case 3:
                        instruction.ResourceReturnTypes = [(int) ((ext >> 6) & 0xF), (int) ((ext >> 10) & 0xF), (int) ((ext >> 14) & 0xF), (int) ((ext >> 18) & 0xF)];
                        break;
                }
                extended = (ext & 0x80000000u) != 0;
            }

            if (DxbcOpcodes.IsDeclaration(opcode))
            {
                result.HandleDeclaration(program, token, opcode, p, end);
                pos = end;
                continue;
            }

            var malformed = false;
            while (p < end)
            {
                var operand = ParseOperand(program, ref p, end);
                if (operand == null)
                {
                    malformed = true;
                    break;
                }
                instruction.Operands.Add(operand);
            }

            if (!malformed) result.Instructions.Add(instruction);
            pos = end;
        }

        return result;
    }

    private static int SignExtend4(int v) => (v & 0x8) != 0 ? v | ~0xF : v;

    private void HandleDeclaration(uint[] program, uint token, int opcode, int p, int end)
    {
        switch (opcode)
        {
            case DxbcOpcodes.DclConstantBuffer:
            {
                var operand = ParseOperand(program, ref p, end);
                if (operand is { Type: DxbcOperandType.ConstantBuffer } && operand.Indices.Length >= 2)
                    ConstantBufferSizes[(int) operand.Indices[0].Immediate] = (int) operand.Indices[1].Immediate;
                break;
            }
            case DxbcOpcodes.DclResource:
            {
                var operand = ParseOperand(program, ref p, end);
                if (operand is { Type: DxbcOperandType.Resource } && operand.Indices.Length >= 1)
                    ResourceDimensions[(int) operand.Indices[0].Immediate] = (int) ((token >> 11) & 0x1F);
                break;
            }
            case DxbcOpcodes.DclResourceStructured:
            {
                var operand = ParseOperand(program, ref p, end);
                if (operand is { Type: DxbcOperandType.Resource } && operand.Indices.Length >= 1 && p < end)
                {
                    ResourceDimensions[(int) operand.Indices[0].Immediate] = 12;
                    ResourceStrides[(int) operand.Indices[0].Immediate] = (int) program[p];
                }
                break;
            }
            case DxbcOpcodes.DclResourceRaw:
            {
                var operand = ParseOperand(program, ref p, end);
                if (operand is { Type: DxbcOperandType.Resource } && operand.Indices.Length >= 1)
                    ResourceDimensions[(int) operand.Indices[0].Immediate] = 11;
                break;
            }
            case DxbcOpcodes.DclInputPs:
            case DxbcOpcodes.DclInputPsSiv:
            case DxbcOpcodes.DclInputPsSgv:
            {
                var operand = ParseOperand(program, ref p, end);
                if (operand is { Type: DxbcOperandType.Input } && operand.Indices.Length >= 1)
                {
                    var reg = (int) operand.Indices[0].Immediate;
                    var interpolation = (int) ((token >> 11) & 0xF);
                    InputDeclarations[reg] = InputDeclarations.TryGetValue(reg, out var existing)
                        ? (existing.Interpolation, existing.Mask | operand.Mask)
                        : (interpolation, operand.Mask);
                }
                break;
            }
            case DxbcOpcodes.DclTemps:
                if (p < end) TempCount = (int) program[p];
                break;
            case DxbcOpcodes.DclIndexableTemp:
                if (p + 1 < end) IndexableTempSizes[(int) program[p]] = (int) program[p + 1];
                break;
        }
    }

    public static DxbcOperand? ParseOperand(uint[] program, ref int pos, int end)
    {
        if (pos >= end) return null;
        var token = program[pos++];

        var operand = new DxbcOperand();
        var componentField = (int) (token & 3);
        operand.ComponentCount = componentField switch { 0 => 0, 1 => 1, 2 => 4, _ => -1 };
        if (operand.ComponentCount < 0) return null;

        if (operand.ComponentCount == 4)
        {
            operand.SelectionMode = (int) ((token >> 2) & 3);
            switch (operand.SelectionMode)
            {
                case 0:
                    operand.Mask = (int) ((token >> 4) & 0xF);
                    break;
                case 1:
                    operand.Swizzle = [(int) ((token >> 4) & 3), (int) ((token >> 6) & 3), (int) ((token >> 8) & 3), (int) ((token >> 10) & 3)];
                    break;
                case 2:
                {
                    var c = (int) ((token >> 4) & 3);
                    operand.Swizzle = [c, c, c, c];
                    operand.Mask = 1 << c;
                    break;
                }
            }
        }
        else if (operand.ComponentCount == 1)
        {
            operand.Swizzle = [0, 0, 0, 0];
            operand.Mask = 1;
        }

        operand.Type = (DxbcOperandType) ((token >> 12) & 0xFF);
        var dimension = (int) ((token >> 20) & 3);

        var extended = (token & 0x80000000u) != 0;
        while (extended)
        {
            if (pos >= end) return null;
            var ext = program[pos++];
            if ((ext & 0x3F) == 1)
            {
                var modifier = (int) ((ext >> 6) & 0xFF);
                operand.Negate = modifier is 1 or 3;
                operand.Absolute = modifier is 2 or 3;
            }
            extended = (ext & 0x80000000u) != 0;
        }

        if (operand.Type == DxbcOperandType.Immediate32)
        {
            var count = operand.ComponentCount == 4 ? 4 : 1;
            if (pos + count > end) return null;
            operand.Immediates = new uint[count];
            for (var i = 0; i < count; i++) operand.Immediates[i] = program[pos + i];
            pos += count;
            return operand;
        }

        if (operand.Type == DxbcOperandType.Immediate64)
        {
            var count = operand.ComponentCount == 4 ? 2 : 1;
            if (pos + count * 2 > end) return null;
            operand.Immediates = new uint[count * 2];
            for (var i = 0; i < count * 2; i++) operand.Immediates[i] = program[pos + i];
            pos += count * 2;
            return operand;
        }

        operand.Indices = new DxbcIndex[dimension];
        for (var i = 0; i < dimension; i++)
        {
            var representation = (int) ((token >> (22 + 3 * i)) & 7);
            var index = new DxbcIndex();
            switch (representation)
            {
                case 0:
                    if (pos >= end) return null;
                    index.Immediate = program[pos++];
                    break;
                case 1:
                    if (pos + 2 > end) return null;
                    index.Immediate = (long) program[pos] | ((long) program[pos + 1] << 32);
                    pos += 2;
                    break;
                case 2:
                    index.Relative = ParseOperand(program, ref pos, end);
                    if (index.Relative == null) return null;
                    break;
                case 3:
                    if (pos >= end) return null;
                    index.Immediate = program[pos++];
                    index.Relative = ParseOperand(program, ref pos, end);
                    if (index.Relative == null) return null;
                    break;
                case 4:
                    if (pos + 2 > end) return null;
                    index.Immediate = (long) program[pos] | ((long) program[pos + 1] << 32);
                    pos += 2;
                    index.Relative = ParseOperand(program, ref pos, end);
                    if (index.Relative == null) return null;
                    break;
                default:
                    return null;
            }
            operand.Indices[i] = index;
        }

        return operand;
    }
}

public static class DxbcOpcodes
{
    public const int Add = 0, And = 1, Break = 2, BreakC = 3, Call = 4, CallC = 5, Case = 6, Continue = 7, ContinueC = 8;
    public const int DerivRtx = 11, DerivRty = 12, Discard = 13, Div = 14, Dp2 = 15, Dp3 = 16, Dp4 = 17, Else = 18;
    public const int EndIf = 21, EndLoop = 22, EndSwitch = 23, Eq = 24, Exp = 25, Frc = 26, Ftoi = 27, Ftou = 28, Ge = 29;
    public const int IAdd = 30, If = 31, IEq = 32, IGe = 33, ILt = 34, IMad = 35, IMax = 36, IMin = 37, IMul = 38, INe = 39;
    public const int INeg = 40, IShl = 41, IShr = 42, Itof = 43, Ld = 45, LdMs = 46, Log = 47, Loop = 48, Lt = 49, Mad = 50;
    public const int Min = 51, Max = 52, CustomData = 53, Mov = 54, Movc = 55, Mul = 56, Ne = 57, Nop = 58, Not = 59, Or = 60;
    public const int ResInfo = 61, Ret = 62, RetC = 63, RoundNe = 64, RoundNi = 65, RoundPi = 66, RoundZ = 67, Rsq = 68;
    public const int Sample = 69, SampleC = 70, SampleCLz = 71, SampleL = 72, SampleD = 73, SampleB = 74, Sqrt = 75;
    public const int Switch = 76, SinCos = 77, UDiv = 78, ULt = 79, UGe = 80, UMul = 81, UMad = 82, UMax = 83, UMin = 84;
    public const int UShr = 85, Utof = 86, Xor = 87;
    public const int DclResource = 88, DclConstantBuffer = 89, DclSampler = 90, DclInputPs = 98, DclInputPsSgv = 99, DclInputPsSiv = 100;
    public const int DclTemps = 104, DclIndexableTemp = 105, DclGlobalFlags = 106;
    public const int Lod = 108, Gather4 = 109, SamplePos = 110, SampleInfo = 111;
    public const int BufInfo = 121, DerivRtxCoarse = 122, DerivRtxFine = 123, DerivRtyCoarse = 124, DerivRtyFine = 125;
    public const int Gather4C = 126, Gather4Po = 127, Gather4PoC = 128, Rcp = 129, F32ToF16 = 130, F16ToF32 = 131;
    public const int CountBits = 134, FirstBitHi = 135, FirstBitLo = 136, FirstBitShi = 137, UBfe = 138, IBfe = 139, Bfi = 140, BfRev = 141;
    public const int DclResourceRaw = 161, DclResourceStructured = 162, LdUavTyped = 163, LdRaw = 165, LdStructured = 167;
    public const int EvalSnapped = 204, EvalSampleIndex = 205, EvalCentroid = 206;

    public static bool IsDeclaration(int opcode) =>
        opcode is >= 88 and <= 106 or >= 113 and <= 116 or >= 143 and <= 162 or 207;

    public static string Name(int opcode) => opcode switch
    {
        Add => "add", And => "and", Break => "break", BreakC => "breakc", Case => "case", Continue => "continue", ContinueC => "continuec",
        DerivRtx => "deriv_rtx", DerivRty => "deriv_rty", Discard => "discard", Div => "div", Dp2 => "dp2", Dp3 => "dp3", Dp4 => "dp4",
        Else => "else", EndIf => "endif", EndLoop => "endloop", EndSwitch => "endswitch", Eq => "eq", Exp => "exp", Frc => "frc",
        Ftoi => "ftoi", Ftou => "ftou", Ge => "ge", IAdd => "iadd", If => "if", IEq => "ieq", IGe => "ige", ILt => "ilt", IMad => "imad",
        IMax => "imax", IMin => "imin", IMul => "imul", INe => "ine", INeg => "ineg", IShl => "ishl", IShr => "ishr", Itof => "itof",
        Ld => "ld", LdMs => "ld_ms", Log => "log", Loop => "loop", Lt => "lt", Mad => "mad", Min => "min", Max => "max", Mov => "mov",
        Movc => "movc", Mul => "mul", Ne => "ne", Nop => "nop", Not => "not", Or => "or", ResInfo => "resinfo", Ret => "ret", RetC => "retc",
        RoundNe => "round_ne", RoundNi => "round_ni", RoundPi => "round_pi", RoundZ => "round_z", Rsq => "rsq", Sample => "sample",
        SampleC => "sample_c", SampleCLz => "sample_c_lz", SampleL => "sample_l", SampleD => "sample_d", SampleB => "sample_b",
        Sqrt => "sqrt", Switch => "switch", SinCos => "sincos", UDiv => "udiv", ULt => "ult", UGe => "uge", UMul => "umul", UMad => "umad",
        UMax => "umax", UMin => "umin", UShr => "ushr", Utof => "utof", Xor => "xor", Lod => "lod", Gather4 => "gather4",
        BufInfo => "bufinfo", DerivRtxCoarse => "deriv_rtx_coarse", DerivRtxFine => "deriv_rtx_fine", DerivRtyCoarse => "deriv_rty_coarse",
        DerivRtyFine => "deriv_rty_fine", Gather4C => "gather4_c", Gather4Po => "gather4_po", Gather4PoC => "gather4_po_c", Rcp => "rcp",
        F32ToF16 => "f32tof16", F16ToF32 => "f16tof32", CountBits => "countbits", FirstBitHi => "firstbit_hi", FirstBitLo => "firstbit_lo",
        FirstBitShi => "firstbit_shi", UBfe => "ubfe", IBfe => "ibfe", Bfi => "bfi", BfRev => "bfrev", LdRaw => "ld_raw",
        LdStructured => "ld_structured", LdUavTyped => "ld_uav_typed", EvalSnapped => "eval_snapped", EvalSampleIndex => "eval_sample_index",
        EvalCentroid => "eval_centroid",
        _ => $"op{opcode}"
    };
}
