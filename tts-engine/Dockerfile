FROM python:3.12-slim

ENV PYTHONUNBUFFERED=1 \
    TTS_MODELS_DIR=/app/models \
    TTS_DEFAULT_VOICE=ru_RU-denis-medium.onnx \
    PORT=5000

RUN pip install --no-cache-dir piper-tts==1.9.2

WORKDIR /app
COPY tts-engine/server.py /app/server.py

EXPOSE 5000

CMD ["python", "/app/server.py"]
