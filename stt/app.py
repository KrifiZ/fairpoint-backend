# Speech-to-text service: faster-whisper for words, sherpa-onnx for who spoke when.
# One job at a time is enforced by the API's "stt" Hangfire queue. Endpoints are plain `def`, so FastAPI runs them
# in a thread and /health stays responsive during a long transcription.
# The API sends 16 kHz mono 16-bit WAV (ffmpeg output); see docs/benchmarks.md for the model choice.
import os
import shutil
import tempfile
import wave
from typing import Annotated

import numpy as np
import sherpa_onnx
from fastapi import FastAPI, File, Form, HTTPException, UploadFile
from faster_whisper import WhisperModel

MODELS = os.getenv("DIARIZATION_MODELS", "/models")
THREADS = os.cpu_count() or 1  # sherpa-onnx uses one thread unless told; jobs run one at a time, so take them all

app = FastAPI()
whisper = WhisperModel(os.getenv("WHISPER_MODEL", "small"), device="cpu", compute_type="int8")

_config = sherpa_onnx.OfflineSpeakerDiarizationConfig(
    segmentation=sherpa_onnx.OfflineSpeakerSegmentationModelConfig(
        pyannote=sherpa_onnx.OfflineSpeakerSegmentationPyannoteModelConfig(model=f"{MODELS}/segmentation.onnx"),
        num_threads=THREADS,
    ),
    embedding=sherpa_onnx.SpeakerEmbeddingExtractorConfig(model=f"{MODELS}/embedding.onnx", num_threads=THREADS),
    # FairPoint always judges two people, so clustering is told the count instead of guessing it.
    clustering=sherpa_onnx.FastClusteringConfig(num_clusters=2),
    min_duration_on=0.3,
    min_duration_off=0.5,
)
if not _config.validate():
    raise RuntimeError(f"diarization models missing in {MODELS}")
diarizer = sherpa_onnx.OfflineSpeakerDiarization(_config)


def _save(file: UploadFile) -> str:
    # Streamed to disk: an hour of audio is over 100 MB.
    fd, path = tempfile.mkstemp(suffix=".wav")
    with os.fdopen(fd, "wb") as f:
        shutil.copyfileobj(file.file, f)
    return path


@app.get("/health")
def health():
    return {"ok": True}


@app.post("/transcribe")
def transcribe(file: Annotated[UploadFile, File()], language: Annotated[str, Form()] = "auto"):
    path = _save(file)
    try:
        # vad_filter skips silence, which real recordings have plenty of.
        segments, info = whisper.transcribe(path, language=None if language == "auto" else language, word_timestamps=True, vad_filter=True)
        words = [{"start": w.start, "end": w.end, "word": w.word} for s in segments for w in s.words or []]
        return {"language": info.language, "duration": info.duration, "words": words}
    finally:
        os.remove(path)


@app.post("/diarize")
def diarize(file: Annotated[UploadFile, File()], speakers: int = 2):
    if speakers != 2:
        raise HTTPException(400, "only 2 speakers are supported")
    path = _save(file)
    try:
        with wave.open(path) as w:
            if (w.getframerate(), w.getnchannels(), w.getsampwidth()) != (diarizer.sample_rate, 1, 2):
                raise HTTPException(400, f"expected {diarizer.sample_rate} Hz mono 16-bit WAV")
            audio = np.frombuffer(w.readframes(w.getnframes()), dtype=np.int16).astype(np.float32) / 32768
        return [{"start": s.start, "end": s.end, "speaker": s.speaker} for s in diarizer.process(audio).sort_by_start_time()]
    finally:
        os.remove(path)
