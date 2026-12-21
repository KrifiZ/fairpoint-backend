# python diar.py <embedding.onnx> [recording ...] -> one JSON line per recording (default: pl en).
# accuracy: share of reference speech time given to the right person (clusters mapped to A/B the best way round).
# wrong_turns: reference turns whose majority speaker comes out wrong.
import json
import sys
import time
import wave

import numpy as np
import sherpa_onnx

emb = sys.argv[1]
config = sherpa_onnx.OfflineSpeakerDiarizationConfig(
    segmentation=sherpa_onnx.OfflineSpeakerSegmentationModelConfig(
        pyannote=sherpa_onnx.OfflineSpeakerSegmentationPyannoteModelConfig(model="/models/sherpa-onnx-pyannote-segmentation-3-0/model.onnx"),
        num_threads=4,
    ),
    embedding=sherpa_onnx.SpeakerEmbeddingExtractorConfig(model=f"/models/{emb}", num_threads=4),
    clustering=sherpa_onnx.FastClusteringConfig(num_clusters=2),
    min_duration_on=0.3,
    min_duration_off=0.5,
)
assert config.validate()
sd = sherpa_onnx.OfflineSpeakerDiarization(config)

def overlap(a0, a1, b0, b1):
    return max(0.0, min(a1, b1) - max(a0, b0))

for lang in sys.argv[2:] or ["pl", "en"]:
    with wave.open(f"/bench/{lang}.wav") as w:
        audio = np.frombuffer(w.readframes(w.getnframes()), dtype=np.int16).astype(np.float32) / 32768
    with open(f"/bench/{lang}.json", encoding="utf-8") as f:
        ref = json.load(f)
    t0 = time.time()
    segs = sd.process(audio).sort_by_start_time()
    took = time.time() - t0
    segs = [(s.start, s.end, s.speaker) for s in segs]
    best = None
    for mapping in ({0: "A", 1: "B"}, {0: "B", 1: "A"}):
        right = sum(overlap(t["start"], t["end"], s0, s1) for t in ref for s0, s1, sp in segs if mapping.get(sp) == t["speaker"])
        wrong_turns = 0
        for t in ref:
            got = {}
            for s0, s1, sp in segs:
                got[mapping.get(sp)] = got.get(mapping.get(sp), 0) + overlap(t["start"], t["end"], s0, s1)
            if max(got, key=got.get, default=None) != t["speaker"]:
                wrong_turns += 1
        if best is None or right > best[0]:
            best = (right, wrong_turns)
    speech = sum(t["end"] - t["start"] for t in ref)
    print(json.dumps({"embedding": emb, "lang": lang, "took_s": round(took, 1), "rtf": round(took / (len(audio) / 16000), 3),
                      "accuracy": round(best[0] / speech, 3), "wrong_turns": f"{best[1]}/{len(ref)}", "segments": len(segs)}), flush=True)
