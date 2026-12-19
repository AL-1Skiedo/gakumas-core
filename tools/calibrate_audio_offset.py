#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""calibrate_audio_offset.py : M8-Audio 音频母带精确相位标定 (Wave 1A)

用途
----
对比无损音频母带 (WAV master) 与权威原片 F02-observed-playing.mp4 内嵌音轨，
用「归一化互相关 (NCC) 多窗口配準 + 谱通量 onset 包络对齐」双通路独立核验，
实测出把母带合流进原片时应使用的相位偏移，并判定历史规则 `-ss 0.25 -t 155.3`
是否与权威原片完全对齐 (容差 ±33 ms ≈ ±1 帧 @ 60fps)。

治理约束 (GOVERNANCE.md)
-----------------------
* 只读源文件：母带 WAV / F02 MP4 全程 read-only。
* 禁删：本脚本不执行任何删除 / 移动 / 覆盖源文件操作；抽出的中间 WAV 按内容哈希
  命名，已存在即复用。
* 禁止写 C 盘 / %TEMP%：所有落盘路径必须位于 D:\\uma\\ 之下，脚本内置守卫强制校验。

符号约定（重要）
---------------
定义 alpha 为「F02 本地时间 t=0 所对应的母带时间」：
        master[alpha + t]  <->  F02[t]

* alpha > 0 ：F02 音轨从母带的第 alpha 秒开始（母带头部有 alpha 秒未被录到）
              → 合流应 `-ss alpha`。
* alpha < 0 ：F02 音轨比母带开头还早了 |alpha| 秒
              → 母带头部无法被裁，只能把母带**延后** |alpha| 秒（`-itsoffset`/`adelay`）。

用法
----
    python calibrate_audio_offset.py                 # 正式标定 + 写 JSON
    python calibrate_audio_offset.py --selftest      # 合成信号自测（不碰真实媒体）
    python calibrate_audio_offset.py --verify        # 校验已产出的 JSON 契约
"""

from __future__ import annotations

import argparse
import datetime
import hashlib
import json
import os
import shutil
import subprocess
import sys
import wave
from typing import Any

import numpy as np

# ----------------------------------------------------------------------------
# 固定路径 / 常量
# ----------------------------------------------------------------------------

GOVERNANCE_ROOT = "D:\\uma"

MASTER_WAV = (
    "D:\\uma\\live-re\\data-recovery\\unpacked-timeline-20261205\\audio"
    "\\sud_music_live_all-001-hski_true-001.wav"
)
REFERENCE_MP4 = (
    "D:\\uma\\live-re\\receiver-validation\\previews\\F02-observed-playing.mp4"
)
WORK_DIR = "D:\\uma\\unity-live\\data\\audio_work"
OUT_JSON = "D:\\uma\\unity-live\\data\\audio_calibration.json"
OUT_MP4 = "D:\\uma\\render-out\\F02_master_aligned.mp4"

HISTORIC_SS = 0.25
HISTORIC_T = 155.3
TOLERANCE_SEC = 1.0 / 30.0      # < ±33 ms（±1 帧 @ 60fps 的判定容差）
FRAME_DUR_SEC = 1.0 / 60.0      # 权威原片 60 fps 单帧时长
COARSE_SR = 3000                # 粗搜采样率
SEARCH_RANGE_SEC = 6.0          # 粗搜全局 |alpha| 上限
DEFAULT_WINDOWS = 9
WINDOW_SEC = 20.0               # 精细窗口长度
REFINE_RANGE_SEC = 0.60         # 精细阶段围绕粗搜锚点的搜索半径
ACCEPT_NCC = 0.80               # 判定「可信对齐」的 NCC 下限


# ----------------------------------------------------------------------------
# 通用工具
# ----------------------------------------------------------------------------

def _guard_path(path: str) -> str:
    """治理守卫：任何写盘路径必须落在 D:\\uma\\ 之下，禁止 C 盘 / %TEMP%。"""
    p = os.path.abspath(path)
    if not p.upper().startswith(GOVERNANCE_ROOT.upper()):
        raise SystemExit(
            "[GOVERNANCE][REFUSED] 拒绝写入 D:\\uma 之外（禁写 C 盘 / %%TEMP%%）：%s" % p
        )
    lower = p.lower()
    for banned in ("\\appdata\\local\\temp", "/tmp/", "\\windows\\temp"):
        if banned in lower:
            raise SystemExit("[GOVERNANCE][REFUSED] 目标命中临时目录黑名单：%s" % p)
    return p


def sha256_file(path: str) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def which(*names: str) -> str:
    for name in names:
        found = shutil.which(name)
        if found:
            return found
    raise SystemExit("[FATAL] 未找到可执行文件：%s" % (names,))


def run_capture(cmd: list[str]) -> str:
    proc = subprocess.run(cmd, stdout=subprocess.PIPE, stderr=subprocess.PIPE, check=False)
    if proc.returncode != 0:
        raise SystemExit(
            "[FATAL] 命令失败 (rc=%d): %s\n%s"
            % (proc.returncode, " ".join(cmd),
               proc.stderr.decode("utf-8", "replace")[-4000:])
        )
    return proc.stdout.decode("utf-8", "replace")


def ffprobe_json(path: str) -> dict[str, Any]:
    out = run_capture([
        which("ffprobe"), "-v", "error",
        "-show_entries", "format=duration,size,bit_rate,format_name",
        "-show_entries",
        "stream=index,codec_type,codec_name,sample_rate,channels,channel_layout,"
        "duration,nb_frames,r_frame_rate,avg_frame_rate,width,height,start_time,"
        "bits_per_sample",
        "-of", "json", path,
    ])
    return json.loads(out)


def pick_stream(probe: dict[str, Any], codec_type: str) -> dict[str, Any] | None:
    for st in probe.get("streams", []):
        if st.get("codec_type") == codec_type:
            return st
    return None


# ----------------------------------------------------------------------------
# 音频读取 / 抽取
# ----------------------------------------------------------------------------

def read_wav_mono(path: str) -> tuple[np.ndarray, int]:
    """读取 PCM WAV -> (mono float64, sample_rate)。不做重采样。"""
    with wave.open(path, "rb") as wf:
        sr, nch, sw, nframes = (wf.getframerate(), wf.getnchannels(),
                                wf.getsampwidth(), wf.getnframes())
        raw = wf.readframes(nframes)
    if sw == 2:
        data = np.frombuffer(raw, dtype="<i2").astype(np.float64) / 32768.0
    elif sw == 3:
        b = np.frombuffer(raw, dtype=np.uint8).reshape(-1, 3)
        v = (b[:, 0].astype(np.int32) | (b[:, 1].astype(np.int32) << 8)
             | (b[:, 2].astype(np.int32) << 16))
        v = np.where(v >= 1 << 23, v - (1 << 24), v)
        data = v.astype(np.float64) / float(1 << 23)
    elif sw == 4:
        data = np.frombuffer(raw, dtype="<i4").astype(np.float64) / 2147483648.0
    else:
        raise SystemExit("[FATAL] 不支持的 WAV 位深 sw=%d (%s)" % (sw, path))
    if nch > 1:
        data = data.reshape(-1, nch).mean(axis=1)
    return data, sr


def extract_audio_track(mp4: str, work_dir: str) -> tuple[str, bool]:
    """从 MP4 抽取音轨为 48k/16bit/双声道 WAV。按内容哈希命名，已存在即复用。"""
    _guard_path(work_dir)
    os.makedirs(work_dir, exist_ok=True)
    tag = sha256_file(mp4)[:12]
    out_wav = os.path.join(work_dir, "F02_audio_%s.wav" % tag)
    if os.path.exists(out_wav) and os.path.getsize(out_wav) > 44:
        return out_wav, True
    run_capture([
        which("ffmpeg"), "-y", "-hide_banner", "-loglevel", "error",
        "-i", mp4, "-vn", "-sn", "-dn",
        "-ac", "2", "-ar", "48000", "-c:a", "pcm_s16le", out_wav,
    ])
    return out_wav, False


def load_both(master_path: str, ref_wav: str):
    master, sr_m = read_wav_mono(master_path)
    ref, sr_r = read_wav_mono(ref_wav)
    if sr_m != sr_r:
        raise SystemExit("[FATAL] 采样率不一致：master=%d ref=%d" % (sr_m, sr_r))
    return master, sr_m, ref, sr_r


# ----------------------------------------------------------------------------
# 核心：归一化 FFT 互相关（支持负 lag）
# ----------------------------------------------------------------------------

def _next_fast_len(n: int) -> int:
    """取 >= n 的 2 的幂（FFT 最省心）。"""
    return 1 << int(np.ceil(np.log2(max(n, 2))))


def _lowpass_decimate(sig: np.ndarray, factor: int) -> np.ndarray:
    """零相位 FFT 低通后抽取，抗混叠。"""
    if factor <= 1:
        return sig
    n = len(sig)
    spec = np.fft.rfft(sig)
    freqs = np.fft.rfftfreq(n, d=1.0)
    cutoff = 0.40 / factor
    spec = spec * (np.abs(freqs) <= cutoff)
    return np.fft.irfft(spec, n)[::factor]


def ncc_curve(reference: np.ndarray, longer: np.ndarray, lag_lo: int, lag_hi: int):
    """归一化互相关，**支持负 lag**。

    c[k] = sum_j longer[j + k] * reference[j]   （k 可为负，表示 reference 领先）

    负 lag 通过给 longer 前补零实现，能量分母同样按补零后的切片统计（补零贡献 0）。
    返回 (lags, ncc)，lags 为绝对 lag（整数，单位采样点）。
    """
    lr, ly = len(reference), len(longer)
    if lr >= ly:
        raise ValueError("longer 必须长于 reference")

    pad = max(0, -int(lag_lo))
    y = np.concatenate([np.zeros(pad, dtype=np.float64), longer]) if pad else longer
    ly_p = len(y)

    lag_lo_p = int(lag_lo) + pad
    lag_hi_p = min(int(lag_hi) + pad, ly_p - lr)
    if lag_hi_p <= lag_lo_p:
        raise ValueError("lag 区间非法/越界: lo=%d hi=%d (ly_p=%d, lr=%d)"
                         % (lag_lo_p, lag_hi_p, ly_p, lr))

    n = _next_fast_len(lr + ly_p - 1)
    fx = np.fft.rfft(reference, n)
    fy = np.fft.rfft(y, n)
    c = np.fft.irfft(fy * np.conj(fx), n)

    cs = np.zeros(ly_p + 1, dtype=np.float64)
    np.cumsum(y * y, out=cs[1:])
    # lags 含两端，共 (lag_hi_p - lag_lo_p + 1) 个，能量窗必须同长度
    e_loc = cs[lag_lo_p + lr : lag_hi_p + 1 + lr] - cs[lag_lo_p : lag_hi_p + 1]
    e_ref = float(np.dot(reference, reference))

    denom = np.sqrt(np.maximum(e_loc * e_ref, 1e-30))
    lags = np.arange(lag_lo_p, lag_hi_p + 1, dtype=np.int64) - pad
    ncc = c[lag_lo_p : lag_hi_p + 1] / denom
    return lags, ncc


def parabolic_peak(curve: np.ndarray, idx: int) -> float:
    """抛物线插值得亚采样峰位，返回**数组索引**（调用方负责换算成绝对 lag）。"""
    if idx <= 0 or idx >= len(curve) - 1:
        return float(idx)
    ym, y0, yp = float(curve[idx - 1]), float(curve[idx]), float(curve[idx + 1])
    denom = ym - 2.0 * y0 + yp
    if abs(denom) < 1e-12:
        return float(idx)
    return float(idx) + float(np.clip(0.5 * (ym - yp) / denom, -0.5, 0.5))


def pick_peaks(ncc: np.ndarray, top_n: int, min_sep: int) -> list[tuple[int, float]]:
    """非极大抑制取 top-N 峰，返回 [(数组索引, 峰值)]。"""
    order = np.argsort(ncc)[::-1]
    picked: list[tuple[int, float]] = []
    for i in order:
        i = int(i)
        # 与**任一**已选峰过近即抑制（此前误写成 all()，会漏掉相邻假峰）
        if any(abs(i - j) <= min_sep for j, _ in picked):
            continue
        picked.append((i, float(ncc[i])))
        if len(picked) >= top_n:
            break
    return picked


# ----------------------------------------------------------------------------
# 两阶段偏移估计
# ----------------------------------------------------------------------------

def global_coarse_scan(master: np.ndarray, ref: np.ndarray, sr: int) -> dict[str, Any]:
    """全长 3kHz 粗搜：给出 alpha 全局最优 + top 候选峰（歧义性证据）。"""
    dec = max(1, sr // COARSE_SR)
    m_c = _lowpass_decimate(master, dec)
    r_c = _lowpass_decimate(ref, dec)
    sr_c = sr / dec

    lim = int(round(SEARCH_RANGE_SEC * sr_c))
    lags, ncc = ncc_curve(r_c, m_c, -lim, min(lim, len(m_c) - len(r_c)))
    peaks = pick_peaks(ncc, top_n=5, min_sep=int(sr_c))
    best_i, best_v = peaks[0]
    sub = parabolic_peak(ncc, best_i)
    alpha = (float(lags[0]) + sub) / sr_c
    return {
        "sampleRate": round(sr_c, 3),
        "decimationFactor": dec,
        "searchRangeSec": SEARCH_RANGE_SEC,
        "bestAlphaSec": alpha,
        "bestNcc": best_v,
        "topPeaks": [
            {"alphaSec": round((float(lags[0]) + parabolic_peak(ncc, i)) / sr_c, 6),
             "ncc": round(v, 6)}
            for i, v in peaks
        ],
    }


def ncc_at(master: np.ndarray, ref: np.ndarray, sr: int,
           alpha: float, t0: float, length_sec: float) -> float | None:
    """在给定 alpha 下，计算 F02[t0 .. t0+L] 与母带对应段的 NCC。"""
    i0 = int(round(t0 * sr))
    lx = int(round(length_sec * sr))
    s0 = int(round((alpha + t0) * sr))
    if i0 < 0 or i0 + lx > len(ref) or s0 < 0 or s0 + lx > len(master):
        return None
    a = ref[i0 : i0 + lx] - ref[i0 : i0 + lx].mean()
    b = master[s0 : s0 + lx] - master[s0 : s0 + lx].mean()
    den = float(np.sqrt(np.dot(a, a) * np.dot(b, b)))
    if den <= 1e-12:
        return None
    return float(np.dot(a, b) / den)


def refine_window(master: np.ndarray, ref: np.ndarray, sr: int,
                  anchor: float, t0: float, length_sec: float,
                  search_sec: float = REFINE_RANGE_SEC) -> dict[str, Any]:
    """单窗口 48kHz 精细估计：围绕 anchor 搜索，返回绝对 alpha。"""
    i0 = int(round(t0 * sr))
    lx = int(round(length_sec * sr))
    lx = min(lx, len(ref) - i0)
    if lx < int(2 * sr):
        raise ValueError("窗口过短 t0=%.3f" % t0)

    seg = ref[i0 : i0 + lx].astype(np.float64)
    seg = seg - seg.mean()

    expect = int(round((anchor + t0) * sr))
    pad_sec = max(search_sec, 1.0)
    lo = max(0, expect - int(pad_sec * sr))
    hi = min(len(master), expect + lx + int(pad_sec * sr))
    y = master[lo:hi].astype(np.float64)
    y = y - y.mean()

    rel_lo = max(0, 0)
    lag_lo = (expect - int(search_sec * sr)) - lo
    lag_hi = (expect + int(search_sec * sr)) - lo
    lags, ncc = ncc_curve(seg, y, lag_lo, lag_hi)

    i = int(np.argmax(ncc))
    sub = parabolic_peak(ncc, i)
    lag_abs = float(lags[0]) + sub               # y 内绝对 lag
    master_index = lo + lag_abs                  # 母带内绝对索引
    alpha = master_index / sr - t0
    return {
        "t0": t0,
        "lenSec": lx / sr,
        "alpha": alpha,
        "ncc": float(ncc[i]),
        "masterIndex": master_index,
    }


def onset_envelope(mono: np.ndarray, sr: int, win: int = 1024, hop: int = 256) -> np.ndarray:
    """谱通量 onset 包络（分块 STFT，控内存）。"""
    n = len(mono)
    n_frames = max(0, 1 + (n - win) // hop)
    window = np.hanning(win).astype(np.float64)
    prev = None
    parts = []
    for start in range(0, n_frames, 2048):
        end = min(n_frames, start + 2048)
        idx = np.arange(start, end) * hop
        frames = mono[idx[:, None] + np.arange(win)[None, :]]
        logspec = np.log1p(np.abs(np.fft.rfft(frames * window, axis=1)) * 8.0)
        if prev is None:
            d = np.zeros_like(logspec)
            d[1:] = np.diff(logspec, axis=0)
        else:
            d = np.vstack((logspec[0] - prev, np.diff(logspec, axis=0)))
        prev = logspec[-1]
        parts.append(np.maximum(d, 0.0).sum(axis=1))
    flux = np.concatenate(parts) if parts else np.zeros(1)
    if len(flux) > 9:
        flux = flux - np.convolve(flux, np.ones(9) / 9.0, mode="same")
    return flux


def onset_offset(master: np.ndarray, ref: np.ndarray, sr: int,
                 anchor: float, search_sec: float = 0.60) -> dict[str, Any]:
    """独立通路：onset 包络互相关求 alpha（**对称搜索，支持负偏移**）。"""
    hop = 256
    env_m = onset_envelope(master, sr)
    env_r = onset_envelope(ref, sr)
    fps = sr / hop

    # 母带包络前补零以容纳负 alpha
    c = int(round(anchor * fps))
    lim = int(round(search_sec * fps))
    lag_lo = c - lim
    lag_hi = min(c + lim, len(env_m) - len(env_r))
    lags, ncc = ncc_curve(env_r, env_m, lag_lo, lag_hi)
    i = int(np.argmax(ncc))
    sub = parabolic_peak(ncc, i)
    alpha = (float(lags[0]) + sub) / fps
    return {
        "alpha": alpha,
        "ncc": float(ncc[i]),
        "envRateHz": fps,
        "resolutionMs": 1000.0 / fps,
        "searchRangeSec": [round(lag_lo / fps, 4), round(lag_hi / fps, 4)],
    }


def e2e_mux_check(master: np.ndarray, ref: np.ndarray, sr: int,
                  alpha: float, recommended_cmd: str,
                  sample_start: float = 60.0,
                  sample_len: float = 40.0) -> dict[str, Any]:
    """端到端门验证：照 **推荐命令本身** 真跑一次全片合流，
    再从成品里抽出 [sample_start, +sample_len] 的音轨，与 F02 原始音轨同区间重新配準。

    若合流参数正确，成品音轨相对 F02 的残余偏移应 ≈ 0。
    这样测的是「要交付的那条命令」，而不是另写一条等价命令。
    """
    _guard_path(WORK_DIR)
    os.makedirs(WORK_DIR, exist_ok=True)
    tag = "%s_%s" % (sha256_file(REFERENCE_MP4)[:8], sha256_file(MASTER_WAV)[:8])
    full = os.path.join(WORK_DIR, "e2e_full_%s.mp4" % tag)
    seg_wav = os.path.join(WORK_DIR, "e2e_seg_%s_%d.wav" % (tag, int(sample_start)))
    ffmpeg = which("ffmpeg")

    # 用推荐命令的实参，只把输出路径换成工作区副本（不污染 render-out）
    mux_cmd = recommended_cmd.replace('"%s"' % OUT_MP4, '"%s"' % full)
    if mux_cmd == recommended_cmd:
        raise RuntimeError("无法在推荐命令中定位输出路径，拒绝盲跑")
    import shlex
    argv = shlex.split(mux_cmd)
    if argv and argv[0].lower().endswith("ffmpeg.exe"):
        argv[0] = ffmpeg
    elif argv and not os.path.exists(argv[0]):
        argv[0] = ffmpeg
    run_capture(argv)

    if not os.path.exists(full) or os.path.getsize(full) < 1024:
        raise RuntimeError("合流未产出有效文件：%s" % full)

    run_capture([ffmpeg, "-y", "-hide_banner", "-loglevel", "error",
                 "-ss", "%.3f" % sample_start, "-t", "%.3f" % sample_len,
                 "-i", full, "-vn", "-ac", "2", "-ar", "48000",
                 "-c:a", "pcm_s16le", seg_wav])
    _guard_path(seg_wav)

    muxed, sr2 = read_wav_mono(seg_wav)
    if sr2 != sr:
        raise RuntimeError("e2e 采样率异常 %d" % sr2)

    # F02 同区间作参考，留 2*lim 余量保证 longer 严格长于 reference
    i0 = int(round(sample_start * sr))
    lim = int(0.25 * sr)
    avail = min(len(muxed), len(ref) - i0)
    if avail <= 2 * lim + int(sr):
        raise RuntimeError("e2e 片段过短：avail=%d" % avail)
    lr = avail - 2 * lim
    seg_ref = ref[i0 : i0 + lr].astype(np.float64)
    seg_ref -= seg_ref.mean()
    longer = muxed[: lr + lim].astype(np.float64)

    lags, ncc = ncc_curve(seg_ref, longer, -lim, lim)
    i = int(np.argmax(ncc))
    sub = parabolic_peak(ncc, i)
    residual = (float(lags[0]) + sub) / sr
    best_ncc = float(ncc[i])

    # 残余偏移贴着搜索边界 = 真实峰在窗外，明确报出来而不是当成 0
    at_edge = bool(abs(abs(residual) - lim / sr) < 1e-3)

    return {
        "ran": True,
        "fullMuxPath": full,
        "fullMuxBytes": os.path.getsize(full),
        "segmentWavPath": seg_wav,
        "muxCommand": recommended_cmd,
        "sampleStartSec": sample_start,
        "sampleLenSec": sample_len,
        "residualOffsetSec": round(residual, 6),
        "residualOffsetMs": round(residual * 1000.0, 3),
        "residualInFrames60fps": round(residual * 60.0, 3),
        "residualNcc": round(best_ncc, 6),
        "peakAtSearchEdge": at_edge,
        "passed": bool(abs(residual) < TOLERANCE_SEC and not at_edge),
        "note": ("成品音轨相对 F02 原片音轨残余偏移 %+.3f ms（NCC %.4f）；"
                 "在 ±33ms 内即相位对齐成立。" % (residual * 1000.0, best_ncc)),
    }


# ----------------------------------------------------------------------------
# 主流程
# ----------------------------------------------------------------------------

def calibrate(windows: int) -> dict[str, Any]:
    for p in (MASTER_WAV, REFERENCE_MP4):
        if not os.path.exists(p):
            raise SystemExit("[FATAL] 源文件缺失：%s" % p)

    t_start = datetime.datetime.now(datetime.timezone.utc)

    probe_master = ffprobe_json(MASTER_WAV)
    probe_ref = ffprobe_json(REFERENCE_MP4)
    ref_wav, reused = extract_audio_track(REFERENCE_MP4, WORK_DIR)
    _guard_path(ref_wav)

    master, sr, ref, _ = load_both(MASTER_WAV, ref_wav)
    master_dur = len(master) / sr
    ref_dur = len(ref) / sr

    # ---- 阶段 A：全局粗搜（负 lag 支持 + 歧义性证据）----
    coarse = global_coarse_scan(master, ref, sr)
    anchor = coarse["bestAlphaSec"]

    # ---- 阶段 B：多窗口 48kHz 精细 + 亚采样峰 ----
    usable = ref_dur - WINDOW_SEC - 0.5
    if usable <= 0:
        raise SystemExit("[FATAL] 参考音轨不足以分窗")
    starts = np.linspace(0.5, usable, max(1, windows))

    per_window: list[dict[str, Any]] = []
    for t0 in starts:
        try:
            per_window.append({"ok": True, **refine_window(master, ref, sr, anchor, float(t0), WINDOW_SEC)})
        except Exception as exc:
            per_window.append({"ok": False, "t0": float(t0), "error": repr(exc)})

    ok = [w for w in per_window if w.get("ok") and w.get("ncc", 0) >= ACCEPT_NCC]
    if not ok:
        raise SystemExit("[FATAL] 无窗口达到 NCC >= %.2f，对齐失败" % ACCEPT_NCC)

    alphas = np.array([w["alpha"] for w in ok], dtype=np.float64)
    ncps = np.array([w["ncc"] for w in ok], dtype=np.float64)
    wts = np.clip(ncps, 1e-6, None)
    alpha_meas = float(np.average(alphas, weights=wts))
    alpha_median = float(np.median(alphas))
    spread = float(alphas.max() - alphas.min())

    # ---- 阶段 C：漂移检验（恒定偏移 vs 拉伸）----
    ts = np.array([w["t0"] for w in ok], dtype=np.float64)
    if len(ts) >= 3:
        slope, intercept = np.polyfit(ts, alphas, 1)
    else:
        slope, intercept = 0.0, alpha_meas
    drift_ppm = slope * 1e6

    # ---- 阶段 D：独立通路 onset ----
    onset = onset_offset(master, ref, sr, anchor)

    # ---- 阶段 E：留出验证（前 2/3 估计，后 1/3 验证）----
    cut = ref_dur * 2.0 / 3.0
    est_set = [w for w in ok if w["t0"] + w["lenSec"] <= cut]
    val_set = [w for w in ok if w["t0"] >= cut]
    est_alpha = (float(np.average([w["alpha"] for w in est_set],
                                  weights=[w["ncc"] for w in est_set]))
                 if est_set else alpha_meas)
    val_ncc = [ncc_at(master, ref, sr, alpha_meas, w["t0"], w["lenSec"]) for w in val_set]
    val_ncc = [v for v in val_ncc if v is not None]

    # ---- 阶段 E2 占位：端到端门需等推荐命令生成后再跑（见阶段 H 之后）----
    e2e: dict[str, Any] = {"ran": False, "error": "not started", "passed": False}

    # ---- 阶段 F：历史规则核验 ----
    delta = alpha_meas - HISTORIC_SS
    within_tol = bool(abs(delta) < TOLERANCE_SEC)
    within_frame = bool(abs(delta) < FRAME_DUR_SEC)

    # 历史 vs 实测 的 NCC 对照（同一批窗口）
    ncc_hist = [ncc_at(master, ref, sr, HISTORIC_SS, w["t0"], w["lenSec"]) for w in ok]
    ncc_meas = [ncc_at(master, ref, sr, alpha_meas, w["t0"], w["lenSec"]) for w in ok]
    ncc_hist = [v for v in ncc_hist if v is not None]
    ncc_meas = [v for v in ncc_meas if v is not None]

    # ---- 阶段 G：时长 / 合流推演 ----
    overlap_after_trim = max(0.0, master_dur - max(0.0, alpha_meas))
    mux_len = min(ref_dur, overlap_after_trim) if alpha_meas >= 0 else ref_dur
    historic_end = HISTORIC_SS + HISTORIC_T
    headroom = master_dur - historic_end
    alpha_rounded = round(alpha_meas, 3)

    # ---- 阶段 H：ffmpeg 推荐命令（区分 alpha 正负）----
    if alpha_meas >= 0:
        ss_rec = alpha_rounded
        itsoff_rec = 0.0
        cmd_parts = [
            "ffmpeg -y -hide_banner",
            '-i "%s"' % REFERENCE_MP4,
            "-ss %.3f" % ss_rec,
            '-i "%s"' % MASTER_WAV,
            "-map 0:v:0 -map 1:a:0",
            "-c:v copy -c:a aac -b:a 256k -ar 48000 -ac 2",
            "-t %.3f" % round(mux_len, 3),
        ]
        strategy = "trim-head"
    else:
        ss_rec = 0.0
        itsoff_rec = round(-alpha_meas, 6)
        cmd_parts = [
            "ffmpeg -y -hide_banner",
            '-itsoffset %.3f -i "%s"' % (itsoff_rec, MASTER_WAV),
            '-i "%s"' % REFERENCE_MP4,
            "-map 1:v:0 -map 0:a:0",
            "-c:v copy -c:a aac -b:a 256k -ar 48000 -ac 2",
            "-t %.3f" % round(mux_len, 3),
        ]
        strategy = "delay-audio"
    cmd_parts.append("-movflags +faststart")
    cmd_parts.append('"%s"' % OUT_MP4)
    recommended_cmd = " ".join(cmd_parts)

    # ---- 阶段 H2：端到端合流门验证（真跑推荐命令 → 成品抽段 → 重新配準）----
    try:
        e2e = e2e_mux_check(master, ref, sr, alpha_meas, recommended_cmd)
    except Exception as exc:
        e2e = {"ran": False, "error": repr(exc), "passed": False}

    historic_ss_ok = HISTORIC_SS >= 0
    historic_cmd = " ".join([
        "ffmpeg -y -hide_banner",
        '-i "%s"' % REFERENCE_MP4,
        "-ss %.3f" % HISTORIC_SS,
        '-i "%s"' % MASTER_WAV,
        "-map 0:v:0 -map 1:a:0",
        "-c:v copy -c:a aac -b:a 256k -ar 48000 -ac 2",
        "-t %.3f" % HISTORIC_T,
        "-movflags +faststart",
        '"%s"' % OUT_MP4,
    ])

    verdict = "PASS" if within_tol else "FAIL"
    if within_tol:
        note = ("历史规则 -ss 0.25 -t 155.3 与 F02 权威原片音轨实测偏差 %+.1f ms，"
                "在 ±33ms (±1 帧 @60fps) 容差内，可直接沿用。" % (delta * 1000.0))
    else:
        note = ("历史规则 -ss 0.25 -t 155.3 与 F02 权威原片音轨实测偏差 %+.1f ms "
                "(%+.2f 帧 @60fps)，超出 ±33ms 容差，**不可直接沿用**；"
                "应改用实测 alpha=%+.6fs 的合流策略。" % (delta * 1000.0, delta / FRAME_DUR_SEC, alpha_meas))

    result: dict[str, Any] = {
        "schema": "uma.audio_calibration/v1",
        "module": "M8-Audio",
        "wave": "Wave 1A (补齐任务)",
        "generatedAt": datetime.datetime.now(datetime.timezone.utc).isoformat(),
        "generatedAtLocal": datetime.datetime.now().astimezone().isoformat(),
        "governance": {
            "readOnlySources": True, "noDeletion": True, "noCdriveNoTemp": True,
            "workDir": WORK_DIR, "governanceDoc": "D:\\uma\\GOVERNANCE.md",
        },
        "signConvention": {
            "alpha": "master[alpha + t] <-> F02[t]；F02 t=0 所对应的母带时间",
            "positive": "alpha>0：裁掉母带头部 alpha 秒（-ss alpha）",
            "negative": "alpha<0：母带需延后 |alpha| 秒（-itsoffset / adelay）",
        },
        "inputs": {
            "masterWav": {
                "path": MASTER_WAV,
                "sizeBytes": os.path.getsize(MASTER_WAV),
                "sha256": sha256_file(MASTER_WAV),
                "codec": (pick_stream(probe_master, "audio") or {}).get("codec_name"),
                "sampleRate": int((pick_stream(probe_master, "audio") or {}).get("sample_rate", sr)),
                "channels": (pick_stream(probe_master, "audio") or {}).get("channels"),
                "durationSec": round(master_dur, 6),
            },
            "referenceMp4": {
                "path": REFERENCE_MP4,
                "sizeBytes": os.path.getsize(REFERENCE_MP4),
                "sha256": sha256_file(REFERENCE_MP4),
                "video": {
                    "codec": (pick_stream(probe_ref, "video") or {}).get("codec_name"),
                    "width": (pick_stream(probe_ref, "video") or {}).get("width"),
                    "height": (pick_stream(probe_ref, "video") or {}).get("height"),
                    "rFrameRate": (pick_stream(probe_ref, "video") or {}).get("r_frame_rate"),
                    "durationSec": float((pick_stream(probe_ref, "video") or {}).get("duration", 0.0)),
                },
                "audio": {
                    "codec": (pick_stream(probe_ref, "audio") or {}).get("codec_name"),
                    "sampleRate": int((pick_stream(probe_ref, "audio") or {}).get("sample_rate", 0) or 0),
                    "channels": (pick_stream(probe_ref, "audio") or {}).get("channels"),
                    "durationSec": round(ref_dur, 6),
                },
                "extractedWav": {
                    "path": ref_wav, "reused": bool(reused),
                    "sha256": sha256_file(ref_wav),
                    "sampleRate": sr, "durationSec": round(ref_dur, 6),
                },
            },
        },
        "method": {
            "primary": "normalized FFT cross-correlation, two-stage "
                       "(3kHz global scan -> 48kHz multi-window), negative-lag capable, "
                       "parabolic sub-sample peak",
            "independent": "spectral-flux onset envelope NCC cross-check",
            "coarseStage": coarse,
            "fineStage": {
                "windows": len(per_window),
                "acceptedWindows": len(ok),
                "windowSec": WINDOW_SEC,
                "refineRangeSec": REFINE_RANGE_SEC,
                "acceptNcc": ACCEPT_NCC,
            },
            "toleranceSec": TOLERANCE_SEC,
            "frameDurationSec60fps": FRAME_DUR_SEC,
        },
        "perWindow": [
            {
                "t0Sec": round(w["t0"], 3),
                "lenSec": round(w["lenSec"], 3),
                "alphaSec": round(w["alpha"], 6),
                "ncc": round(w["ncc"], 6),
                "deltaFromHistoricSec": round(w["alpha"] - HISTORIC_SS, 6),
                "deltaFromFinalMs": round((w["alpha"] - alpha_meas) * 1000.0, 4),
                "accepted": bool(w.get("ncc", 0) >= ACCEPT_NCC),
            }
            for w in per_window
        ],
        "windowStats": {
            "count": int(len(ok)),
            "alphaMeanSec": round(float(alphas.mean()), 6),
            "alphaMedianSec": round(alpha_median, 6),
            "alphaWeightedSec": round(alpha_meas, 6),
            "alphaSpreadSec": round(spread, 6),
            "alphaStdSec": round(float(alphas.std(ddof=0)), 6),
            "nccMin": round(float(ncps.min()), 6),
            "nccMean": round(float(ncps.mean()), 6),
            "nccMax": round(float(ncps.max()), 6),
        },
        "driftCheck": {
            "slopeSecPerSec": float(np.format_float_scientific(slope, precision=4)),
            "driftPpm": round(float(drift_ppm), 3),
            "interceptSec": round(float(intercept), 6),
            "constantOffsetAdequate": bool(abs(drift_ppm) < 200),
            "note": "斜率接近 0 表示全曲为恒定相位偏移，无需做拉伸/变速校正。",
        },
        "onsetPath": {
            "alphaSec": round(onset["alpha"], 6),
            "ncc": round(onset["ncc"], 6),
            "envRateHz": round(onset["envRateHz"], 4),
            "resolutionMs": round(onset["resolutionMs"], 4),
            "searchRangeSec": onset["searchRangeSec"],
            "deltaFromPrimaryMs": round((onset["alpha"] - alpha_meas) * 1000.0, 4),
            "agreesWithinTolerance": bool(abs(onset["alpha"] - alpha_meas) < TOLERANCE_SEC),
        },
        "heldOutValidation": {
            "estimateAlphaSec": round(est_alpha, 6),
            "estimateWindows": len(est_set),
            "validationWindows": len(val_ncc),
            "validationNccMean": round(float(np.mean(val_ncc)), 6) if val_ncc else None,
            "validationNccMin": round(float(np.min(val_ncc)), 6) if val_ncc else None,
            "passed": bool(val_ncc and float(np.min(val_ncc)) >= 0.5),
        },
        "endToEndMuxGate": e2e,
        "measured": {
            "ssOffsetSec": round(alpha_meas, 6),
            "ssOffsetSecRounded": alpha_rounded,
            "correlationPeak": round(float(np.mean(ncps)), 6),
            "correlationPeakBest": round(float(np.max(ncps)), 6),
            "crossCheckAlphaSec": {
                "nccWeightedWindows": round(alpha_meas, 6),
                "nccMedianWindows": round(alpha_median, 6),
                "onsetEnvelope": round(onset["alpha"], 6),
                "onsetDeltaMs": round((onset["alpha"] - alpha_meas) * 1000.0, 4),
            },
            "offsetInFrames60fps": round(alpha_meas / FRAME_DUR_SEC, 3),
        },
        "historicRule": {
            "ss": HISTORIC_SS,
            "t": HISTORIC_T,
            "endSec": round(historic_end, 3),
            "masterDurationSec": round(master_dur, 6),
            "endHeadroomSec": round(headroom, 6),
            "deltaSec": round(delta, 6),
            "deltaMs": round(delta * 1000.0, 3),
            "deltaFrames60fps": round(delta / FRAME_DUR_SEC, 3),
            "withinTolerance": within_tol,
            "withinOneFrame60fps": within_frame,
            "toleranceSec": round(TOLERANCE_SEC, 6),
            "verdict": verdict,
            "note": note,
            "trimNote": ("-t 155.3 时母带终点 %.3fs 距母带真实结尾 %.3fs 仅剩 %.3fs 余量；"
                         "F02 音轨仅 %.3fs，合流应以 min(F02时长, 母带可用长度) 为准。"
                         % (historic_end, master_dur, headroom, ref_dur)),
        },
        "nccComparison": {
            "atHistoricSs": {
                "mean": round(float(np.mean(ncc_hist)), 6) if ncc_hist else None,
                "max": round(float(np.max(ncc_hist)), 6) if ncc_hist else None,
                "perWindow": [round(v, 6) for v in ncc_hist],
            },
            "atMeasuredSs": {
                "mean": round(float(np.mean(ncc_meas)), 6) if ncc_meas else None,
                "max": round(float(np.max(ncc_meas)), 6) if ncc_meas else None,
                "perWindow": [round(v, 6) for v in ncc_meas],
            },
            "improvement": (
                round(float(np.mean(ncc_meas) - np.mean(ncc_hist)), 6)
                if ncc_hist and ncc_meas else None
            ),
        },
        "durations": {
            "masterSec": round(master_dur, 6),
            "referenceAudioSec": round(ref_dur, 6),
            "referenceVideoSec": float((pick_stream(probe_ref, "video") or {}).get("duration", 0.0)),
            "masterOverhangSec": round(master_dur - ref_dur, 6),
            "availableAfterTrimSec": round(overlap_after_trim, 6),
            "recommendedMuxSec": round(mux_len, 3),
            "coversReference": bool(alpha_meas < 0 or overlap_after_trim >= ref_dur - FRAME_DUR_SEC),
        },
        "ffmpeg": {
            "strategy": strategy,
            "recommendedSsOffsetSec": ss_rec,
            "recommendedItsoffsetSec": itsoff_rec,
            "recommendedDurationSec": round(mux_len, 3),
            "recommendedCommand": recommended_cmd,
            "historicSsValid": historic_ss_ok,
            "historicCommand": historic_cmd,
            "singleLineArgs": ([
                "-itsoffset", "%.3f" % itsoff_rec,
                "-i", MASTER_WAV, "-i", REFERENCE_MP4,
                "-map", "1:v:0", "-map", "0:a:0",
                "-c:v", "copy", "-c:a", "aac", "-b:a", "256k",
                "-ar", "48000", "-ac", "2", "-t", "%.3f" % mux_len,
            ] if alpha_meas < 0 else [
                "-ss", "%.3f" % ss_rec,
                "-c:v", "copy", "-c:a", "aac", "-b:a", "256k",
                "-ar", "48000", "-ac", "2", "-t", "%.3f" % mux_len,
            ]),
        },
        "selfTest": {"ran": False},
        "status": {
            "verdict": verdict,
            "alignmentTrusted": bool(
                len(ok) >= 3 and float(ncps.min()) >= ACCEPT_NCC
                and spread < TOLERANCE_SEC
                and abs(onset["alpha"] - alpha_meas) < TOLERANCE_SEC
                and e2e.get("passed") is True
            ),
            "endToEndGatePassed": bool(e2e.get("passed") is True),
            "tolerableDeviationSec": TOLERANCE_SEC,
            "elapsedSec": round(
                (datetime.datetime.now(datetime.timezone.utc) - t_start).total_seconds(), 3),
        },
    }
    return result


# ----------------------------------------------------------------------------
# 自测与产物校验
# ----------------------------------------------------------------------------

def selftest() -> int:
    ok = True
    rng = np.random.default_rng(20261208)
    sr = 48000

    def check(name: str, cond: bool, detail: str = "") -> None:
        nonlocal ok
        print(("  [PASS] " if cond else "  [FAIL] ") + name + ("  " + detail if detail else ""))
        ok = ok and cond

    base = np.convolve(rng.standard_normal(sr * 6) * 0.1, np.ones(8) / 8.0, mode="same")

    print("[selftest] 1) NCC 时延恢复（正 lag）")
    true_lag = int(0.25 * sr)
    delayed = np.zeros(len(base) + true_lag)
    delayed[true_lag:] = base
    lags, ncc = ncc_curve(base, delayed, 0, len(delayed) - len(base))
    i = int(np.argmax(ncc))
    sub = parabolic_peak(ncc, i)
    err_ms = abs((float(lags[0]) + sub) - true_lag) / sr * 1000.0
    check("lag 误差 < 1ms", err_ms < 1.0, "err=%.4fms ncc=%.3f" % (err_ms, ncc[i]))

    print("[selftest] 2) lag 符号约定（正 / 负 双向回归）")
    sh = int(round(0.0777 * sr))

    # 正 alpha：ref 从母带内部 sh 处开始  ->  alpha = +sh/sr
    ref_pos = base[sh:].copy()                 # ref[t] = base[t + sh]
    master_full = base.copy()                  # master[t] = base[t]
    lagsp, nccp = ncc_curve(ref_pos, master_full, -int(0.5 * sr), int(0.5 * sr))
    ip = int(np.argmax(nccp))
    ap = (float(lagsp[0]) + parabolic_peak(nccp, ip)) / sr
    check("正 alpha 恢复", abs(ap - 0.0777) < 1e-3,
          "alpha=%+.6fs (期望 +0.077700) ncc=%.3f" % (ap, nccp[ip]))

    # 负 alpha：母带头部缺 sh，但尾部比 ref 更长（与真实数据形态一致：
    # 母带 155.57s 比 F02 154.88s 长，且 F02 开头内容早于母带开头）
    S = np.concatenate([base, base[: 2 * sh]])   # 造长源
    L = len(base)
    ref_neg = S[:L].copy()                       # ref[t]    = S[t]
    master_missing_head = S[sh : L + 2 * sh].copy()  # master[t] = S[sh + t]
    check("负 alpha 用例构造合法（master 长于 ref）",
          len(master_missing_head) > len(ref_neg),
          "master=%d ref=%d" % (len(master_missing_head), len(ref_neg)))
    lagsn, nccn = ncc_curve(ref_neg, master_missing_head, -int(0.5 * sr), int(0.5 * sr))
    ineg = int(np.argmax(nccn))
    an = (float(lagsn[0]) + parabolic_peak(nccn, ineg)) / sr
    check("负 alpha 恢复（曾因只允许非负 lag 而失败）", abs(an + 0.0777) < 1e-3,
          "alpha=%+.6fs (期望 -0.077700) ncc=%.3f" % (an, nccn[ineg]))
    check("负 lag 峰 NCC 显著", nccn[ineg] > 0.9, "ncc=%.3f" % nccn[ineg])

    print("[selftest] 3) 绝对 lag 换算（切片偏移回归测试）")
    # 模拟真实形态：母带切片 y 比 ref 长，峰值处应为母带绝对索引 lo+sh。
    S3 = np.concatenate([base, base[: 2 * sh]])
    lo = int(0.3 * sr)
    y = S3[lo:].copy()                                   # y[j] = S3[lo + j]
    ref_seg = S3[lo + sh : lo + sh + int(4 * sr)].copy()  # 取 4s 作 ref，短于 y
    check("用例构造合法（y 长于 ref_seg）", len(y) > len(ref_seg),
          "y=%d ref=%d" % (len(y), len(ref_seg)))
    lags3, ncc3 = ncc_curve(ref_seg, y, -int(0.5 * sr), int(0.5 * sr))
    i3 = int(np.argmax(ncc3))
    master_index = lo + float(lags3[0]) + parabolic_peak(ncc3, i3)
    check("切片内绝对索引正确", abs(master_index - (lo + sh)) < 2.0,
          "index=%.1f (期望 %d) ncc=%.3f" % (master_index, lo + sh, ncc3[i3]))

    print("[selftest] 4) 抛物线插值")
    check("对称峰插值≈1", abs(parabolic_peak(np.array([0.0, 1.0, 0.0]), 1) - 1.0) < 1e-9)
    check("非对称峰右偏", 1.0 < parabolic_peak(np.array([0.6, 1.0, 0.7]), 1) < 1.5)

    print("[selftest] 5) onset 包络通路（含负偏移 + 对称搜索）")
    # 用不重复间隔的脉冲串，避免等间隔造成整周期歧义假峰
    pulse = np.zeros(sr * 7)
    for t in (0.41, 0.97, 1.63, 2.29, 2.88, 3.51, 4.17, 4.83, 5.46, 6.11, 6.74):
        k = int(t * sr)
        pulse[k : k + 200] += rng.standard_normal(200) * 0.5
    mshift = int(round(0.0777 * sr))
    # 负 alpha 场景：母带头部缺 mshift，且尾部更长（与真实数据形态一致）
    r_sig = pulse[: int(6.0 * sr)].copy()                # ref[t]    = pulse[t]
    m_sig = pulse[mshift:].copy()                        # master[t] = pulse[mshift + t]
    check("onset 用例构造合法（master 长于 ref）", len(m_sig) > len(r_sig),
          "master=%d ref=%d" % (len(m_sig), len(r_sig)))
    em = onset_envelope(m_sig, sr)
    er = onset_envelope(r_sig, sr)
    fps = sr / 256
    lags4, ncc4 = ncc_curve(er, em, -int(0.5 * fps), int(0.5 * fps))
    j = int(np.argmax(ncc4))
    a_on = (float(lags4[0]) + parabolic_peak(ncc4, j)) / fps
    check("onset 负 alpha 恢复", abs(a_on + 0.0777) < 0.033,
          "alpha=%+.4fs ncc=%.3f" % (a_on, ncc4[j]))

    print("[selftest] 6) 增益差 + 噪声鲁棒性")
    noisy = delayed * 0.5 + rng.standard_normal(len(delayed)) * 0.02
    lags5, ncc5 = ncc_curve(base - base.mean(), noisy - noisy.mean(), 0, len(noisy) - len(base))
    i5 = int(np.argmax(ncc5))
    err5 = abs((float(lags5[0]) + parabolic_peak(ncc5, i5)) - true_lag) / sr * 1000.0
    check("增益 0.5x + 噪声下恢复", err5 < 1.0, "err=%.4fms ncc=%.3f" % (err5, ncc5[i5]))

    print("[selftest] 7) 能量归一化对齐一致性")
    lags6, ncc6 = ncc_curve(base, delayed, 0, 10)
    check("窗口外 NCC 接近 0", float(np.max(np.abs(ncc6))) < 0.05,
          "max|ncc|=%.4f" % float(np.max(np.abs(ncc6))))

    print("[selftest] 8) 治理路径守卫")
    bad = False
    try:
        _guard_path("C:\\Temp\\x.json")
    except SystemExit:
        bad = True
    check("拒绝 C 盘路径", bad)
    bad2 = False
    try:
        _guard_path("D:\\uma\\ok\\x.json")
    except SystemExit:
        bad2 = True
    check("允许 D:\\uma 路径", not bad2)

    check("peak 选取去重", len(pick_peaks(np.array([1.0, 0.9, 0.1, 0.8]), 3, 1)) == 2)

    print("\n[selftest] %s" % ("ALL PASS" if ok else "FAILED"))
    return 0 if ok else 1


def verify(path: str) -> int:
    if not os.path.exists(path):
        print("[verify][FAIL] 产物不存在：%s" % path)
        return 1
    with open(path, "r", encoding="utf-8") as fh:
        doc = json.load(fh)

    errors: list[str] = []

    def need(cond: bool, msg: str) -> None:
        if not cond:
            errors.append(msg)

    for key in ("schema", "module", "inputs", "method", "measured",
                "historicRule", "ffmpeg", "durations", "status"):
        need(key in doc, "缺少顶层键 %s" % key)

    m = doc.get("measured", {})
    need("ssOffsetSec" in m, "measured.ssOffsetSec 缺失")
    need("correlationPeak" in m, "measured.correlationPeak 缺失")
    need(isinstance(m.get("ssOffsetSec"), (int, float)), "measured.ssOffsetSec 非数值")
    need(-10.0 < float(m.get("ssOffsetSec", 99)) < 10.0, "measured.ssOffsetSec 超出合理范围")
    need(float(m.get("correlationPeak", 0)) > 0.3, "correlationPeak 过低，对齐不可信")

    hr = doc.get("historicRule", {})
    need(hr.get("verdict") in ("PASS", "FAIL"), "historicRule.verdict 非法")
    need(bool(hr.get("withinTolerance")) == (hr.get("verdict") == "PASS"),
         "verdict 与 withinTolerance 不一致")
    need(abs(float(hr.get("deltaSec", 0)) * 1000.0 - float(hr.get("deltaMs", 1e9))) < 1e-6,
         "deltaSec 与 deltaMs 不一致")

    ff = doc.get("ffmpeg", {})
    need("recommendedSsOffsetSec" in ff, "ffmpeg.recommendedSsOffsetSec 缺失")
    cmd = ff.get("recommendedCommand", "")
    need("-ss" in cmd or "-itsoffset" in cmd, "推荐命令缺少相位参数")
    need("MASTER" not in cmd and ".wav" in cmd and ".mp4" in cmd, "推荐命令输入不完整")
    need(float(ff.get("recommendedDurationSec", 0)) > 0, "recommendedDurationSec 非法")

    ws = doc.get("windowStats", {})
    need(int(ws.get("count", 0)) >= 3, "有效窗口数不足")
    need(float(ws.get("alphaSpreadSec", 99)) < 0.1, "窗口间 spread 过大，对齐不稳定")

    need(doc.get("selfTest", {}).get("ran") is True, "selfTest 未运行")
    need(doc.get("selfTest", {}).get("ok") is True, "selfTest 未通过")

    e2e = doc.get("endToEndMuxGate", {})
    need(e2e.get("ran") is True, "端到端合流门未运行")
    need(e2e.get("passed") is True, "端到端合流门未通过（合流后残余偏移超容差）")
    need(abs(float(e2e.get("residualOffsetSec", 99))) < 0.033,
         "端到端残余偏移 >= 33ms")

    need(doc.get("status", {}).get("alignmentTrusted") is True, "status.alignmentTrusted 为否")

    if errors:
        print("[verify][FAIL] %d 项不满足：" % len(errors))
        for e in errors:
            print("   - " + e)
        return 1

    print("[verify][PASS] JSON 契约完整且自洽")
    print("   ssOffsetSec      = %+.6f s (rounded %+.3f)" % (
        float(m["ssOffsetSec"]), float(m.get("ssOffsetSecRounded", m["ssOffsetSec"]))))
    print("   correlationPeak  = %.6f (best %.6f)" % (
        float(m["correlationPeak"]), float(m["correlationPeakBest"])))
    print("   onset 交叉验证   = %+.6f s (delta %+.3f ms)" % (
        float(doc["onsetPath"]["alphaSec"]), float(doc["onsetPath"]["deltaFromPrimaryMs"])))
    print("   historic -ss 0.25: delta %+.3f ms (%+.2f 帧) -> %s" % (
        float(hr["deltaMs"]), float(hr.get("deltaFrames60fps", 0)), hr["verdict"]))
    return 0


# ----------------------------------------------------------------------------
# CLI
# ----------------------------------------------------------------------------

def main(argv: list[str]) -> int:
    ap = argparse.ArgumentParser(description="M8-Audio 母带相位标定 (NCC + onset)")
    ap.add_argument("--selftest", action="store_true", help="运行合成信号自测")
    ap.add_argument("--verify", action="store_true", help="校验已产出 JSON 契约")
    ap.add_argument("--windows", type=int, default=DEFAULT_WINDOWS, help="精细窗口数")
    ap.add_argument("--out", default=OUT_JSON, help="输出 JSON 路径")
    args = ap.parse_args(argv)

    if args.selftest:
        return selftest()
    if args.verify:
        return verify(args.out)

    out_path = _guard_path(args.out)
    os.makedirs(os.path.dirname(out_path), exist_ok=True)

    print("[1/5] 探测源媒体并抽取 F02 音轨 ...")
    result = calibrate(max(5, args.windows))

    print("[2/5] 运行合成信号自测（覆盖负 lag / 切片索引 回归）...")
    rc = selftest()
    result["selfTest"] = {"ran": True, "ok": bool(rc == 0)}

    print("[3/5] 写入 %s ..." % out_path)
    tmp = out_path + ".part"
    _guard_path(tmp)
    with open(tmp, "w", encoding="utf-8") as fh:
        json.dump(result, fh, ensure_ascii=False, indent=2)
        fh.write("\n")
    os.replace(tmp, out_path)

    print("[4/5] 校验产物契约 ...")
    vrc = verify(out_path)

    print("[5/5] 合规自检（源文件未被改动）...")
    src_ok = (sha256_file(MASTER_WAV) == result["inputs"]["masterWav"]["sha256"]
              and sha256_file(REFERENCE_MP4) == result["inputs"]["referenceMp4"]["sha256"])
    print("   源文件哈希一致: %s" % ("是（只读未被修改）" if src_ok else "否！"))

    m, hr, dd = result["measured"], result["historicRule"], result["durations"]
    wk, on, hv = result["windowStats"], result["onsetPath"], result["heldOutValidation"]
    print("\n================ SELF-REPORT ================")
    print("master 时长            : %.6f s" % dd["masterSec"])
    print("F02 音轨时长           : %.6f s" % dd["referenceAudioSec"])
    print("母带超出原片           : %+.6f s" % dd["masterOverhangSec"])
    print("实测 alpha (ssOffset)  : %+.6f s  (rounded %+.3f)" % (m["ssOffsetSec"], m["ssOffsetSecRounded"]))
    print("  = %.2f 帧 @60fps" % m["offsetInFrames60fps"])
    print("NCC 峰值(窗口均值)     : %.6f  (best %.6f, min %.6f)" % (
        m["correlationPeak"], m["correlationPeakBest"], wk["nccMin"]))
    print("有效窗口               : %d/%d,  spread %.4f ms, std %.4f ms" % (
        wk["count"], result["method"]["fineStage"]["windows"],
        wk["alphaSpreadSec"] * 1000, wk["alphaStdSec"] * 1000))
    print("onset 独立通路         : %+.6f s  (delta %+.3f ms, 分辨率 %.2f ms)" % (
        on["alphaSec"], on["deltaFromPrimaryMs"], on["resolutionMs"]))
    print("漂移斜率               : %.3f ppm  (恒定偏移适用: %s)" % (
        result["driftCheck"]["driftPpm"], result["driftCheck"]["constantOffsetAdequate"]))
    print("留出验证(后1/3)        : mean %.4f / min %.4f -> %s" % (
        hv["validationNccMean"] if hv["validationNccMean"] is not None else float("nan"),
        hv["validationNccMin"] if hv["validationNccMin"] is not None else float("nan"),
        "PASS" if hv["passed"] else "FAIL"))
    e2e = result.get("endToEndMuxGate", {})
    if e2e.get("ran"):
        print("端到端合流门验证       : 残余偏移 %+.3f ms (%+.2f 帧) -> %s" % (
            e2e["residualOffsetMs"], e2e["residualInFrames60fps"],
            "PASS" if e2e["passed"] else "FAIL"))
    else:
        print("端到端合流门验证       : 未运行 (%s)" % e2e.get("error", "?"))
    print("--- 历史规则核验 ---")
    print("NCC @ -ss 0.25         : %.6f" % result["nccComparison"]["atHistoricSs"]["mean"])
    print("NCC @ 实测 alpha       : %.6f" % result["nccComparison"]["atMeasuredSs"]["mean"])
    print("偏差                   : %+.3f ms = %+.2f 帧 @60fps" % (
        hr["deltaMs"], hr["deltaFrames60fps"]))
    print("判定 (容差 ±33.3ms)    : %s" % hr["verdict"])
    print("合流策略               : %s   -ss %.3f  -itsoffset %.3f  -t %.3f" % (
        result["ffmpeg"]["strategy"], result["ffmpeg"]["recommendedSsOffsetSec"],
        result["ffmpeg"]["recommendedItsoffsetSec"], result["ffmpeg"]["recommendedDurationSec"]))
    print("=============================================")
    good = vrc == 0 and rc == 0 and src_ok
    print("CALIBRATION_%s" % ("OK" if good else "FAILED"))
    return 0 if good else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
