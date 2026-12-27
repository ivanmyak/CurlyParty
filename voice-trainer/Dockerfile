FROM python:3.12-slim

ENV PYTHONUNBUFFERED=1 \
    VOICE_SAMPLES_DIR=/app/Data/voice-samples \
    VOICE_TRAINING_DIR=/app/Data/voice-training \
    TTS_MODELS_DIR=/app/models

RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg build-essential cmake ninja-build git \
    && rm -rf /var/lib/apt/lists/*

# CPU-сборка torch и faster-whisper.
# torch закреплён на 2.15.0 (как в CI piper1-gpl): в 2.16 убран публичный
# torch.jit.script, на который опирается train/vits/commons.py.
RUN pip install --no-cache-dir --index-url https://download.pytorch.org/whl/cpu "torch==2.15.0" \
    && pip install --no-cache-dir faster-whisper

# Исходники piper1-gpl: для обучения нужны собранные espeakbridge и
# monotonic_align, которых нет в wheel. build_ext --inplace нужен, чтобы
# espeakbridge.so оказался рядом с исходниками editable-установки.
RUN git clone --depth 1 --branch v1.9.2 https://github.com/OHF-Voice/piper1-gpl.git /opt/piper1-gpl \
    && cd /opt/piper1-gpl \
    && pip install --no-cache-dir -e '.[train]' \
    && python setup.py build_ext --inplace \
    && bash build_monotonic_align.sh

WORKDIR /app
COPY voice-trainer/trainer.py /app/trainer.py

CMD ["python", "/app/trainer.py"]
