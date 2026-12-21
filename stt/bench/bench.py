# Runs inside the stt image on the server: python bench.py <model> -> one JSON line per language.
# RTF = processing seconds / audio seconds (below 1 is faster than real time). WER against the known script.
import json
import re
import resource
import sys
import time
import wave

from faster_whisper import WhisperModel


def words(s):
    return re.sub(r"[^\w\s]", " ", s.lower()).split()

def wer(ref, hyp):
    r, h = words(ref), words(hyp)
    d = list(range(len(h) + 1))
    for i in range(1, len(r) + 1):
        prev, d[0] = d[0], i
        for j in range(1, len(h) + 1):
            prev, d[j] = d[j], min(d[j] + 1, d[j - 1] + 1, prev + (r[i - 1] != h[j - 1]))
    return d[len(h)] / len(r)

name = sys.argv[1]
t0 = time.time()
model = WhisperModel(name, device="cpu", compute_type="int8")
load = time.time() - t0
for lang in ["pl", "en"]:
    with wave.open(f"/bench/{lang}.wav") as w:
        audio = w.getnframes() / w.getframerate()
    with open(f"/bench/{lang}.json", encoding="utf-8") as f:
        ref = " ".join(t["text"] for t in json.load(f))
    t0 = time.time()
    segments, info = model.transcribe(f"/bench/{lang}.wav", word_timestamps=True)
    text = " ".join(s.text for s in segments)  # the generator does the work here
    took = time.time() - t0
    print(json.dumps({"model": name, "lang": lang, "detected": info.language, "audio_s": round(audio), "took_s": round(took),
                      "rtf": round(took / audio, 2), "wer": round(wer(ref, text), 3), "load_s": round(load),
                      "peak_mb": resource.getrusage(resource.RUSAGE_SELF).ru_maxrss // 1024}), flush=True)
