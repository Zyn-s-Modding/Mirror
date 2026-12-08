// Mirror addition (run with Frida against a UE 4.16 to 4.24 game: frida -p <pid> -l dump-uniform-layouts.js).
'use strict';

const BaseTypes = ['invalid', 'bool', 'int32', 'uint32', 'float32', 'struct', 'srv', 'uav', 'sampler', 'texture'];
const Strides = [48, 40, 56, 64];

const main = Process.mainModule ?? Process.enumerateModules()[0];
const mainStart = main.base;
const mainEnd = main.base.add(main.size);

function inMain(p) {
    return p.compare(mainStart) >= 0 && p.compare(mainEnd) < 0;
}

function readText(p, pattern) {
    try {
        if (p.isNull() || !inMain(p)) return null;
        const text = p.readUtf16String(256);
        return text !== null && text.length < 256 && pattern.test(text) ? text : null;
    } catch (e) {
        return null;
    }
}

const identifier = /^[A-Za-z_][A-Za-z0-9_]*$/;
const shaderType = /^([A-Za-z_][A-Za-z0-9_<>, ]*)?$/;

function readMembers(data, count, size) {
    for (const stride of Strides) {
        const members = [];
        let ok = true;
        for (let i = 0; i < count && ok; i++) {
            const m = data.add(i * stride);
            try {
                const name = readText(m.readPointer(), identifier);
                const type = readText(m.add(8).readPointer(), shaderType);
                const offset = m.add(16).readU32();
                const base = m.add(20).readU32();
                const rows = m.add(28).readU32();
                const columns = m.add(32).readU32();
                const elements = m.add(36).readU32();
                const nested = stride >= 48 ? m.add(40).readPointer() : ptr(0);
                if (name === null || type === null || base < 1 || base >= BaseTypes.length || offset > size || rows > 4 || columns > 4 || elements > 4096) {
                    ok = false;
                    break;
                }
                members.push({ name, shaderType: type, offset, baseType: BaseTypes[base], rows, columns, elements, nested: nested.toString() });
            } catch (e) {
                ok = false;
            }
        }
        if (ok) return { stride, members };
    }
    return null;
}

function readStruct(at) {
    const typeName = readText(at.readPointer(), identifier);
    if (typeName === null || typeName[0] !== 'F') return null;
    const variable = readText(at.add(8).readPointer(), identifier);
    if (variable === null) return null;
    if (!inMain(at.add(16).readPointer())) return null;
    const size = at.add(24).readU32();
    if (size === 0 || size % 16 !== 0 || size > 0x10000) return null;
    for (let o = 32; o <= 0x200; o += 8) {
        try {
            const data = at.add(o).readPointer();
            const count = at.add(o + 8).readS32();
            const max = at.add(o + 12).readS32();
            if (data.isNull() || count <= 0 || count > max || max > 4096) continue;
            const read = readMembers(data, count, size);
            if (read !== null) return { address: at.toString(), typeName, variable, size, membersOffset: o, stride: read.stride, members: read.members };
        } catch (e) {
        }
    }
    return null;
}

const structs = [];
const seen = new Set();
const low = BigInt(mainStart.toString());
const high = BigInt(mainEnd.toString());
for (const range of main.enumerateRanges('rw-')) {
    let bytes;
    try {
        bytes = range.base.readByteArray(range.size);
    } catch (e) {
        continue;
    }
    const view = new DataView(bytes);
    for (let o = 0; o + 40 <= range.size; o += 8) {
        const first = view.getBigUint64(o, true);
        const second = view.getBigUint64(o + 8, true);
        if (first < low || first >= high || second < low || second >= high) continue;
        const at = range.base.add(o);
        let found = null;
        try {
            found = readStruct(at);
        } catch (e) {
        }
        if (found === null || seen.has(found.address)) continue;
        seen.add(found.address);
        structs.push(found);
    }
}

const byAddress = new Map(structs.map(s => [s.address, s.typeName]));
for (const s of structs)
    for (const m of s.members) {
        m.struct = m.baseType === 'struct' ? byAddress.get(m.nested) ?? null : null;
        delete m.nested;
    }

const json = JSON.stringify({ module: main.name, structs }, null, 1);
const output = main.path.slice(0, Math.max(main.path.lastIndexOf(String.fromCharCode(92)), main.path.lastIndexOf('/')) + 1) + 'uniform-layouts.json';
const file = new File(output, 'w');
file.write(json);
file.close();
send({ type: 'uniform-layouts', output, structs: structs.map(s => `${s.variable} ${s.typeName} ${s.size} bytes, ${s.members.length} members at +${s.membersOffset}`) });

