# Joins the per-line WAVs from tts.ps1 into one 16 kHz mono file with short pauses, and writes the reference
# (who said what, when) next to it.
#   python build.py <dialog> <wav dir> <out name> [--pitch-b 0.82] [--phone]
# --pitch-b lowers speaker B's voice (English uses one voice for both, so B is pitched down to differ).
# --phone squeezes the result to an 8 kHz telephone band with some hiss, like a call recorded on a phone.
import argparse
import json
import pathlib
import subprocess
import wave

ap = argparse.ArgumentParser()
ap.add_argument("dialog")
ap.add_argument("wavs")
ap.add_argument("out")
ap.add_argument("--pitch-b", type=float)
ap.add_argument("--phone", action="store_true")
a = ap.parse_args()

root = pathlib.Path(__file__).parent
lines = [line.split("|", 1) for line in (root / f"dialog-{a.dialog}.txt").read_text(encoding="utf-8").splitlines() if line.strip()]
pcm, turns, t = bytearray(), [], 0.0
pause = bytes(int(16000 * 0.45) * 2)
for i, (who, text) in enumerate(lines):
    af = "aresample=16000"
    if a.pitch_b and who == "B":
        af += f",asetrate=16000*{a.pitch_b},aresample=16000,atempo={1 / a.pitch_b:.4f}"
    src = root / a.wavs / f"{i:03d}{who}.wav"
    raw = subprocess.run(["ffmpeg", "-v", "error", "-i", str(src), "-af", af, "-ac", "1", "-f", "s16le", "-"], capture_output=True, check=True).stdout
    dur = len(raw) / 32000
    turns.append({"start": round(t, 2), "end": round(t + dur, 2), "speaker": who, "text": text})
    pcm += raw + pause
    t += dur + 0.45

out = root / f"{a.out}.wav"
with wave.open(str(out), "wb") as w:
    w.setnchannels(1)
    w.setsampwidth(2)
    w.setframerate(16000)
    w.writeframes(bytes(pcm))
if a.phone:
    phone = root / f"{a.out}.phone.wav"
    subprocess.run(["ffmpeg", "-v", "error", "-y", "-i", str(out), "-filter_complex",
                    "highpass=f=300,lowpass=f=3400,aresample=8000,aresample=16000[v];anoisesrc=a=0.006:c=pink:r=16000[n];[v][n]amix=inputs=2:duration=first:normalize=0",
                    "-ac", "1", str(phone)], check=True)
    phone.replace(out)
(root / f"{a.out}.json").write_text(json.dumps(turns, ensure_ascii=False, indent=1), encoding="utf-8")
print(a.out, f"{t / 60:.1f} min", len(turns), "turns")
