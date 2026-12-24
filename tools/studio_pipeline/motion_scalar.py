"""Scalar clip decoding only. No Humanoid retargeting or game pose claims.

Stream record layout cross-checked against AssetStudio AnimationClip.cs.
Dense interpolation is a provisional linear consumer; frame knots are exact.
"""
from bisect import bisect_right
import math
import struct
from zlib import crc32

def effect_field(binding):
    typ,custom,attr=binding['typeID'],binding.get('customType'),binding['attribute']
    if (typ,custom)==(199,22):
        # Unity renderer color curves pack the RGBA channel and color flag above the low CRC bits.
        if attr & 0x0fffffff == crc32(b'_Color') & 0x0fffffff and attr >> 28 < 8:
            return ('materialColor', (attr >> 28)&3)
    if (typ,custom)==(198,27):
        for field in ('minColor','maxColor'):
            for channel,ch in enumerate('rgba'):
                if attr==crc32(f'InitialModule.startColor.{field}.{ch}'.encode()):
                    return (field,channel)
        if attr==crc32(b'CustomDataModule.vector0_3.scalar'):return ('customVector',3)
    if (typ,custom)==(1818360608,0) and attr==crc32(b'm_Enabled'):return ('positionEnabled',0)
    return None


def decode_stream(words, count):
    data = struct.pack('<' + 'I' * len(words), *words)
    tracks = [[] for _ in range(count)]
    offset = 0
    previous = -math.inf
    while offset < len(data):
        if len(data) - offset < 8:
            raise ValueError('Truncated stream frame')
        time, keys = struct.unpack_from('<fi', data, offset)
        offset += 8
        if math.isnan(time) or time < previous or keys < 0 or keys > (len(data)-offset)//20:
            raise ValueError('Invalid stream frame')
        previous = time
        seen = set()
        for _ in range(keys):
            index, *coeff = struct.unpack_from('<i4f', data, offset)
            offset += 20
            if not 0 <= index < count or index in seen or not all(map(math.isfinite, coeff)):
                raise ValueError('Invalid stream key')
            seen.add(index)
            tracks[index].append((time, coeff))
    if any(not track for track in tracks):
        raise ValueError('Missing streamed channel')
    return tracks


def binding_width(binding):
    if any(binding.get(k, 0) for k in ('isPPtrCurve', 'isIntCurve', 'isSerializeReferenceCurve')):
        raise ValueError('Non-float binding unsupported')
    if binding['typeID'] == 4:
        widths = {1: 3, 2: 4, 3: 3, 4: 3}
        if binding['attribute'] not in widths:
            raise ValueError('Unknown transform binding')
        return widths[binding['attribute']]
    if (binding['typeID'], binding['attribute'], binding.get('customType')) == (20, 2499785852, 37):
        return 1  # Camera.m_FocalLength
    if binding['typeID']==108 and binding.get('customType')==25 and binding['attribute'] in (
            898800009,2526845255,4215373228,2334886179,304273561):
        return 1  # Light.m_Intensity and the individual m_Color.r/g/b/a channels.
    if binding['typeID'] in (1818360608,1818360609,1818360610):
        # ConstraintSource[] uses a serialized PPtr then one float, stride 16.
        # The custom type identifies the native constraint's source-weight array.
        attr=binding['attribute']
        if attr in (12,28) or (binding.get('customType')==31+binding['typeID']-1818360608 and
                               attr>=12 and (attr-12)%16==0):
            return 1
    if binding['typeID'] in (95, 114):
        return 1
    if binding['typeID'] == 108:
        # Remaining serialized Light scalars in this build are single floats; the binding
        # count check below proves the width for the whole clip.
        return 1
    if effect_field(binding):return 1
    raise ValueError('Unknown binding type', binding['typeID'], binding.get('customType'), binding['attribute'])


class ScalarClip:
    def __init__(self, tree):
        muscle = tree['m_MuscleClip']
        self.start, self.stop = muscle['m_StartTime'], muscle['m_StopTime']
        self.loop = muscle.get('m_LoopTime')
        data = muscle['m_Clip']['data']
        stream = data['m_StreamedClip']
        if stream.get('discreteCurveCount', 0):
            raise ValueError('Discrete stream unsupported')
        self.tracks = decode_stream(stream['data'], stream['curveCount'])
        self.times = [[key[0] for key in track] for track in self.tracks]
        self.dense = data['m_DenseClip']
        d = self.dense
        if len(d['m_SampleArray']) != d['m_FrameCount'] * d['m_CurveCount']:
            raise ValueError('Dense dimensions mismatch')
        if d['m_CurveCount'] and (d['m_FrameCount'] < 1 or d['m_SampleRate'] <= 0):
            raise ValueError('Invalid dense rate/frames')
        self.constants = data['m_ConstantClip']['data']
        if not all(map(math.isfinite, d['m_SampleArray'] + self.constants)):
            raise ValueError('Nonfinite samples')
        self.bindings = []
        offset = 0
        for binding in tree['m_ClipBindingConstant']['genericBindings']:
            width = binding_width(binding)
            self.bindings.append({**binding, 'scalar_offset': offset, 'scalar_width': width})
            offset += width
        self.count = len(self.tracks) + d['m_CurveCount'] + len(self.constants)
        if offset != self.count:
            raise ValueError('Binding and scalar counts disagree')

    def sample(self, time):
        if not math.isfinite(time) or not self.start <= time <= self.stop:
            raise ValueError('Time outside clip range')
        values = []
        for track, times in zip(self.tracks, self.times):
            index = bisect_right(times, time) - 1
            if index < 0:
                raise ValueError('No streamed key for time')
            key_time, (a, b, c, d) = track[index]
            if not math.isfinite(key_time) or key_time < -1e30:
                if not (math.isfinite(key_time) and a==b==c==0 and len(track)>1 and time<track[1][0]):
                    raise ValueError('Unsupported sentinel before first ordinary key')
                values.append(d)
                continue
            dt = time - key_time
            values.append(((a * dt + b) * dt + c) * dt + d)
        d = self.dense
        n = d['m_CurveCount']
        if n:
            frame = min(max((time-d['m_BeginTime'])*d['m_SampleRate'], 0), d['m_FrameCount']-1)
            lo = int(frame)
            hi = min(lo+1, d['m_FrameCount']-1)
            alpha = frame-lo
            samples = d['m_SampleArray']
            values.extend(samples[lo*n+i]*(1-alpha) + samples[hi*n+i]*alpha for i in range(n))
        values.extend(self.constants)
        if not all(map(math.isfinite, values)):
            raise ValueError('Nonfinite evaluated result')
        return values
