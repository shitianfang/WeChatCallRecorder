#!/usr/bin/env python3
"""
Local offline dual-channel WeChat call transcriber.
- Uses Silero VAD + Alibaba FunAudioLLM SenseVoice-Small (int8) via sherpa-onnx.
- Left channel  = 我 (Local Microphone)
- Right channel = 对方 (WeChat Process Loopback)
- 100% local, zero API keys, runs fast on CPU without taking GPU VRAM.
"""

from __future__ import annotations

import argparse
import os
import re
import sys
import tarfile
import time
import urllib.request
import wave
from dataclasses import dataclass
from pathlib import Path
from typing import List, Tuple

import numpy as np

BASE_DIR = Path(__file__).resolve().parent
MODELS_DIR = BASE_DIR / "models"

SENSEVOICE_DIR_NAME = "sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17"
SENSEVOICE_URL = (
    "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/"
    "sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17.tar.bz2"
)
SILERO_VAD_URL = (
    "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/"
    "silero_vad.onnx"
)

TARGET_SR = 16000


@dataclass
class Utterance:
    start_sec: float
    end_sec: float
    speaker: str
    text: str


def download_file(url: str, dest: Path) -> None:
    dest.parent.mkdir(parents=True, exist_ok=True)
    tmp = dest.with_suffix(dest.suffix + ".part")
    print(f"[setup] Downloading {url} -> {dest}", flush=True)
    req = urllib.request.Request(url, headers={"User-Agent": "WeChatCallRecorder/1.0"})
    with urllib.request.urlopen(req, timeout=120) as resp, open(tmp, "wb") as out:
        total = int(resp.headers.get("Content-Length", "0") or "0")
        downloaded = 0
        last_pct = -1
        while True:
            chunk = resp.read(256 * 1024)
            if not chunk:
                break
            out.write(chunk)
            downloaded += len(chunk)
            if total > 0:
                pct = int(downloaded * 100 / total)
                if pct >= last_pct + 10:
                    print(f"[setup]   {pct}% ({downloaded // (1024 * 1024)}MB / {total // (1024 * 1024)}MB)", flush=True)
                    last_pct = pct
    tmp.replace(dest)


def ensure_models() -> Tuple[Path, Path, Path]:
    MODELS_DIR.mkdir(parents=True, exist_ok=True)

    vad_path = MODELS_DIR / "silero_vad.onnx"
    if not vad_path.exists() or vad_path.stat().st_size < 100_000:
        download_file(SILERO_VAD_URL, vad_path)

    sv_dir = MODELS_DIR / SENSEVOICE_DIR_NAME
    model_path = sv_dir / "model.int8.onnx"
    tokens_path = sv_dir / "tokens.txt"

    if not (model_path.exists() and tokens_path.exists()):
        archive = MODELS_DIR / f"{SENSEVOICE_DIR_NAME}.tar.bz2"
        if not archive.exists() or archive.stat().st_size < 50_000_000:
            download_file(SENSEVOICE_URL, archive)
        print(f"[setup] Extracting {archive.name} ...", flush=True)
        with tarfile.open(archive, "r:bz2") as tf:
            tf.extractall(MODELS_DIR)
        try:
            archive.unlink()
        except OSError:
            pass

    if not model_path.exists() or not tokens_path.exists():
        raise FileNotFoundError(f"SenseVoice model files missing under {sv_dir}")

    return model_path, tokens_path, vad_path


def load_stereo_wav_16k(wav_path: Path) -> Tuple[np.ndarray, np.ndarray, float]:
    with wave.open(str(wav_path), "rb") as wf:
        n_channels = wf.getnchannels()
        sampwidth = wf.getsampwidth()
        framerate = wf.getframerate()
        n_frames = wf.getnframes()
        raw = wf.readframes(n_frames)

    if sampwidth != 2:
        raise ValueError(f"Unsupported WAV sample width: {sampwidth * 8}-bit (expected 16-bit PCM)")

    samples = np.frombuffer(raw, dtype=np.int16).astype(np.float32) / 32768.0
    duration = n_frames / float(framerate) if framerate > 0 else 0.0

    if n_channels >= 2:
        samples = samples.reshape(-1, n_channels)
        left = samples[:, 0]
        right = samples[:, 1]
    else:
        left = samples
        right = np.zeros_like(samples)

    left_16k = resample_to_16k(left, framerate)
    right_16k = resample_to_16k(right, framerate)
    return left_16k, right_16k, duration


def resample_to_16k(audio: np.ndarray, src_sr: int) -> np.ndarray:
    if len(audio) == 0 or src_sr == TARGET_SR:
        return audio.astype(np.float32, copy=False)
    if src_sr == 48000:
        # Exact 3:1 integer decimation with light 3-tap box anti-aliasing
        n = (len(audio) // 3) * 3
        if n == 0:
            return np.zeros(0, dtype=np.float32)
        return audio[:n].reshape(-1, 3).mean(axis=1).astype(np.float32)

    out_len = max(1, int(round(len(audio) * TARGET_SR / float(src_sr))))
    x_old = np.linspace(0.0, 1.0, num=len(audio), endpoint=False)
    x_new = np.linspace(0.0, 1.0, num=out_len, endpoint=False)
    return np.interp(x_new, x_old, audio).astype(np.float32)


def clean_asr_text(text: str) -> str:
    # Strip any special <|...|> tags if emitted
    text = re.sub(r"<\|[^|]+\|>", "", text).strip()
    return text


def transcribe_channel(
    audio_16k: np.ndarray,
    speaker: str,
    recognizer,
    vad_path: Path,
) -> List[Utterance]:
    import sherpa_onnx

    if len(audio_16k) < TARGET_SR // 4:
        return []

    # Skip near-silent channels quickly
    peak = float(np.max(np.abs(audio_16k)))
    if peak < 0.005:
        return []

    vad_cfg = sherpa_onnx.VadModelConfig()
    vad_cfg.silero_vad.model = str(vad_path)
    vad_cfg.silero_vad.threshold = 0.45
    vad_cfg.silero_vad.min_silence_duration = 0.5
    vad_cfg.silero_vad.min_speech_duration = 0.25
    vad_cfg.silero_vad.max_speech_duration = 20.0
    vad_cfg.sample_rate = TARGET_SR

    window_size = vad_cfg.silero_vad.window_size  # 512 samples @ 16kHz
    vad = sherpa_onnx.VoiceActivityDetector(vad_cfg, buffer_size_in_seconds=60)

    utterances: List[Utterance] = []

    def drain_vad() -> None:
        while not vad.empty():
            seg = vad.front
            start_sec = seg.start / float(TARGET_SR)
            seg_samples = np.asarray(seg.samples, dtype=np.float32)
            end_sec = start_sec + len(seg_samples) / float(TARGET_SR)
            vad.pop()

            if len(seg_samples) < int(TARGET_SR * 0.2):
                continue

            stream = recognizer.create_stream()
            stream.accept_waveform(TARGET_SR, seg_samples)
            recognizer.decode_stream(stream)
            text = clean_asr_text(stream.result.text)
            if text:
                utterances.append(Utterance(start_sec, end_sec, speaker, text))

    idx = 0
    total = len(audio_16k)
    while idx + window_size <= total:
        vad.accept_waveform(audio_16k[idx : idx + window_size])
        idx += window_size
        drain_vad()

    if idx < total:
        tail = np.zeros(window_size, dtype=np.float32)
        tail[: total - idx] = audio_16k[idx:]
        vad.accept_waveform(tail)

    vad.flush()
    drain_vad()
    return utterances


def merge_utterances(items: List[Utterance]) -> List[Utterance]:
    items.sort(key=lambda u: u.start_sec)
    merged: List[Utterance] = []
    for u in items:
        if merged and merged[-1].speaker == u.speaker and (u.start_sec - merged[-1].end_sec) <= 1.2:
            prev = merged[-1]
            sep = "" if (prev.text and prev.text[-1] in "。！？，、；：.!?,;:") else " "
            merged[-1] = Utterance(prev.start_sec, max(prev.end_sec, u.end_sec), prev.speaker, prev.text + sep + u.text)
        else:
            merged.append(u)
    return merged


def fmt_ts(sec: float) -> str:
    sec_i = max(0, int(sec))
    h, rem = divmod(sec_i, 3600)
    m, s = divmod(rem, 60)
    return f"{h:02d}:{m:02d}:{s:02d}" if h > 0 else f"{m:02d}:{s:02d}"


def write_markdown(
    out_path: Path,
    app_name: str,
    contact: str,
    started_at: str,
    duration_sec: float,
    audio_link: str,
    utterances: List[Utterance],
    elapsed_sec: float,
) -> None:
    title = contact if (contact and contact != app_name) else app_name
    lines = [
        f"# {title} - 录音文字稿",
        "",
        f"- **来源软件**：{app_name}",
        f"- **开始时间**：{started_at}",
        f"- **录音时长**：{fmt_ts(duration_sec)}",
        f"- **录音文件**：[{audio_link}](./{audio_link})",
        f"- **本地模型**：SenseVoice-Small (int8, 离线转录耗时 {elapsed_sec:.1f}s)",
        "",
        "## 对话文字稿",
        "",
    ]

    if not utterances:
        lines.append("_（未检测到清晰语音内容）_")
    else:
        for u in utterances:
            lines.append(f"- **[{fmt_ts(u.start_sec)}] {u.speaker}**：{u.text}")

    lines.append("")
    out_path.write_text("\n".join(lines), encoding="utf-8")


def main() -> int:
    parser = argparse.ArgumentParser(description="Local dual-channel call & meeting transcriber (SenseVoice)")
    parser.add_argument("wav_path", nargs="?", help="Input stereo WAV file (Left=Me, Right=Remote)")
    parser.add_argument("--output", help="Output Markdown path")
    parser.add_argument("--app", default="微信通话", help="Source app display name")
    parser.add_argument("--contact", default="通话录音", help="Contact or meeting title")
    parser.add_argument("--started-at", default="", help="Call start timestamp string")
    parser.add_argument("--audio-link", default="", help="Relative audio filename for markdown link")
    parser.add_argument("--setup", action="store_true", help="Download local models and exit")
    args = parser.parse_args()

    try:
        import sherpa_onnx  # noqa: F401
    except ImportError:
        print("ERROR: sherpa-onnx is not installed. Run: pip install sherpa-onnx", file=sys.stderr)
        return 2

    model_path, tokens_path, vad_path = ensure_models()
    if args.setup:
        print(f"[setup] Models ready:\n  SenseVoice: {model_path}\n  VAD:        {vad_path}", flush=True)
        return 0

    if not args.wav_path:
        parser.error("wav_path is required unless --setup is specified")

    wav_path = Path(args.wav_path)
    if not wav_path.exists():
        print(f"ERROR: WAV file not found: {wav_path}", file=sys.stderr)
        return 1

    out_path = Path(args.output) if args.output else wav_path.with_suffix(".md")
    audio_link = args.audio_link or wav_path.name
    started_at = args.started_at or time.strftime("%Y-%m-%d %H:%M:%S")
    is_meeting = any(k in args.app for k in ("会议", "Zoom", "Teams", "Webex", "Discord", "Slack", "Meet"))
    remote_label = "参会者" if is_meeting else "对方"
    if args.contact and args.contact not in (args.app, "微信通话", "通话录音", "手动测试") and "_" in args.contact:
        # e.g. "微信通话_张三" -> if 1v1 call, use "张三"
        suffix = args.contact.split("_", 1)[1].strip()
        if suffix and not is_meeting:
            remote_label = suffix

    t0 = time.perf_counter()
    left_16k, right_16k, duration_sec = load_stereo_wav_16k(wav_path)

    import sherpa_onnx

    num_threads = max(2, min(8, (os.cpu_count() or 4) // 2))
    recognizer = sherpa_onnx.OfflineRecognizer.from_sense_voice(
        model=str(model_path),
        tokens=str(tokens_path),
        num_threads=num_threads,
        use_itn=True,
        language="auto",
        provider="cpu",
    )

    left_utts = transcribe_channel(left_16k, "我", recognizer, vad_path)
    right_utts = transcribe_channel(right_16k, remote_label, recognizer, vad_path)
    merged = merge_utterances(left_utts + right_utts)

    elapsed = time.perf_counter() - t0
    write_markdown(out_path, args.app, args.contact, started_at, duration_sec, audio_link, merged, elapsed)
    print(f"OK: {out_path} ({len(merged)} segments in {elapsed:.2f}s)", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
