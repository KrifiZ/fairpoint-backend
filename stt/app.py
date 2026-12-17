# Speech-to-text service (faster-whisper). One job at a time is enforced by the API's "stt" Hangfire queue.
import os
import tempfile
from typing import Annotated

from fastapi import FastAPI, File, Form, HTTPException, UploadFile
from faster_whisper import WhisperModel

app = FastAPI()
model = WhisperModel(os.getenv("WHISPER_MODEL", "small"), device="cpu", compute_type="int8")


@app.post("/transcribe")
async def transcribe(file: Annotated[UploadFile, File()], language: Annotated[str, Form()] = "auto"):
    fd, path = tempfile.mkstemp(suffix=".wav")
    with os.fdopen(fd, "wb") as f:
        f.write(await file.read())
    try:
        segments, info = model.transcribe(path, language=None if language == "auto" else language, word_timestamps=True)
        return {
            "language": info.language,
            "segments": [{"start": s.start, "end": s.end, "text": s.text} for s in segments],
        }
    finally:
        os.remove(path)


@app.post("/diarize")
async def diarize(file: Annotated[UploadFile, File()], speakers: int = 2):
    # TODO: pick the diarization model after the build-order benchmark (step 1 in the design).
    raise HTTPException(501, "not implemented")
