"""all-001 共用音频时钟。导演帧、F02 展示时间和母带样本分别计数。"""
from dataclasses import dataclass
from fractions import Fraction
import hashlib
import json
from pathlib import Path
import subprocess
import wave


LIVE = Path(__file__).resolve().parents[1]
CALIBRATION = LIVE / "data/audio_calibration.json"
RATE = 48000
FRAMES = 4660
SAMPLES = RATE // 30


def digest(path):
    with Path(path).open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


@dataclass(frozen=True)
class AudioClock:
    master: Path
    reference: Path
    delay: int
    mux_end: int
    reference_end: int
    master_length: int

    def filter(self, start, end):
        if not 0 <= start < end <= FRAMES:
            raise ValueError(f"音频窗口越界 [{start},{end})")
        return (f"aresample={RATE},adelay={self.delay}S:all=1,atrim=end_sample={self.mux_end},"
                f"apad=whole_len={end*SAMPLES},atrim=start_sample={start*SAMPLES}:"
                f"end_sample={end*SAMPLES},asetpts=PTS-STARTPTS")


def load_clock():
    data = json.loads(CALIBRATION.read_text(encoding="utf-8-sig"))
    settings = data["ffmpeg"]
    if (settings["strategy"] != "delay-audio" or settings["recommendedSsOffsetSec"] != 0
            or not all(data["status"][key] is True for key in ("alignmentTrusted", "endToEndGatePassed"))):
        raise ValueError("校准策略或相位验收未通过")
    delay_sec = Fraction(str(settings["recommendedItsoffsetSec"]))
    if delay_sec != -Fraction(str(data["measured"]["ssOffsetSec"])) or delay_sec < 0:
        raise ValueError("校准延时与实测偏移符号不一致")
    delay = round(RATE * delay_sec)
    end = RATE * Fraction(str(settings["recommendedDurationSec"]))
    paths = []
    for key in ("masterWav", "referenceMp4"):
        descriptor = data["inputs"][key]
        path = Path(descriptor["path"])
        if digest(path) != descriptor["sha256"].lower():
            raise ValueError(f"校准输入哈希不符 {path}")
        paths.append(path)
    master, reference = paths
    with wave.open(str(master), "rb") as wav:
        master_length = wav.getnframes()
        if wav.getframerate() != RATE or wav.getnchannels() != 2 or wav.getsampwidth() != 2:
            raise ValueError("母带格式不符")
    info = json.loads(subprocess.check_output([
        "ffprobe", "-v", "error", "-select_streams", "a:0", "-show_entries",
        "stream=sample_rate,start_pts,duration_ts,time_base", "-of", "json", reference]))["streams"][0]
    if int(info["sample_rate"]) != RATE or Fraction(info["time_base"]) != Fraction(1, RATE) or int(info["start_pts"]) != 0:
        raise ValueError("F02 展示时钟不符")
    reference_end = int(info["duration_ts"])
    if end.denominator != 1 or not 0 <= delay < min(reference_end, end) or end > master_length + delay:
        raise ValueError("校准音频裁点超出可用母带")
    return AudioClock(master, reference, delay, int(end), reference_end, master_length)
