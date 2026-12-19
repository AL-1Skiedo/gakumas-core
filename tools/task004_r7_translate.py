"""从已锁定原 DXBC 生成项目自有的可审计 HLSL；常量取原 token，不取截断文本。"""
from pathlib import Path
import re, struct, json, hashlib

ROOT = Path('D:/uma/unity-live')
SOURCE = Path('D:/uma/render-out/_codex_sync/R6-post-source')
OUT = Path('D:/uma/render-out/task004_actor_r7/run-20261211-r7a')
ASSETS = ROOT / 'project/Assets/R7NativeGrading'

def instructions(path):
    data = path.read_bytes()
    count = struct.unpack_from('<I', data, 28)[0]
    for offset in struct.unpack_from('<' + 'I'*count, data, 32):
        if data[offset:offset+4] in (b'SHEX', b'SHDR'):
            size = struct.unpack_from('<I', data, offset+4)[0]
            w = struct.unpack_from('<'+'I'*(size//4), data, offset+8)
            pos = 2
            while pos < len(w):
                length = (w[pos] >> 24) & 127
                assert length > 0
                yield list(w[pos:pos+length])
                pos += length
            return
    raise ValueError('No shader token stream')

def operand(words, p, literals):
    token = words[p]; p += 1
    extended = token
    while extended & 0x80000000:
        extended = words[p]; p += 1
    kind = (token >> 12) & 255
    if kind in (4, 5):
        n = 1 if (token & 3) == 1 else 4
        if kind == 5: n *= 2
        literals.append(words[p:p+n]); return p+n
    dims = (token >> 20) & 3
    for i in range(dims):
        rep = (token >> (22+3*i)) & 7
        if rep in (0, 3): p += 1
        elif rep in (1, 4): p += 2
        if rep in (2, 3, 4): p = operand(words, p, literals)
        assert rep <= 4
    return p

def split_args(text):
    return re.split(r',\s*(?![^()]*\))', text.strip())

def generate(stem, pixel=False):
    asm = (SOURCE/(stem+'.asm')).read_text()
    lines = [(i+1, l.strip()) for i,l in enumerate(asm.splitlines())
             if l.strip() and not l.startswith('//') and not l.startswith(('cs_', 'ps_'))]
    raw = list(instructions(SOURCE/(stem+'.dxbc')))
    assert len(lines) == len(raw), (stem, len(lines), len(raw))
    code=[]; mapping=[]; stage={}
    for (number, line), words in zip(lines,raw):
        op, _, text = line.partition(' ')
        if op.startswith('dcl_'): continue
        p=1
        extended=words[0]
        while extended & 0x80000000:
            extended=words[p];p+=1
        literals=[]
        while p<len(words): p=operand(words,p,literals)
        assert p==len(words)
        literal_iter=iter(literals)
        def replace_literal(match):
            values=next(literal_iter)
            if len(values)==1: return f'asfloat(0x{values[0]:08x}u)'
            return 'asfloat(uint4('+','.join(f'0x{v:08x}u' for v in values)+'))'
        text=re.sub(r'l\([^)]*\)',replace_literal,text)
        assert next(literal_iter,None) is None
        def expr(s):
            s=s.strip()
            s=re.sub(r'\|([^|]+)\|',r'abs(\1)',s)
            s=s.replace('cb0[','_NativeUberCB[' if pixel else '_NativeGradeCB[')
            s=s.replace('vThreadID', 'float4(dispatchID,0)').replace('v1','uvRegister')
            return s
        args=split_args(text)
        if op in ('else','endif','ret'):
            statement={'else':'} else {','endif':'}','ret':('return result;' if pixel else 'return;')}[op]
        elif op=='if_nz': statement=f'if (asuint({expr(args[0])}) != 0u) {{'
        elif op=='store_uav_typed': statement='_OutputTexture[dispatchID] = r0;'
        else:
            dst=expr(args[0]); mask=dst.partition('.')[2] or 'xyzw'; n=len(mask)
            def src(i):
                s=expr(args[i]); swizzle='xyzw'[:n]
                return f'({s}).{swizzle}' if n!=4 else f'({s})'
            a=src(1) if len(args)>1 else None
            b=src(2) if len(args)>2 else None
            c=src(3) if len(args)>3 else None
            base=op.removesuffix('_sat')
            if base=='mov': val=a
            elif base in ('add','mul','div'): val=f'{a} '+{'add':'+','mul':'*','div':'/'}[base]+f' {b}'
            elif base=='mad': val=f'mad({a},{b},{c})'
            elif base in ('max','min'):val=f'{base}({a},{b})'
            elif base in ('exp','log','sqrt','frc'):val=f'{dict(exp="exp2",log="log2",sqrt="sqrt",frc="frac")[base]}({a})'
            elif base in ('dp2','dp3'):val=f'dot(({expr(args[1])}).{"xy" if base=="dp2" else "xyz"},({expr(args[2])}).{"xy" if base=="dp2" else "xyz"})'
            elif base in ('ge','lt'):val=f'asfloat(-int{n if n>1 else ""}({a} {">=" if base=="ge" else "<"} {b}))'
            elif base=='and': val=f'asfloat(asuint({a}) & asuint({b}))'
            elif base=='iadd':
                def integer_source(i):
                    rawarg=args[i].strip();negative=rawarg.startswith('-')
                    value=expr(rawarg[1:] if negative else rawarg)
                    value=f'asint(({value}).{"xyzw"[:n]})'
                    return '-'+value if negative else value
                val=f'asfloat({integer_source(1)} + {integer_source(2)})'
            elif base=='itof':val=f'float{n if n>1 else ""}(asint({a}))'
            elif base=='utof':val=f'float{n if n>1 else ""}((dispatchID).{"xyz"[:n]})'
            elif base=='movc':val=f'(asuint({a}) != 0u) ? {b} : {c}'
            elif base=='sincos':
                statement=f'{dst} = sin(({expr(args[2])}).x); {expr(args[1])} = cos(({expr(args[2])}).x);'
                code.append(f'    // 原汇编行 {number}: {line}\n    {statement}');continue
            elif base in ('sample_b','sample_l'):
                tex={'t0':'_SourceTex','t1':'_NativeLut','t2':'_BloomInput'}[args[2].split('.')[0]]
                coord=f'({expr(args[1])}).'+('xyz' if tex=='_NativeLut' else 'xy')
                val=f'{tex}.SampleLevel(_NativeLinearClamp,{coord},0).'+mask
            else:raise ValueError((op,line))
            if op.endswith('_sat'):val=f'saturate({val})'
            if pixel and dst.startswith('o0.'):
                dst=dst.replace('o0.','result.color.')
            statement=f'{dst} = {val};'
        if pixel:
            if line.startswith('lt r0.w, l(0.000000), cb0[147].z'):
                code.append('    result.composed = float4(r0.xyz,1);')
            if line.startswith('mul r0.xyz, r0.xyzx, cb0[137].wwww'):
                code.append('    result.vignette = float4(r0.xyz,1);')
            if line.startswith('max r0.xyz, r0.xyzx, l(0.000000'):
                code.append('    result.exposure = float4(r0.xyz,1);')
            if line.startswith('mul r0.xyz, r0.xyzx, cb0[137].yyyy'):
                code.append('    result.logc = float4(r0.xyz,1);')
            if line.startswith('mov o0.xyz'):
                code.append('    result.lookup = float4(r0.xyz,1);')
        code.append(f'    // 原汇编行 {number}: {line}\n    {statement}')
        mapping.append({'asmLine':number,'op':op,'instructionWords':words})
    body='\n'.join(code)
    if pixel:
        header='''Texture2D<float4> _SourceTex : register(t0);
Texture3D<float4> _NativeLut : register(t1);
Texture2D<float4> _BloomInput : register(t2);
SamplerState _NativeLinearClamp : register(s0);
cbuffer NativeUber : register(b0) { float4 _NativeUberCB[148]; };
struct Varyings { float4 position : SV_POSITION; float2 uv : TEXCOORD0; };
Varyings Vert(uint id : SV_VertexID) {
    Varyings o; o.uv=float2((id<<1)&2,id&2);
    o.position=float4(o.uv*float2(2,-2)+float2(-1,1),0,1);return o;
}
struct StageOutput {
    float4 color:SV_Target0;float4 composed:SV_Target1;
    float4 vignette:SV_Target2;float4 exposure:SV_Target3;
    float4 logc:SV_Target4;float4 lookup:SV_Target5;
};
StageOutput Frag(Varyings input) {
    StageOutput result=(StageOutput)0;
    precise float4 r0=0,r1=0,r2=0,r3=0,r4=0,r5=0;
    float4 uvRegister=float4(input.uv,0,0);
'''
        hlsl=header+body+'\n}\n'
        shader='''Shader "Hidden/Gakumas/NativeGradingR7" {
SubShader { Tags { "RenderPipeline"="UniversalPipeline" } Pass {
ZTest Always ZWrite Off Cull Off
HLSLPROGRAM
#pragma target 5.0
#pragma vertex Vert
#pragma fragment Frag
'''+hlsl+'ENDHLSL\n} } }\n'
        path=ASSETS/'GakumasNativeGrading.shader';path.write_text(shader,encoding='utf-8')
        (OUT/'rebuilt-uber.hlsl').write_text(hlsl,encoding='utf-8')
    else:
        hlsl='''// 原 LutBuilder3D KBuild kernel0，EXACT_ORIGINAL 仅限归档程序合同。
// 新项目实现的运行分支选择与完整画面仍为 APPROX_TEMP。
#pragma kernel KBuild
cbuffer NativeGrading : register(b0) { float4 _NativeGradeCB[28]; };
RWTexture3D<float4> _OutputTexture : register(u0);
[numthreads(4,4,4)]
void KBuild(uint3 dispatchID : SV_DispatchThreadID) {
    precise float4 r0=0,r1=0,r2=0,r3=0,r4=0,r5=0;
'''+body+'\n}\n'
        path=ASSETS/'GakumasNativeGrading.compute';path.write_text(hlsl,encoding='utf-8')
    return {'source':stem,'sourceSHA256':hashlib.sha256((SOURCE/(stem+'.dxbc')).read_bytes()).hexdigest(),'generated':str(path),'mapping':mapping}

if __name__=='__main__':
    ASSETS.mkdir(parents=True,exist_ok=True)
    result=[generate('KBuild-0-0'),generate('historical-UberPS',True)]
    (OUT/'translation-map.json').write_text(json.dumps(result,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    print('Generated exact-token HLSL', [x['generated'] for x in result])
