// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Collections.Generic;
using System.Linq;

namespace CUE4Parse.UE4.Shaders.Dxbc;

public interface IDxbcBinder
{
    Sx? BindConstantBuffer(SxFactory f, int slot, int row, int component);
    Sx? BindInput(SxFactory f, int register, int component);
    Sx? BindStructuredLoad(SxFactory f, int resource, Sx index, int byteOffset, int component);
    Sx? BindSample(SxFactory f, Sx sample);
    string? ResourceLabel(int resource);
}

public sealed class DxbcExecutionResult
{
    public readonly Dictionary<(int Register, int Component), Sx> Outputs = new();
    public readonly List<Sx> DiscardConditions = [];
    public Sx? Depth;
    public readonly List<string> Warnings = [];
    public readonly List<DxbcLoopInfo> Loops = [];

    public Sx? Output(int register, int component) => Outputs.TryGetValue((register, component), out var v) ? v : null;
}

public sealed class DxbcLoopInfo
{
    public int Id;
    public int BodyStart;
    public int BodyEnd;
    public readonly List<(int Register, int Component)> LiveIns = [];
    public readonly List<(DxbcOperandType Type, int Register, int Component)> Writes = [];
}

public sealed class DxbcSymbolicExecutor
{
    public const string LoopOp = "loop";
    private readonly List<DxbcLoopInfo> _loops = [];

    private const int MaxLoopIterations = 256;

    private readonly DxbcShader _shader;
    private readonly DxbcProgram _program;
    private readonly IDxbcBinder _binder;
    private readonly Dictionary<int, DxbcSignatureElement> _inputByRegister = new();
    public readonly SxFactory F;

    private sealed class State
    {
        public Dictionary<(int, int), Sx> Temps = new();
        public Dictionary<(int, int, int), Sx> Indexable = new();
        public Dictionary<(int, int), Sx> Outputs = new();
        public Sx? Depth;
        public bool Returned;
        public bool Broken;
        public bool Continued;

        public State Clone() => new()
        {
            Temps = new Dictionary<(int, int), Sx>(Temps),
            Indexable = new Dictionary<(int, int, int), Sx>(Indexable),
            Outputs = new Dictionary<(int, int), Sx>(Outputs),
            Depth = Depth,
            Returned = Returned,
            Broken = Broken,
            Continued = Continued
        };
    }

    private readonly List<(Sx Guard, Dictionary<(int, int), Sx> Outputs, Sx? Depth)> _earlyReturns = [];
    private readonly List<Sx> _discards = [];
    private readonly List<string> _warnings = [];

    public DxbcSymbolicExecutor(DxbcShader shader, DxbcProgram program, IDxbcBinder binder, SxFactory? factory = null)
    {
        _shader = shader;
        _program = program;
        _binder = binder;
        F = factory ?? new SxFactory();
        foreach (var input in shader.Inputs)
            if (input.Register >= 0)
                _inputByRegister.TryAdd(input.Register * 16 + LowestBit(input.Mask), input);
    }

    private static int LowestBit(int mask)
    {
        for (var i = 0; i < 4; i++)
            if ((mask & (1 << i)) != 0)
                return i;
        return 0;
    }

    public DxbcExecutionResult Run()
    {
        var state = new State();
        var instructions = _program.Instructions;
        var pc = 0;
        ExecuteBlock(instructions, ref pc, state, F.Int(-1), stopAt: null);

        var result = new DxbcExecutionResult();
        var outputs = new Dictionary<(int, int), Sx>(state.Outputs);
        var depth = state.Depth;
        for (var i = _earlyReturns.Count - 1; i >= 0; i--)
        {
            var (guard, retOutputs, retDepth) = _earlyReturns[i];
            foreach (var key in retOutputs.Keys.Union(outputs.Keys).ToList())
            {
                var a = retOutputs.TryGetValue(key, out var ra) ? ra : F.Float(0);
                var b = outputs.TryGetValue(key, out var rb) ? rb : F.Float(0);
                outputs[key] = F.Select(guard, a, b);
            }
            if (retDepth != null || depth != null) depth = F.Select(guard, retDepth ?? F.Float(0), depth ?? F.Float(0));
        }

        foreach (var kv in outputs) result.Outputs[kv.Key] = kv.Value;
        result.Depth = depth;
        result.DiscardConditions.AddRange(_discards);
        result.Warnings.AddRange(_warnings);
        result.Loops.AddRange(_loops);
        return result;
    }

    private void ExecuteBlock(List<DxbcInstruction> code, ref int pc, State state, Sx guard, HashSet<int>? stopAt)
    {
        while (pc < code.Count)
        {
            var ins = code[pc];
            if (stopAt != null && stopAt.Contains(ins.Opcode)) return;
            if (state.Returned || state.Broken || state.Continued)
            {
                SkipToBlockEnd(code, ref pc, stopAt);
                return;
            }

            switch (ins.Opcode)
            {
                case DxbcOpcodes.If:
                {
                    pc++;
                    var cond = Condition(ins, state);
                    var thenState = state.Clone();
                    ExecuteBlock(code, ref pc, thenState, F.Op("and", guard, cond), [DxbcOpcodes.Else, DxbcOpcodes.EndIf]);
                    var elseState = state.Clone();
                    if (pc < code.Count && code[pc].Opcode == DxbcOpcodes.Else)
                    {
                        pc++;
                        ExecuteBlock(code, ref pc, elseState, F.Op("and", guard, F.Op("not", cond)), [DxbcOpcodes.EndIf]);
                    }
                    pc++;
                    Merge(state, cond, thenState, elseState);
                    continue;
                }
                case DxbcOpcodes.Loop:
                {
                    pc++;
                    var bodyStart = pc;
                    var bodyEnd = FindMatchingEnd(code, bodyStart, DxbcOpcodes.Loop, DxbcOpcodes.EndLoop);
                    ExecuteLoop(code, bodyStart, bodyEnd, state, guard);
                    pc = bodyEnd + 1;
                    continue;
                }
                case DxbcOpcodes.Switch:
                {
                    var end = FindMatchingEnd(code, pc + 1, DxbcOpcodes.Switch, DxbcOpcodes.EndSwitch);
                    _warnings.Add("switch statement treated as opaque");
                    InvalidateWrites(code, pc + 1, end, state, "switch");
                    pc = end + 1;
                    continue;
                }
                case DxbcOpcodes.Break:
                    state.Broken = true;
                    pc++;
                    continue;
                case DxbcOpcodes.BreakC:
                {
                    var cond = Condition(ins, state);
                    if (cond.IsConst)
                    {
                        if (cond.Bits != 0) state.Broken = true;
                    }
                    else
                    {
                        throw new LoopNotUnrollableException();
                    }
                    pc++;
                    continue;
                }
                case DxbcOpcodes.Continue:
                    state.Continued = true;
                    pc++;
                    continue;
                case DxbcOpcodes.ContinueC:
                {
                    var cond = Condition(ins, state);
                    if (!cond.IsConst) throw new LoopNotUnrollableException();
                    if (cond.Bits != 0) state.Continued = true;
                    pc++;
                    continue;
                }
                case DxbcOpcodes.Ret:
                    _earlyReturns.Add((guard, new Dictionary<(int, int), Sx>(state.Outputs), state.Depth));
                    state.Returned = true;
                    pc++;
                    continue;
                case DxbcOpcodes.RetC:
                {
                    var cond = Condition(ins, state);
                    _earlyReturns.Add((F.Op("and", guard, cond), new Dictionary<(int, int), Sx>(state.Outputs), state.Depth));
                    pc++;
                    continue;
                }
                case DxbcOpcodes.Discard:
                {
                    var cond = Condition(ins, state);
                    _discards.Add(F.Op("and", guard, cond));
                    pc++;
                    continue;
                }
                case DxbcOpcodes.Else:
                case DxbcOpcodes.EndIf:
                case DxbcOpcodes.EndLoop:
                case DxbcOpcodes.EndSwitch:
                    return;
                default:
                    Execute(ins, state);
                    pc++;
                    continue;
            }
        }
    }

    private sealed class LoopNotUnrollableException : Exception;

    private void ExecuteLoop(List<DxbcInstruction> code, int bodyStart, int bodyEnd, State state, Sx guard)
    {
        var snapshot = state.Clone();
        var discardCount = _discards.Count;
        var returnCount = _earlyReturns.Count;
        try
        {
            for (var iteration = 0; iteration < MaxLoopIterations; iteration++)
            {
                var pc = bodyStart;
                state.Continued = false;
                ExecuteBlock(code, ref pc, state, guard, [DxbcOpcodes.EndLoop]);
                if (state.Returned) return;
                if (state.Broken)
                {
                    state.Broken = false;
                    state.Continued = false;
                    return;
                }
            }
            throw new LoopNotUnrollableException();
        }
        catch (LoopNotUnrollableException)
        {
            _discards.RemoveRange(discardCount, _discards.Count - discardCount);
            _earlyReturns.RemoveRange(returnCount, _earlyReturns.Count - returnCount);
            state.Temps = snapshot.Temps;
            state.Indexable = snapshot.Indexable;
            state.Outputs = snapshot.Outputs;
            state.Depth = snapshot.Depth;
            state.Broken = state.Continued = state.Returned = false;
            if (!TryLoopFunction(code, bodyStart, bodyEnd, state))
            {
                _warnings.Add("loop with data-dependent exit treated as opaque");
                InvalidateWrites(code, bodyStart, bodyEnd, state, "loop");
            }
        }
    }

    private bool TryLoopFunction(List<DxbcInstruction> code, int bodyStart, int bodyEnd, State state)
    {
        var info = new DxbcLoopInfo { Id = _loops.Count, BodyStart = bodyStart, BodyEnd = bodyEnd };
        var reads = new SortedSet<(int, int)>();
        var writes = new List<(DxbcOperandType, int, int)>();
        var defined = new HashSet<(int, int)>();
        var nesting = 0;
        for (var i = bodyStart; i < bodyEnd; i++)
        {
            var ins = code[i];
            if (ins.Opcode is DxbcOpcodes.If or DxbcOpcodes.Loop or DxbcOpcodes.Switch) nesting++;
            else if (ins.Opcode is DxbcOpcodes.EndIf or DxbcOpcodes.EndLoop or DxbcOpcodes.EndSwitch) nesting--;
            if (ins.Operands.Count == 0) continue;
            var destinations = DestinationOperands(ins).ToList();
            var instructionReads = new SortedSet<(int, int)>();
            foreach (var op in ins.Operands)
                CollectTempReads(op, !destinations.Contains(op), instructionReads);
            foreach (var r in instructionReads)
                if (!defined.Contains(r)) reads.Add(r);
            foreach (var op in ins.Operands)
            {
                var isDestination = destinations.Contains(op);
                if (!isDestination) continue;
                if (op.Type == DxbcOperandType.Temp && nesting == 0)
                    for (var c = 0; c < 4; c++)
                        if ((op.Mask & (1 << c)) != 0) defined.Add(((int) op.Index(0), c));
                if (op.Type is not (DxbcOperandType.Temp or DxbcOperandType.Output)) return false;
                for (var c = 0; c < 4; c++)
                    if ((op.Mask & (1 << c)) != 0 && !writes.Contains((op.Type, (int) op.Index(0), c)))
                        writes.Add((op.Type, (int) op.Index(0), c));
            }
            if (ins.Opcode is >= 164 and <= 190) return false;
        }

        info.LiveIns.AddRange(reads);
        info.Writes.AddRange(writes);
        var liveIns = reads.Select(k => state.Temps.TryGetValue(k, out var v) ? v : F.Float(0)).ToArray();
        for (var w = 0; w < writes.Count; w++)
        {
            var (type, reg, comp) = writes[w];
            var value = F.Op(LoopOp, [F.Int(info.Id), F.Int(w), .. liveIns]);
            if (type == DxbcOperandType.Temp) state.Temps[(reg, comp)] = value;
            else state.Outputs[(reg, comp)] = value;
        }
        _loops.Add(info);
        return true;
    }

    private static void CollectTempReads(DxbcOperand op, bool readsValue, SortedSet<(int, int)> reads)
    {
        foreach (var index in op.Indices)
            if (index.Relative != null) CollectTempReads(index.Relative, true, reads);
        if (!readsValue || op.Type != DxbcOperandType.Temp) return;
        var count = op.ComponentCount == 1 ? 1 : 4;
        for (var c = 0; c < count; c++) reads.Add(((int) op.Index(0), op.Select(c)));
    }

    private void InvalidateWrites(List<DxbcInstruction> code, int start, int end, State state, string reason)
    {
        for (var i = start; i < end; i++)
        {
            var ins = code[i];
            if (ins.Operands.Count == 0) continue;
            foreach (var dst in DestinationOperands(ins))
            {
                for (var c = 0; c < 4; c++)
                {
                    if ((dst.Mask & (1 << c)) == 0) continue;
                    WriteRaw(dst, c, F.Unknown(reason), state);
                }
            }
        }
    }

    private static IEnumerable<DxbcOperand> DestinationOperands(DxbcInstruction ins)
    {
        switch (ins.Opcode)
        {
            case DxbcOpcodes.SinCos:
            case DxbcOpcodes.UDiv:
            case DxbcOpcodes.UMul:
                yield return ins.Operands[0];
                yield return ins.Operands[1];
                break;
            default:
                if (ins.Opcode is DxbcOpcodes.If or DxbcOpcodes.BreakC or DxbcOpcodes.ContinueC or DxbcOpcodes.RetC or DxbcOpcodes.Discard or DxbcOpcodes.Case or DxbcOpcodes.Switch) yield break;
                yield return ins.Operands[0];
                break;
        }
    }

    private static int FindMatchingEnd(List<DxbcInstruction> code, int start, int open, int close)
    {
        var depth = 0;
        for (var i = start; i < code.Count; i++)
        {
            if (code[i].Opcode == open) depth++;
            else if (code[i].Opcode == close)
            {
                if (depth == 0) return i;
                depth--;
            }
        }
        return code.Count - 1;
    }

    private static void SkipToBlockEnd(List<DxbcInstruction> code, ref int pc, HashSet<int>? stopAt)
    {
        var depth = 0;
        while (pc < code.Count)
        {
            var op = code[pc].Opcode;
            if (depth == 0 && stopAt != null && stopAt.Contains(op)) return;
            if (op is DxbcOpcodes.If or DxbcOpcodes.Loop or DxbcOpcodes.Switch) depth++;
            else if (op is DxbcOpcodes.EndIf or DxbcOpcodes.EndLoop or DxbcOpcodes.EndSwitch)
            {
                if (depth == 0) return;
                depth--;
            }
            pc++;
        }
    }

    private void Merge(State target, Sx cond, State a, State b)
    {
        if (a.Returned && !b.Returned)
        {
            CopyFrom(target, b);
            return;
        }
        if (b.Returned && !a.Returned)
        {
            CopyFrom(target, a);
            return;
        }

        target.Temps = MergeMaps(cond, a.Temps, b.Temps);
        target.Indexable = MergeMaps(cond, a.Indexable, b.Indexable);
        target.Outputs = MergeMaps(cond, a.Outputs, b.Outputs);
        if (a.Depth != null || b.Depth != null) target.Depth = F.Select(cond, a.Depth ?? F.Float(0), b.Depth ?? F.Float(0));
        target.Returned = a.Returned && b.Returned;
        target.Broken = a.Broken && b.Broken;
        target.Continued = a.Continued && b.Continued;
        if (a.Broken != b.Broken || a.Continued != b.Continued)
        {
            var taken = a.Broken || a.Continued ? cond : F.Op("not", cond);
            if (taken.IsConst)
            {
                target.Broken = taken.Bits != 0 ? a.Broken : b.Broken;
                target.Continued = taken.Bits != 0 ? a.Continued : b.Continued;
            }
            else
            {
                throw new LoopNotUnrollableException();
            }
        }
    }

    private static void CopyFrom(State target, State source)
    {
        target.Temps = source.Temps;
        target.Indexable = source.Indexable;
        target.Outputs = source.Outputs;
        target.Depth = source.Depth;
        target.Broken = source.Broken;
        target.Continued = source.Continued;
    }

    private Dictionary<TKey, Sx> MergeMaps<TKey>(Sx cond, Dictionary<TKey, Sx> a, Dictionary<TKey, Sx> b) where TKey : notnull
    {
        var result = new Dictionary<TKey, Sx>();
        foreach (var key in a.Keys.Union(b.Keys))
        {
            var va = a.TryGetValue(key, out var x) ? x : F.Unknown("undef");
            var vb = b.TryGetValue(key, out var y) ? y : F.Unknown("undef");
            result[key] = F.Select(cond, va, vb);
        }
        return result;
    }

    private Sx Condition(DxbcInstruction ins, State state)
    {
        var value = Read(ins.Operands[0], 0, state);
        return ins.TestNonZero ? F.Op("ine", value, F.Int(0)) : F.Op("ieq", value, F.Int(0));
    }

    private Sx Read(DxbcOperand op, int component, State state)
    {
        var c = op.Select(component);
        Sx value;
        switch (op.Type)
        {
            case DxbcOperandType.Immediate32:
                value = F.Const(op.Immediates.Length == 1 ? op.Immediates[0] : op.Immediates[c]);
                break;
            case DxbcOperandType.Temp:
                value = state.Temps.TryGetValue(((int) op.Index(0), c), out var t) ? t : F.Unknown("uninit");
                break;
            case DxbcOperandType.IndexableTemp:
            {
                if (op.IsRelative(1))
                {
                    value = F.Unknown("dynamic-indexable-temp");
                    break;
                }
                value = state.Indexable.TryGetValue(((int) op.Index(0), (int) op.Index(1), c), out var x) ? x : F.Unknown("uninit");
                break;
            }
            case DxbcOperandType.Input:
            {
                var reg = (int) op.Index(0);
                value = _binder.BindInput(F, reg, c) ?? F.Leaf("in", reg, c, 0, InputLabel(reg, c));
                break;
            }
            case DxbcOperandType.InputPrimitiveId:
                value = F.Leaf("sv", 0, 0, 0, "SV_PrimitiveID");
                break;
            case DxbcOperandType.InputCoverageMask:
                value = F.Leaf("sv", 1, 0, 0, "SV_Coverage");
                break;
            case DxbcOperandType.Output:
                value = state.Outputs.TryGetValue(((int) op.Index(0), c), out var o) ? o : F.Float(0);
                break;
            case DxbcOperandType.ConstantBuffer:
            {
                var slot = (int) op.Index(0);
                if (op.IsRelative(1))
                {
                    var rel = op.Indices[1].Relative!;
                    var index = F.Op("iadd", Read(rel, 0, state), F.Int((int) op.Indices[1].Immediate));
                    if (index.IsConst)
                    {
                        value = _binder.BindConstantBuffer(F, slot, index.Int, c) ?? F.Leaf("cb", slot, index.Int, c, $"cb{slot}[{index.Int}].{"xyzw"[c]}");
                    }
                    else
                    {
                        value = F.LeafWith("cbdyn", [index], slot, (int) op.Indices[1].Immediate, c, null);
                    }
                    break;
                }
                var row = (int) op.Index(1);
                value = _binder.BindConstantBuffer(F, slot, row, c) ?? F.Leaf("cb", slot, row, c, $"cb{slot}[{row}].{"xyzw"[c]}");
                break;
            }
            case DxbcOperandType.ImmediateConstantBuffer:
            {
                Sx index = F.Int((int) op.Index(0));
                if (op.IsRelative(0)) index = F.Op("iadd", Read(op.Indices[0].Relative!, 0, state), index);
                if (index.IsConst && (index.Int * 4 + c) < _program.ImmediateConstantBuffer.Length)
                    value = F.Const(_program.ImmediateConstantBuffer[index.Int * 4 + c]);
                else
                    value = F.LeafWith("icb", [index], 0, 0, c, null);
                break;
            }
            case DxbcOperandType.Null:
                value = F.Float(0);
                break;
            default:
                value = F.Unknown($"operand{(int) op.Type}");
                break;
        }

        if (op.Absolute) value = F.Op("abs", value);
        if (op.Negate) value = F.Op("neg", value);
        return value;
    }

    private Sx ReadInt(DxbcOperand op, int component, State state)
    {
        var abs = op.Absolute;
        var neg = op.Negate;
        op.Absolute = false;
        op.Negate = false;
        var value = Read(op, component, state);
        op.Absolute = abs;
        op.Negate = neg;
        if (neg) value = F.Op("ineg", value);
        return value;
    }

    private string? InputLabel(int register, int component)
    {
        foreach (var input in _shader.Inputs)
        {
            if (input.Register != register || (input.Mask & (1 << component)) == 0) continue;
            var first = LowestBit(input.Mask);
            var local = component - first;
            return $"{input.Semantic}.{"xyzw"[local & 3]}";
        }
        return null;
    }

    private void Write(DxbcInstruction ins, DxbcOperand dst, int component, Sx value, State state)
    {
        if (ins.Saturate) value = F.Op("saturate", value);
        WriteRaw(dst, component, value, state);
    }

    private void WriteRaw(DxbcOperand dst, int component, Sx value, State state)
    {
        switch (dst.Type)
        {
            case DxbcOperandType.Temp:
                state.Temps[((int) dst.Index(0), component)] = value;
                break;
            case DxbcOperandType.IndexableTemp:
                if (dst.IsRelative(1))
                {
                    var reg = (int) dst.Index(0);
                    foreach (var key in state.Indexable.Keys.Where(k => k.Item1 == reg && k.Item3 == component).ToList())
                        state.Indexable[key] = F.Unknown("dynamic-indexable-temp");
                    break;
                }
                state.Indexable[((int) dst.Index(0), (int) dst.Index(1), component)] = value;
                break;
            case DxbcOperandType.Output:
                state.Outputs[((int) dst.Index(0), component)] = value;
                break;
            case DxbcOperandType.OutputDepth:
            case DxbcOperandType.OutputDepthGreaterEqual:
            case DxbcOperandType.OutputDepthLessEqual:
                state.Depth = value;
                break;
        }
    }

    private void Execute(DxbcInstruction ins, State state)
    {
        var ops = ins.Operands;
        var name = ins.Opcode;

        switch (name)
        {
            case DxbcOpcodes.Nop:
            case DxbcOpcodes.CustomData:
                return;
            case >= 164 and <= 190 when name is not DxbcOpcodes.LdRaw and not DxbcOpcodes.LdStructured:
            {
                if (name >= 178 && ops.Count > 0 && ops[0].Type == DxbcOperandType.Temp)
                    ForEachComponent(ops[0], c => WriteRaw(ops[0], c, F.Unknown("atomic"), state));
                return;
            }
            case DxbcOpcodes.Dp2:
            case DxbcOpcodes.Dp3:
            case DxbcOpcodes.Dp4:
            {
                var n = name - DxbcOpcodes.Dp2 + 2;
                var a = Enumerable.Range(0, n).Select(i => Read(ops[1], i, state)).ToArray();
                var b = Enumerable.Range(0, n).Select(i => Read(ops[2], i, state)).ToArray();
                var dot = F.Dot(a, b);
                ForEachComponent(ops[0], c => Write(ins, ops[0], c, dot, state));
                return;
            }
            case DxbcOpcodes.SinCos:
            {
                var values = new Dictionary<int, Sx>();
                for (var c = 0; c < 4; c++) values[c] = Read(ops[2], c, state);
                if (ops[0].Type != DxbcOperandType.Null)
                    ForEachComponent(ops[0], c => Write(ins, ops[0], c, F.Op("sin", values[c]), state));
                if (ops[1].Type != DxbcOperandType.Null)
                    ForEachComponent(ops[1], c => Write(ins, ops[1], c, F.Op("cos", values[c]), state));
                return;
            }
            case DxbcOpcodes.UDiv:
            {
                var values = new Dictionary<int, (Sx, Sx)>();
                for (var c = 0; c < 4; c++) values[c] = (ReadInt(ops[2], c, state), ReadInt(ops[3], c, state));
                if (ops[0].Type != DxbcOperandType.Null)
                    ForEachComponent(ops[0], c => Write(ins, ops[0], c, F.Op("udiv", values[c].Item1, values[c].Item2), state));
                if (ops[1].Type != DxbcOperandType.Null)
                    ForEachComponent(ops[1], c => Write(ins, ops[1], c, F.Op("umod", values[c].Item1, values[c].Item2), state));
                return;
            }
            case DxbcOpcodes.UMul:
            case DxbcOpcodes.IMul when ops.Count == 4:
            {
                if (ops[1].Type != DxbcOperandType.Null)
                {
                    var values = new Dictionary<int, Sx>();
                    for (var c = 0; c < 4; c++) values[c] = F.Op("imul", ReadInt(ops[2], c, state), ReadInt(ops[3], c, state));
                    ForEachComponent(ops[1], c => Write(ins, ops[1], c, values[c], state));
                }
                if (ops[0].Type != DxbcOperandType.Null)
                    ForEachComponent(ops[0], c => Write(ins, ops[0], c, F.Unknown("mul-hi"), state));
                return;
            }
            case DxbcOpcodes.Sample:
            case DxbcOpcodes.SampleL:
            case DxbcOpcodes.SampleB:
            case DxbcOpcodes.SampleD:
            case DxbcOpcodes.SampleC:
            case DxbcOpcodes.SampleCLz:
            case DxbcOpcodes.Gather4:
            case DxbcOpcodes.Gather4C:
            case DxbcOpcodes.Gather4Po:
            case DxbcOpcodes.Gather4PoC:
            case DxbcOpcodes.Lod:
                ExecuteSample(ins, state);
                return;
            case DxbcOpcodes.Ld:
            case DxbcOpcodes.LdMs:
            {
                var resource = (int) ops[2].Index(0);
                var dims = CoordinateCount(resource) + 1;
                var coords = Enumerable.Range(0, Math.Min(4, dims)).Select(i => ReadInt(ops[1], i, state)).ToArray();
                var label = _binder.ResourceLabel(resource);
                var values = new Sx[4];
                for (var c = 0; c < 4; c++)
                {
                    var channel = ops[2].Select(c);
                    var node = F.Sample("ld", resource, -1, channel, coords, label);
                    values[c] = _binder.BindSample(F, node) ?? node;
                }
                ForEachComponent(ops[0], c => Write(ins, ops[0], c, values[c], state));
                return;
            }
            case DxbcOpcodes.LdStructured:
            {
                var index = ReadInt(ops[1], 0, state);
                var offset = ReadInt(ops[2], 0, state);
                var resource = (int) ops[3].Index(0);
                var values = new Sx[4];
                for (var c = 0; c < 4; c++)
                {
                    var channel = ops[3].Select(c);
                    var byteOffset = offset.IsConst ? offset.Int + channel * 4 : -1;
                    values[c] = (byteOffset >= 0 ? _binder.BindStructuredLoad(F, resource, index, byteOffset, channel) : null)
                                ?? F.Sample("ld_structured", resource, -1, channel, [index, offset], _binder.ResourceLabel(resource));
                }
                ForEachComponent(ops[0], c => Write(ins, ops[0], c, values[c], state));
                return;
            }
            case DxbcOpcodes.LdRaw:
            {
                var address = ReadInt(ops[1], 0, state);
                var resource = (int) ops[2].Index(0);
                var values = new Sx[4];
                for (var c = 0; c < 4; c++)
                    values[c] = F.Sample("ld_raw", resource, -1, ops[2].Select(c), [address], _binder.ResourceLabel(resource));
                ForEachComponent(ops[0], c => Write(ins, ops[0], c, values[c], state));
                return;
            }
            case DxbcOpcodes.ResInfo:
            case DxbcOpcodes.BufInfo:
            case DxbcOpcodes.SampleInfo:
            case DxbcOpcodes.SamplePos:
            {
                var resource = ops.Count > 2 ? (int) ops[2].Index(0) : (int) ops[1].Index(0);
                var mip = ops.Count > 2 ? Read(ops[1], 0, state) : F.Int(0);
                var values = new Sx[4];
                for (var c = 0; c < 4; c++)
                {
                    var channel = ops.Count > 2 ? ops[2].Select(c) : c;
                    var node = F.Sample(ins.Name, resource, -1, channel, [mip], _binder.ResourceLabel(resource));
                    values[c] = _binder.BindSample(F, node) ?? node;
                }
                ForEachComponent(ops[0], c => Write(ins, ops[0], c, values[c], state));
                return;
            }
            case DxbcOpcodes.EvalCentroid:
            case DxbcOpcodes.EvalSampleIndex:
            case DxbcOpcodes.EvalSnapped:
            {
                var values = new Sx[4];
                for (var c = 0; c < 4; c++) values[c] = Read(ops[1], c, state);
                ForEachComponent(ops[0], c => Write(ins, ops[0], c, values[c], state));
                return;
            }
        }

        if (ops.Count == 0) return;
        var dst = ops[0];
        var results = new Sx[4];
        for (var c = 0; c < 4; c++)
        {
            if ((dst.Mask & (1 << c)) == 0 && dst.Type != DxbcOperandType.Null) continue;
            results[c] = Compute(ins, c, state);
        }

        ForEachComponent(dst, c =>
        {
            if (results[c] != null) Write(ins, dst, c, results[c], state);
        });
    }

    private void ForEachComponent(DxbcOperand dst, Action<int> action)
    {
        if (dst.Type == DxbcOperandType.Null) return;
        for (var c = 0; c < 4; c++)
            if ((dst.Mask & (1 << c)) != 0)
                action(c);
    }

    private Sx Compute(DxbcInstruction ins, int c, State state)
    {
        var ops = ins.Operands;
        Sx A() => Read(ops[1], c, state);
        Sx Bv() => Read(ops[2], c, state);
        Sx Cv() => Read(ops[3], c, state);
        Sx Ai() => ReadInt(ops[1], c, state);
        Sx Bi() => ReadInt(ops[2], c, state);
        Sx Ci() => ReadInt(ops[3], c, state);

        switch (ins.Opcode)
        {
            case DxbcOpcodes.Mov: return A();
            case DxbcOpcodes.Movc: return F.Select(F.Op("ine", ReadInt(ops[1], c, state), F.Int(0)), Bv(), Cv());
            case DxbcOpcodes.Add: return F.Op("add", A(), Bv());
            case DxbcOpcodes.Mul: return F.Op("mul", A(), Bv());
            case DxbcOpcodes.Div: return F.Op("div", A(), Bv());
            case DxbcOpcodes.Mad: return F.Mad(A(), Bv(), Cv());
            case DxbcOpcodes.Min: return F.Op("min", A(), Bv());
            case DxbcOpcodes.Max: return F.Op("max", A(), Bv());
            case DxbcOpcodes.Frc: return F.Op("frc", A());
            case DxbcOpcodes.Rsq: return F.Op("rsq", A());
            case DxbcOpcodes.Sqrt: return F.Op("sqrt", A());
            case DxbcOpcodes.Rcp: return F.Op("rcp", A());
            case DxbcOpcodes.Exp: return F.Op("exp", A());
            case DxbcOpcodes.Log: return F.Op("log", A());
            case DxbcOpcodes.RoundNe: return F.Op("round_ne", A());
            case DxbcOpcodes.RoundNi: return F.Op("round_ni", A());
            case DxbcOpcodes.RoundPi: return F.Op("round_pi", A());
            case DxbcOpcodes.RoundZ: return F.Op("round_z", A());
            case DxbcOpcodes.DerivRtx:
            case DxbcOpcodes.DerivRtxCoarse:
            case DxbcOpcodes.DerivRtxFine:
                return F.Op("deriv_x", A());
            case DxbcOpcodes.DerivRty:
            case DxbcOpcodes.DerivRtyCoarse:
            case DxbcOpcodes.DerivRtyFine:
                return F.Op("deriv_y", A());
            case DxbcOpcodes.Lt: return F.Op("lt", A(), Bv());
            case DxbcOpcodes.Ge: return F.Op("ge", A(), Bv());
            case DxbcOpcodes.Eq: return F.Op("eq", A(), Bv());
            case DxbcOpcodes.Ne: return F.Op("ne", A(), Bv());
            case DxbcOpcodes.Ftoi: return F.Op("ftoi", A());
            case DxbcOpcodes.Ftou: return F.Op("ftou", A());
            case DxbcOpcodes.Itof: return F.Op("itof", Ai());
            case DxbcOpcodes.Utof: return F.Op("utof", Ai());
            case DxbcOpcodes.F16ToF32: return F.Op("f16tof32", Ai());
            case DxbcOpcodes.F32ToF16: return F.Op("f32tof16", A());
            case DxbcOpcodes.IAdd: return F.Op("iadd", Ai(), Bi());
            case DxbcOpcodes.IMul: return F.Op("imul", Ai(), Bi());
            case DxbcOpcodes.IMad:
            case DxbcOpcodes.UMad:
                return F.Op("iadd", F.Op("imul", Ai(), Bi()), Ci());
            case DxbcOpcodes.INeg: return F.Op("ineg", Ai());
            case DxbcOpcodes.And: return F.Op("and", Ai(), Bi());
            case DxbcOpcodes.Or: return F.Op("or", Ai(), Bi());
            case DxbcOpcodes.Xor: return F.Op("xor", Ai(), Bi());
            case DxbcOpcodes.Not: return F.Op("not", Ai());
            case DxbcOpcodes.IShl: return F.Op("ishl", Ai(), Bi());
            case DxbcOpcodes.IShr: return F.Op("ishr", Ai(), Bi());
            case DxbcOpcodes.UShr: return F.Op("ushr", Ai(), Bi());
            case DxbcOpcodes.IEq: return F.Op("ieq", Ai(), Bi());
            case DxbcOpcodes.INe: return F.Op("ine", Ai(), Bi());
            case DxbcOpcodes.ILt: return F.Op("ilt", Ai(), Bi());
            case DxbcOpcodes.IGe: return F.Op("ige", Ai(), Bi());
            case DxbcOpcodes.ULt: return F.Op("ult", Ai(), Bi());
            case DxbcOpcodes.UGe: return F.Op("uge", Ai(), Bi());
            case DxbcOpcodes.IMin: return F.Op("imin", Ai(), Bi());
            case DxbcOpcodes.IMax: return F.Op("imax", Ai(), Bi());
            case DxbcOpcodes.UMin: return F.Op("umin", Ai(), Bi());
            case DxbcOpcodes.UMax: return F.Op("umax", Ai(), Bi());
            case DxbcOpcodes.UBfe: return F.Op("ubfe", Ai(), Bi(), Ci());
            case DxbcOpcodes.IBfe: return F.Op("ibfe", Ai(), Bi(), Ci());
            case DxbcOpcodes.Bfi: return F.Op("bfi", Ai(), Bi(), Ci(), ReadInt(ops[4], c, state));
            case DxbcOpcodes.BfRev: return F.Op("bfrev", Ai());
            case DxbcOpcodes.CountBits: return F.Op("countbits", Ai());
            case DxbcOpcodes.FirstBitHi: return F.Op("firstbit_hi", Ai());
            case DxbcOpcodes.FirstBitLo: return F.Op("firstbit_lo", Ai());
            case DxbcOpcodes.FirstBitShi: return F.Op("firstbit_shi", Ai());
            default:
                _warnings.Add($"unhandled opcode {ins.Name}");
                return F.Unknown(ins.Name);
        }
    }

    private int CoordinateCount(int resource) => CoordinatesFor(_program.ResourceDimensions.TryGetValue(resource, out var d) ? d : 3);

    public static int CoordinatesFor(int dimension) => dimension switch
    {
        1 or 2 or 11 or 12 => 1,
        3 or 4 or 7 => 2,
        5 or 6 or 8 or 9 => 3,
        10 => 4,
        _ => 2
    };

    public static int GradientsFor(int dimension) => dimension switch
    {
        2 or 7 => 1,
        5 or 6 or 10 => 3,
        _ => 2
    };

    private void ExecuteSample(DxbcInstruction ins, State state)
    {
        var ops = ins.Operands;
        var dst = ops[0];
        var kind = ins.Name;
        var resourceOperand = ops[2];
        var resource = (int) resourceOperand.Index(0);
        var sampler = ops.Count > 3 && ops[3].Type == DxbcOperandType.Sampler ? (int) ops[3].Index(0) : -1;

        var dimension = ins.ResourceDimension != 0 ? ins.ResourceDimension : _program.ResourceDimensions.GetValueOrDefault(resource, 3);
        var coordCount = CoordinatesFor(dimension);

        var args = new List<Sx>();
        for (var i = 0; i < coordCount; i++) args.Add(Read(ops[1], i, state));

        switch (ins.Opcode)
        {
            case DxbcOpcodes.SampleL:
            case DxbcOpcodes.SampleB:
                args.Add(Read(ops[4], 0, state));
                break;
            case DxbcOpcodes.SampleC:
            case DxbcOpcodes.SampleCLz:
            case DxbcOpcodes.Gather4C:
                args.Add(Read(ops[4], 0, state));
                break;
            case DxbcOpcodes.SampleD:
            {
                var gradCount = GradientsFor(dimension);
                for (var i = 0; i < gradCount; i++) args.Add(Read(ops[4], i, state));
                for (var i = 0; i < gradCount; i++) args.Add(Read(ops[5], i, state));
                break;
            }
        }

        if (ins.TexelOffset.Any(o => o != 0)) kind += $"_o{ins.TexelOffset[0]}_{ins.TexelOffset[1]}_{ins.TexelOffset[2]}";

        var label = _binder.ResourceLabel(resource);
        var values = new Sx[4];
        for (var c = 0; c < 4; c++)
        {
            if ((dst.Mask & (1 << c)) == 0) continue;
            var channel = ins.Opcode is DxbcOpcodes.Lod ? c : resourceOperand.Select(c);
            var node = F.Sample(kind, resource, sampler, channel, args.ToArray(), label);
            values[c] = _binder.BindSample(F, node) ?? node;
        }

        ForEachComponent(dst, c => Write(ins, dst, c, values[c], state));
    }
}
