"""不启动 Unity；实测母带、F02、全长 PCM 和两个合流入口的三个短窗口。"""
import bisect
import gzip
import json
from fractions import Fraction
from pathlib import Path
import subprocess
from time import time_ns
import wave

import numpy as np
from scipy.signal import correlate

import m9_verify_and_mux as m9
import wave4_full_verify_and_mux as wave4
from task003_audio_clock import CALIBRATION, FRAMES, LIVE, RATE, SAMPLES, digest, load_clock


OUT = LIVE.parent / "render-out/_codex_sync"
R9 = OUT.parent / "wave4-batch-r9/final/attempt-1796772261895497700/verify"


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def stream_info(path, track):
    return json.loads(subprocess.check_output([
        "ffprobe", "-v", "error", "-select_streams", track, "-show_packets", "-show_streams",
        "-show_entries", "stream=codec_name,time_base,start_pts,duration_ts,sample_rate:"
        "packet=pts,duration:packet_side_data=side_data_type,skip_samples,discard_padding",
        "-of", "json", path]))


def audio_metadata(probe, decoded_count):
    stream = probe["streams"][0]
    packets = probe["packets"]
    cursor = int(packets[0]["pts"])
    for packet in packets:
        if int(packet["pts"]) != cursor:
            raise ValueError("AAC 包 PTS 不连续")
        cursor += int(packet["duration"])
    return dict(stream=stream, firstPacket=packets[0], lastPacket=packets[-1],
                packetEndSampleExclusive=cursor, decodedSamplesPerChannel=decoded_count,
                decodedPastStreamDuration=decoded_count-int(stream["duration_ts"]))


def pcm(path, output, audio_filter=None):
    command = ["ffmpeg", "-nostdin", "-v", "error", "-xerror", "-n", "-i", path, "-map", "0:a:0"]
    if audio_filter:
        command += ["-af", audio_filter]
    subprocess.run(command + ["-c:a", "pcm_s16le", "-f", "s16le", output], check=True)
    return np.memmap(output, mode="r", dtype="<i2").reshape(-1, 2)


def mono(stereo):
    return stereo.mean(axis=1, dtype="float64")


def align(master, reference, start, length):
    """盲搜正负 250 ms，以逐候选去均值归一化的 NCC 选整数样本峰。"""
    radius = RATE//4
    x = reference[start:start+length]
    x = x - x.mean()
    y = master[start-radius:start+length+radius]
    dots = correlate(y, x, mode="valid", method="fft")
    sums = np.r_[0., y.cumsum()]
    squares = np.r_[0., np.square(y).cumsum()]
    energy = squares[length:]-squares[:-length] - (sums[length:]-sums[:-length])**2/length
    denominator = np.linalg.norm(x)*np.sqrt(np.maximum(energy, 0))
    scores = np.divide(dots, denominator, out=np.full(len(dots), -np.inf), where=denominator>0)
    best = int(scores.argmax())
    if not np.isfinite(scores[best]):
        raise ValueError("无有效音频互相关样本")
    return dict(f02Window=[start, start+length], masterWindow=[start-radius+best, start-radius+best+length],
                searchDelaySamples=[-radius, radius], observedDelaySamples=radius-best,
                ncc=float(scores[best]), nccAtLegacy3744=float(scores[radius-3744]))


def tested_windows(clock, work, master):
    rows = {r["frame"]:r for r in map(json.loads, (R9 / "frames.jsonl").read_text().splitlines())}
    baseline = stream_info(R9 / "live-0000-4660.mp4", "v:0")
    ticks = sorted(int(p["pts"]) for p in baseline["packets"])
    base = Fraction(baseline["streams"][0]["time_base"])
    if len(ticks) != FRAMES or any(t*base != Fraction(f,30) for f,t in enumerate(ticks)):
        raise ValueError("旧 R9 画面时钟不符合导演网格")
    reports = []
    for start,end,entry in [(0,300,"M9"), (2310,2430,"Wave4"), (4540,4660,"Wave4")]:
        if entry == "M9":
            # 用该入口原定 winA 的 PNG 序列，在新目录合流。
            movie = Path(m9.mux_mp4("m9-winA", start, end, clock=clock, out_dir=work))
            detail = {**wave4.verify(movie, start, end), **wave4.phase(master, movie, start, end, clock)}
        else:
            detail = wave4.mux(rows, clock, master, work, start, end)
            movie = work / detail["file"]
        info = stream_info(movie, "v:0")
        scale = Fraction(info["streams"][0]["time_base"])
        local = sorted(int(p["pts"]) for p in info["packets"])
        if any(t*scale != (ticks[f]-ticks[start])*base for f,t in enumerate(local,start)):
            raise ValueError(f"合流平移了视频 PTS {movie}")
        samples = wave4.mono(movie)
        reports.append(dict(entry=entry, globalFrames=[start,end], file=str(movie), sha256=digest(movie),
                            globalVideoPtsMatched=len(local), audioFilter=clock.filter(start,end),
                            audio=audio_metadata(stream_info(movie,"a:0"), len(samples)),
                            phase=detail["phase"], paddedSamples=detail["paddedSamples"],
                            tailPeakAfter2048=detail["tailPeakAfter2048"]))
    return reports


def main():
    clock = load_clock()
    work = LIVE / ".tmp_cache" / f"task003-audio-{time_ns()}"
    work.mkdir(parents=True)
    calibration = read(CALIBRATION)
    catalog_path = LIVE / "manifest/timeline-track-catalog.json"
    timeline, = [t for t in read(catalog_path)["timelines"] if t["name"] == "all-001_Audio"]
    track, = timeline["tracks"]
    clip, = track["clips"]
    if track["track_path_id"] != "6003":
        raise ValueError("BGM 源轨身份失配")
    with wave.open(str(clock.master),"rb") as wav:
        master = np.frombuffer(wav.readframes(wav.getnframes()), dtype="<i2").reshape(-1,2)
    ref = pcm(clock.reference, work/"f02.s16")
    actual = pcm(clock.master, work/"filtered.s16", clock.filter(0,FRAMES))
    if (len(actual)!=SAMPLES*FRAMES or np.any(actual[:clock.delay]) or np.any(actual[clock.mux_end:])
            or not np.array_equal(actual[clock.delay:clock.mux_end],master[:clock.mux_end-clock.delay])):
        raise ValueError("全长 PCM 与整数样本窗口不一致")
    master_mono, ref_mono = mono(master), mono(ref)
    comparable_end = min(len(ref),clock.reference_end,clock.mux_end)
    length = RATE*4
    offsets = [RATE, (comparable_end-length)//2, comparable_end-length]
    checks = [align(master_mono,ref_mono,i,length) for i in offsets]
    if any(c["observedDelaySamples"] != clock.delay or c["ncc"] < .80 for c in checks):
        raise ValueError(f"F02 盲测未确认批准的延时 {checks}")
    ref_video = stream_info(clock.reference, "v:0")
    stream = ref_video["streams"][0]
    base = Fraction(stream["time_base"])
    video_packets = sorted((int(p["pts"]),int(p["duration"])) for p in ref_video["packets"])
    ticks = [t for t,d in video_packets]
    windows = tested_windows(clock,work,wave4.mono(clock.master))
    rows_file = OUT/"TASK003-AUDIO-FRAMES.jsonl.gz"
    counts = dict(full=0,partial=0,outside=0)
    with gzip.open(rows_file,"wt",encoding="utf8") as rows:
        for frame in range(FRAMES):
            s,e = frame*SAMPLES,(frame+1)*SAMPLES
            a,b = max(s,clock.delay),min(e,clock.mux_end)
            covered = max(0,min(e,comparable_end)-s)
            kind = "full" if covered==SAMPLES else "partial" if covered else "outside"
            counts[kind] += 1
            t = Fraction(frame,30)
            j = bisect.bisect_right(ticks,t/base)-1
            pts,duration = video_packets[j]
            in_video = j>=0 and pts*base <= t < min(pts+duration,int(stream["duration_ts"]))*base
            active = clip["m_Start"] <= t < clip["interval"][1]
            local = (float(t)-clip["m_Start"])*clip["m_TimeScale"]+clip["m_ClipIn"] if active else None
            pair_start,pair_end = max(s,clock.delay),min(e,comparable_end)
            ncc = None
            if pair_start < pair_end:
                x = ref_mono[pair_start:pair_end]
                y = master_mono[pair_start-clock.delay:pair_end-clock.delay]
                x,y = x-x.mean(),y-y.mean()
                norm = np.linalg.norm(x)*np.linalg.norm(y)
                if norm:
                    ncc = float(np.dot(x,y)/norm)
            row = dict(frame=frame,take="F02",objectKey=track["object_key"],field="audioSampleWindow",
                       directorSec=float(t),clipLocalSec=local,outputSamples=[s,e],
                       masterSamples=[a-clock.delay,b-clock.delay] if b>a else None,
                       leadingSilence=max(0,min(e,clock.delay)-s),tailSilence=max(0,e-max(s,clock.mux_end)),
                       f02AudioSamples=[s,s+covered] if covered else None,f02Coverage=kind,
                       f02VideoPts=pts if in_video else None,
                       f02VideoMinusDirectorSec=float(pts*base-t) if in_video else None,
                       comparedMasterAndF02Samples=max(0,pair_end-pair_start),f02NccAtCalibratedDelay=ncc,
                       independentDelayEstimateSamples=None,filteredPcmCheckedSamples=SAMPLES,pcmMaxAbsErrorInt16=0)
            rows.write(json.dumps(row,separators=(",",":"))+"\n")
    report = dict(schema="all001/rig05/v1",issue="RIG05",engineering="PASS",visualParity=None,
                  calibrationPath=str(CALIBRATION),calibrationSha256=digest(CALIBRATION),
                  calibrationStatus=calibration["status"],historicRuleVerdict=calibration["historicRule"]["verdict"],
                  historicVerdictScope="旧 -ss 0.25 秒相对 F02 的容差判定",
                  sourceStatus=dict(serializedBgmFields="EXACT_ORIGINAL",recreatedGameMix="APPROX_TEMP"),
                  sources=calibration["inputs"],verifiedInputHashes=["masterWav","referenceMp4"],
                  sourceCatalog=dict(path=str(catalog_path),sha256=digest(catalog_path),trackKey=track["object_key"],
                                     assetKey=clip["asset_key"],defaultClipKey=clip["reference_keys"]["m_Clip"],
                                     defaultName=clip["m_DisplayName"],interval=clip["interval"],raw=track["raw"]["m_Clips"][0]),
                  runtimeAudioReplacementObjectKey=None,firstFrameDirectorSec=0,firstF02AudioPts=0,
                  masterSampleZeroAtOutput=clock.delay,delaySamples=clock.delay,legacyDelaySamples=3744,
                  sign="F02[t] 对应 master[t-delay]，t 按 48 kHz 样本计",sampleRate=RATE,
                  samplesPerFrame=SAMPLES,frames=FRAMES,outputSamples=len(actual),masterSamples=len(master),
                  usedMasterSamples=[0,clock.mux_end-clock.delay],calibratedMuxEnd=clock.mux_end,
                  tailSilenceSamples=len(actual)-clock.mux_end,firstAndLastChecked=True,
                  pcmMaxAbsErrorInt16=0,pcmChannels=2,
                  f02Audio=audio_metadata(stream_info(clock.reference,"a:0"),len(ref)),f02Video=stream,
                  f02ComparableEnd=comparable_end,f02FrameCoverage=counts,f02AudioChecks=checks,
                  gate=dict(blindLagToleranceSamples=0,minimumNcc=.8),
                  ffmpegVersion=subprocess.check_output(["ffmpeg","-version"]).decode().splitlines()[0],
                  shortMuxTests=windows,fullLengthNewVideo=None,
                  rowSemantics="半开区间。每帧核对双声道 PCM；F02 NCC 是已知延时上的对照，独立盲搜限于三个实测窗口。",
                  toolHashes={p:digest(LIVE/"tools"/p) for p in [
                      "task003_audio_clock.py","task003_audio_clock_verify.py","wave4_full_verify_and_mux.py","m9_verify_and_mux.py"]},
                  rows=dict(path=str(rows_file),sha256=digest(rows_file),count=FRAMES))
    target = OUT/"TASK003-AUDIO.json"
    target.write_text(json.dumps(report,ensure_ascii=False,indent=2)+"\n",encoding="utf8")
    print(target,checks,counts)


if __name__ == "__main__":
    main()
