"""Decode the original Timeline VideoClip for an offline GenericLive camera.
One stream per active movie, zero-based presentation indices. Do not seek by
nominal actor frame or infer a playback cut from a reference image.
"""
import contextlib, hashlib, io, json, math, struct, sys
from pathlib import Path
import av

def read_asset(config):
    from generic_stage import Objects, tree, get_resource_data
    cfg=json.loads(config.read_bytes())
    atlas=json.loads((config.parent/cfg["atlasPath"]).read_bytes())
    if cfg.get("venueIndex"):
        extra=json.loads((config.parent/cfg["venueIndex"]).read_bytes())
        for k in ("bundleFiles","inputLocks"):atlas[k].update(extra[k])
        atlas['nodes'].extend(extra['nodes'])
    objects=Objects(atlas)
    for k,v in atlas['inputLocks'].items():
        if v.get('prefix'):objects.locators[k]=v
    nodes={n['go']:n for n in atlas['nodes'] if n['bundle']==cfg['timeline']}
    players=[]
    for track in atlas['trackRows']:
        if 'VideoPlayerTrack' not in track['script'] or track.get('muted') or track.get('targetGo') not in nodes:continue
        go=nodes[track['targetGo']]
        for ref in go['components']:
            obj=objects.get(ref)
            if obj.type.name!='VideoPlayer':continue
            binding=tree(obj)
            if binding.get('m_Enabled') and binding.get('m_VideoClip'):
                players.append((track,ref,binding))
    if len(players)!=1:
        raise ValueError(f"Expected one active screen player, found {len(players)}")
    track,player,binding=players[0]
    row=tree(objects.get(track['id']))
    if len(row['m_Clips'])!=1:raise ValueError('Multiple VideoPlayer clips require separate scheduling')
    timing=row['m_Clips'][0]
    ref=binding['m_VideoClip']
    source=objects.get(ref)
    video=tree(source)
    if video.get('m_HasSplitAlpha'):raise ValueError('Split-alpha video not supported')
    res=video['m_ExternalResources']
    buf=bytes(get_resource_data(res['m_Source'],source.assets_file,res['m_Offset'],res['m_Size']))
    if len(buf)!=res['m_Size'] or not buf:raise ValueError('Truncated embedded video')
    return buf,dict(clip=ref,player=player,track=track['id'],rate=video['m_FrameRate'],count=video['m_FrameCount'],
        width=video['Width'],height=video['Height'],srgb=video['m_sRGB'],loop=bool(row.get('Loop',binding['m_Looping'])),
        start=timing['m_Start'],duration=timing['m_Duration'],scale=timing['m_TimeScale'],clipIn=timing['m_ClipIn'],
        sha256=hashlib.sha256(buf).hexdigest(),size=len(buf),timeMode=binding['m_TimeUpdateMode'])

# DX11 VideoPlayer blit (BGRA8_UNORM -> R8G8B8A8_UNORM_SRGB).
# Decode the UNORM value with the original cubic before quantizing the
# destination. Sampling that destination with its sRGB view happens in Unity.
def linear_blit(value):
    x=value/255
    y=x*(x*(0.30530601739883423*x+0.682171106338501)+0.012522878125309944)
    return round(255*(12.92*y if y<=0.0031308 else 1.055*y**(1/2.4)-0.055))

VIDEO_TO_SRGB=bytes(map(linear_blit, range(256)))

def _right_endpoint(container,stream,meta,count):
    """Accept one extra sample only at the exclusive end of a complete clip."""
    rate=stream.average_rate
    if (stream.frames!=count+1 or stream.start_time!=0 or not stream.time_base or
        stream.duration is None or stream.duration*stream.time_base*rate!=count+1 or
        meta['clipIn']!=0 or meta['scale']!=1 or meta['rate']!=float(rate)):
        return False
    end=float(count/rate)
    # GenericMonitor wraps a looping track at VideoClip.count/rate. Its
    # Timeline span can extend past that source boundary; the sample at the
    # boundary is never addressed. Keep the exact-span test for a single pass.
    duration=meta['duration']
    extended_loop=meta.get('loop') is True and math.isfinite(duration) and duration>end
    if not extended_loop and not math.isclose(duration,end,rel_tol=0,abs_tol=math.ulp(end)):
        return False
    pts=[]
    for packet in container.demux(stream):
        if not packet.size:  # demuxer flush, not a media sample
            continue
        if packet.pts is None or len(pts)>count:
            return False
        if extended_loop and (not packet.duration or packet.duration*stream.time_base*rate!=1):
            return False
        pts.append(packet.pts)
    # Packet order may be decode order. Test exact rational presentation times.
    tick=stream.time_base*rate
    return len(pts)==count+1 and all(p*tick==i for i,p in enumerate(sorted(pts)))

class Movie:
    def __init__(self,buf,meta):
        self.container=av.open(io.BytesIO(buf))
        self.stream=s=self.container.streams.video[0]
        s.thread_count=2
        self.rate=s.average_rate
        self.total=int(meta['count'])
        if (not self.rate or abs(float(self.rate)-meta['rate'])>1e-5 or
            (s.width,s.height)!=(meta['width'],meta['height']) or self.total<1 or
            (s.frames and s.frames!=self.total and
             not _right_endpoint(self.container,s,meta,self.total))):
            self.container.close()
            raise ValueError('Video sample table differs from VideoClip')
        self.first=s.start_time or 0
        self.meta=dict(meta,seconds=float(self.total/self.rate),rate=float(self.rate))
        self.frames=None
        self.last=-1
        self.image=None
    def close(self):
        self.container.close()
    def frame(self,index):
        if not 0<=index<self.total:raise IndexError(index)
        if index==self.last and self.image is not None:return self.image
        s=self.stream
        if self.frames is None or index!=self.last+1:
            self.container.seek(self.first+int(index/(self.rate*s.time_base)),stream=s,backward=True)
            self.frames=self.container.decode(s)
        for f in self.frames:
            pos=(f.pts-self.first)*s.time_base*self.rate
            n=round(pos)
            if n<index:continue
            if n!=index or abs(pos-n)>self.rate*s.time_base:
                raise ValueError(f'Video frame requested {index}, got PTS {pos}')
            # Texture2D.LoadRawTextureData expects the bottom scanline first.
            image=f.to_ndarray(format='rgb24')[::-1].tobytes()
            if len(image)!=s.width*s.height*3:raise ValueError('Video dimensions changed')
            if self.meta["srgb"]:image=image.translate(VIDEO_TO_SRGB)
            self.last=n
            self.image=image
            return image
        raise EOFError(f'No presentation sample for video frame {index}')

def serve(path,source,sink):
    with contextlib.closing(Movie(*read_asset(path))) as movie:
        header=json.dumps(movie.meta,allow_nan=False,separators=(',',':')).encode('utf8')
        sink.write(struct.pack('<I',len(header)));sink.write(header);sink.flush()
        while packet:=source.read(4):
            n,=struct.unpack('<i',packet)
            if n==-1:break
            image=movie.frame(n)
            sink.write(struct.pack('<iI',n,len(image)));sink.write(image);sink.flush()

if __name__=='__main__':
    pipe=sys.stdout.buffer
    with contextlib.redirect_stdout(sys.stderr):
        serve(Path(sys.argv[1]).resolve(),sys.stdin.buffer,pipe)
