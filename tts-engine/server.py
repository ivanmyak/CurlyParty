"""HTTP-обёртка над Piper TTS с выбором голоса.

GET /?text=...&voice=ru_RU-denis-medium.onnx — возвращает WAV.
GET /health и GET /voices — служебная информация.
"""

from __future__ import annotations

import io
import json
import os
import threading
import wave
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlparse

from piper_tts import PiperVoice

MODELS_DIR = os.environ.get("TTS_MODELS_DIR", "/app/models")
DEFAULT_VOICE = os.environ.get("TTS_DEFAULT_VOICE", "ru_RU-denis-medium.onnx")
PORT = int(os.environ.get("PORT", "5000"))
MAX_TEXT_LENGTH = int(os.environ.get("TTS_MAX_TEXT_LENGTH", "2000"))

_voices: dict[str, PiperVoice] = {}
_cache_lock = threading.Lock()
_synth_lock = threading.Lock()


def available_models() -> list[str]:
    if not os.path.isdir(MODELS_DIR):
        return []
    return sorted(
        name
        for name in os.listdir(MODELS_DIR)
        if name.endswith(".onnx") and os.path.isfile(os.path.join(MODELS_DIR, name))
    )


def resolve_model(requested: str | None) -> str:
    name = (requested or "").strip()
    if not name:
        name = DEFAULT_VOICE

    # Не позволяем выйти за пределы каталога моделей.
    name = os.path.basename(name)
    if not name.endswith(".onnx"):
        name = f"{name}.onnx"

    path = os.path.join(MODELS_DIR, name)
    if not os.path.isfile(path):
        raise FileNotFoundError(f"Модель голоса не найдена: {name}")
    return name


def get_voice(model: str) -> PiperVoice:
    with _cache_lock:
        voice = _voices.get(model)
        if voice is None:
            path = os.path.join(MODELS_DIR, model)
            voice = PiperVoice.load(path)
            _voices[model] = voice
        return voice


def synthesize(text: str, model: str) -> bytes:
    voice = get_voice(model)
    buffer = io.BytesIO()
    # onnxruntime-сессия не гарантирует потокобезопасность — сериализуем синтез.
    with _synth_lock:
        with wave.open(buffer, "wb") as wav_file:
            voice.synthesize_wav(text, wav_file)
    return buffer.getvalue()


class Handler(BaseHTTPRequestHandler):
    server_version = "CurlyPartyTTS/1.0"

    def log_message(self, format: str, *args: object) -> None:  # noqa: A002
        return

    def _send_json(self, status: int, payload: object) -> None:
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self) -> None:  # noqa: N802
        parsed = urlparse(self.path)
        path = parsed.path.rstrip("/") or "/"

        if path == "/health":
            models = available_models()
            self._send_json(
                200,
                {
                    "status": "ok" if models else "no_models",
                    "defaultVoice": DEFAULT_VOICE,
                    "voices": models,
                },
            )
            return

        if path == "/voices":
            self._send_json(200, {"defaultVoice": DEFAULT_VOICE, "voices": available_models()})
            return

        if path not in ("/", "/synthesize"):
            self._send_json(404, {"error": "not found"})
            return

        query = parse_qs(parsed.query)
        text = (query.get("text") or [""])[0].strip()
        if not text:
            self._send_json(400, {"error": "parameter 'text' is required"})
            return

        if len(text) > MAX_TEXT_LENGTH:
            self._send_json(400, {"error": f"text is too long (max {MAX_TEXT_LENGTH})"})
            return

        voice = (query.get("voice") or [None])[0]
        try:
            model = resolve_model(voice)
        except FileNotFoundError as exc:
            self._send_json(404, {"error": str(exc)})
            return

        try:
            wav_bytes = synthesize(text, model)
        except Exception as exc:  # noqa: BLE001
            self._send_json(500, {"error": str(exc)})
            return

        self.send_response(200)
        self.send_header("Content-Type", "audio/wav")
        self.send_header("Content-Length", str(len(wav_bytes)))
        self.send_header("X-Voice-Model", model)
        self.end_headers()
        self.wfile.write(wav_bytes)


if __name__ == "__main__":
    server = ThreadingHTTPServer(("0.0.0.0", PORT), Handler)
    print(f"TTS engine listening on :{PORT}, models={MODELS_DIR}, default={DEFAULT_VOICE}", flush=True)
    server.serve_forever()
