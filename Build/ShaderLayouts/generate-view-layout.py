# Mirror addition: generates Build/CUE4Parse/UE4/Shaders/Dxbc/ViewUniformLayout<version>.cs from an engine release's
# Engine/Source/Runtime/Engine/Public/SceneView.h, by the uniform buffer rules (matrices, float4s and float3s on
# 16 bytes, float2s on 8, arrays a row per element, nothing straddling a row).
#
#   python generate-view-layout.py SceneView.h 4.27 ViewUniformLayout427 [headers with array sizes...] > ViewUniformLayout427.cs
#
# Array sizes come from #defines and `Name = N;` constants in SceneView.h and the extra headers given, e.g.
# Renderer/Public/GlobalDistanceFieldParameters.h (4.x), GlobalDistanceFieldConstants.h (5.1 on), Engine/Public/EngineDefines.h
# and PhysicsCore/Public/PhysicsInterfaceDeclaresCore.h. It reproduces the hand-checked 4.20 table exactly and 5.7 up to
# the members after the View table, which a bindless cook moves.
import re, sys
header, version, cls = sys.argv[1], sys.argv[2], sys.argv[3]
consts = {'TVC_MAX': 2, 'GMaxGlobalDistanceFieldClipmaps': 4, 'MAX_PHYSICS_FIELD_TARGETS': 32, 'NUM_ATMOSPHERE_LIGHTS': 2}
consts = {'TVC_MAX': 2}
for extra_file in sys.argv[4:]:
    extra = open(extra_file, encoding='utf-8', errors='replace').read()
    for k, v in re.findall(r'#define\s+([A-Z_][A-Z0-9_]*)\s+(\d+)\s*\n', extra): consts[k] = int(v)
    for k, v in re.findall(r'\b([A-Za-z_][A-Za-z0-9_]*)\s*=\s*(\d+)\s*;', extra): consts.setdefault(k, int(v))
text = open(header, encoding='utf-8', errors='replace').read()
text = re.sub(r'//[^\n]*', '', text)
for k, v in re.findall(r'#define\s+([A-Z_][A-Z0-9_]*)\s+(\d+)\s*\n', text):
    consts.setdefault(k, int(v))
lines = text[text.index('#define VIEW_UNIFORM_BUFFER_MEMBER_TABLE'):].split('\n')
block = []
for line in lines:
    block.append(line)
    if not line.rstrip().endswith('\\'): break
table = '\n'.join(block)[len('#define VIEW_UNIFORM_BUFFER_MEMBER_TABLE'):]
start = re.search(r'BEGIN_(?:GLOBAL_SHADER_PARAMETER|UNIFORM_BUFFER)_STRUCT_WITH_CONSTRUCTOR\(FViewUniformShaderParameters', text).start()
body = text[start:]
body = body[body.index(')') + 1:re.search(r'END_(?:GLOBAL_SHADER_PARAMETER|UNIFORM_BUFFER)_STRUCT', body).start()]
body = re.sub(r'\bVIEW_UNIFORM_BUFFER_MEMBER_TABLE\b', lambda _: table, body, count=1)
# type -> (components, kind, size, align)
types = {
 'FMatrix': (16,'f',64,16), 'FMatrix44f': (16,'f',64,16),
 'FVector4': (4,'f',16,16), 'FVector4f': (4,'f',16,16), 'FLinearColor': (4,'f',16,16), 'FIntVector4': (4,'i',16,16), 'FUintVector4': (4,'u',16,16),
 'FVector': (3,'f',12,16), 'FVector3f': (3,'f',12,16), 'FIntVector': (3,'i',12,16), 'FUintVector3': (3,'u',12,16),
 'FVector2D': (2,'f',8,8), 'FVector2f': (2,'f',8,8), 'FIntPoint': (2,'i',8,8), 'FUintVector2': (2,'u',8,8), 'FIntVector2': (2,'i',8,8),
 'float': (1,'f',4,4), 'int': (1,'i',4,4), 'int32': (1,'i',4,4), 'uint32': (1,'u',4,4),
}
value = r'(?:VIEW_UNIFORM_BUFFER_MEMBER(?:_PER_VIEW)?(?:_EX|_ARRAY)?(?:_PER_VIEW)?(?:_EX)?|SHADER_PARAMETER(?:_EX|_ARRAY)?|UNIFORM_MEMBER(?:_EX|_ARRAY)?)'
resource = r'(?:SHADER_PARAMETER|UNIFORM_MEMBER)_(?:TEXTURE|SAMPLER|SRV|UAV)'
members, resources, off = [], [], 0
for m in re.finditer(rf'\b({resource}|{value})\(\s*([^,()]+?(?:<[^>]*>)?)\s*,\s*([A-Za-z0-9_]+)\s*(?:,\s*([^)]*))?\)', body):
    macro, t, name, extra = m.groups()
    if re.fullmatch(resource, macro):
        resources.append(name); continue
    comps, k, size, align = types[t.strip()]
    count = 1
    if 'ARRAY' in macro:
        dim = extra.strip().strip('[]')
        count = int(dim) if dim.isdigit() else consts[dim.split('::')[-1]]
        align, size = 16, 16 * count
    off = (off + align - 1) // align * align
    if 'ARRAY' not in macro and (off % 16) + size > 16 and size <= 16:
        off = (off + 15) // 16 * 16
    members.append((name, off, comps, count, k))
    off += size
out = [ '// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).',
 'namespace CUE4Parse.UE4.Shaders.Dxbc;', '',
 f'/* The View uniform buffer of UE {version} (FViewUniformShaderParameters in Engine/Public/SceneView.h), laid out',
 ' * by its uniform buffer rules: matrices, float4s and float3s on 16 bytes, float2s on 8, arrays a row per',
 ' * element. Generated from the engine header. */', f'public static class {cls}', '{',
 '    public static readonly UniformMember[] Members =', '    [']
out += [f'        new("{n}", {o}, {c}, {cnt}, \'{k}\'),' for n,o,c,cnt,k in members]
out += ['    ];', '', '    public static readonly string[] Resources =', '    [']
out += [f'        "{r}",' for r in resources]
out += ['    ];', '', '    public static readonly UniformLayout Layout = new(Members, Resources);', '}', '']
sys.stdout.write('\n'.join(out))
