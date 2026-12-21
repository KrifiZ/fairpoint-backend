FROM python:3.12-slim
WORKDIR /app
# av stays on 18: 19.0 dropped the metadata_errors argument that faster-whisper 1.2.1 still passes, and every
# transcription failed on import of the audio.
RUN pip install --no-cache-dir fastapi==0.115.12 uvicorn==0.34.2 python-multipart==0.0.20 \
    faster-whisper==1.2.1 av==18.1.1 sherpa-onnx==2.0.4

# Diarization models, chosen in docs/benchmarks.md, checked against their hashes.
ARG RELEASES=https://github.com/k2-fsa/sherpa-onnx/releases/download
ADD --checksum=sha256:ad4a1802485d8b34c722d2a9d04249662f2ece5d28a7a039063ca22f515a789e \
    ${RELEASES}/speaker-recongition-models/nemo_en_titanet_small.onnx /models/embedding.onnx
ADD --checksum=sha256:24615ee884c897d9d2ba09bb4d30da6bb1b15e685065962db5b02e76e4996488 \
    ${RELEASES}/speaker-segmentation-models/sherpa-onnx-pyannote-segmentation-3-0.tar.bz2 /tmp/segmentation.tar.bz2
RUN python -c "import tarfile; tarfile.open('/tmp/segmentation.tar.bz2').extract('sherpa-onnx-pyannote-segmentation-3-0/model.onnx', '/tmp', filter='data')" \
 && mv /tmp/sherpa-onnx-pyannote-segmentation-3-0/model.onnx /models/segmentation.onnx && rm -rf /tmp/*

# base: the largest model that stays under real time on the Pi (docs/benchmarks.md). Downloaded on first use
# into the models volume.
ENV WHISPER_MODEL=base
COPY app.py .
CMD ["uvicorn", "app:app", "--host", "0.0.0.0", "--port", "8000"]
