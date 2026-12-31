"""Сервис обучения новых голосов Piper по записям участников Discord.

Задания читаются из ``VOICE_TRAINING_DIR/jobs/*.json`` (их создаёт Discord-бот
командой ``/voice-train``), статусы пишутся в ``VOICE_TRAINING_DIR/status/*.json``.
Для каждого задания сервис:

1. находит записи нужного пользователя в ``VOICE_SAMPLES_DIR/session_*``;
2. вырезает фрагменты речи по паузам, приводит их к 22050 Гц mono;
3. распознаёт текст фрагментов через faster-whisper;
4. обучает голос Piper (``python -m piper_tts.train fit``);
5. экспортирует ONNX-модель и JSON-конфиг в ``TTS_MODELS_DIR``.
"""

from __future__ import annotations

import json
import logging
import math
import os
import re
import shutil
import subprocess
import sys
import time
import wave
import zipfile
from datetime import datetime, timezone
from pathlib import Path

SAMPLES_DIR = Path(os.environ.get("VOICE_SAMPLES_DIR", "/app/Data/voice-samples"))
TRAINING_DIR = Path(os.environ.get("VOICE_TRAINING_DIR", "/app/Data/voice-training"))
MODELS_DIR = Path(os.environ.get("TTS_MODELS_DIR", "/app/models"))
JOBS_DIR = TRAINING_DIR / "jobs"
STATUS_DIR = TRAINING_DIR / "status"
WORK_DIR = TRAINING_DIR / "work"
CANCEL_DIR = TRAINING_DIR / "cancel"

POLL_SECONDS = float(os.environ.get("TRAIN_POLL_SECONDS", "2"))
DEFAULT_EPOCHS = int(os.environ.get("TRAIN_DEFAULT_EPOCHS", "50"))
BATCH_SIZE = int(os.environ.get("TRAIN_BATCH_SIZE", "4"))
ASR_MODEL_NAME = os.environ.get("ASR_MODEL", "small")
ASR_LANGUAGE = os.environ.get("ASR_LANGUAGE", "ru") or None
ASR_DEVICE = os.environ.get("ASR_DEVICE", "cpu")
ASR_COMPUTE_TYPE = os.environ.get("ASR_COMPUTE_TYPE", "int8")
MIN_SPEECH_SECONDS = float(os.environ.get("TRAIN_MIN_SECONDS", "30"))
MAX_CHUNK_SECONDS = float(os.environ.get("TRAIN_MAX_CHUNK_SECONDS", "10"))
MIN_CHUNK_SECONDS = float(os.environ.get("TRAIN_MIN_CHUNK_SECONDS", "0.6"))
SILENCE_NOISE = os.environ.get("TRAIN_SILENCE_NOISE", "-40dB")
SILENCE_DURATION = os.environ.get("TRAIN_SILENCE_DURATION", "0.5")
SAMPLE_RATE = 22050
ESPEAK_VOICE = os.environ.get("TRAIN_ESPEAK_VOICE", "ru")
WARMSTART_CKPT = os.environ.get("TRAIN_WARMSTART_CKPT", "").strip()
TRAIN_TIMEOUT_HOURS = float(os.environ.get("TRAIN_TIMEOUT_HOURS", "12"))

LOG = logging.getLogger("voice-trainer")
_asr_model = None


def iso_now() -> str:
    return datetime.now(timezone.utc).isoformat()


def atomic_write_json(path: Path, payload: object) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_name(path.name + ".tmp")
    tmp.write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding="utf-8")
    os.replace(tmp, path)


def write_status(
    job: dict,
    state: str,
    message: str,
    *,
    progress: float | None = None,
    model_file: str | None = None,
    error: str | None = None,
    log_tail: str | None = None,
) -> None:
    payload = {
        "id": job["id"],
        "voiceId": job.get("voiceId", ""),
        "state": state,
        "message": message,
        "progress": progress,
        "modelFile": model_file,
        "error": error,
        "logTail": log_tail,
        "requestedBy": job.get("requestedBy"),
        "userId": job.get("userId"),
        "username": job.get("username"),
        "displayName": job.get("displayName"),
        "sessions": job.get("sessions") or [],
        "epochs": job.get("epochs"),
        "createdAt": job.get("createdAt"),
        "updatedAt": iso_now(),
    }
    atomic_write_json(STATUS_DIR / f"{job['id']}.json", payload)


class JobCancelled(Exception):
    """Задание отменено пользователем через /voice-train-cancel."""


def cancel_marker(job_id: str) -> Path:
    return CANCEL_DIR / f"{job_id}.cancel"


def is_cancel_requested(job_id: str) -> bool:
    return bool(job_id) and cancel_marker(job_id).is_file()


def clear_cancel_marker(job_id: str) -> None:
    if job_id:
        cancel_marker(job_id).unlink(missing_ok=True)


def check_cancelled(job: dict) -> None:
    job_id = str(job.get("id") or "").strip()
    if is_cancel_requested(job_id):
        raise JobCancelled(job_id)


def stop_process(process: subprocess.Popen) -> None:
    try:
        process.terminate()
        process.wait(timeout=5)
    except Exception:  # noqa: BLE001
        try:
            process.kill()
        except Exception:  # noqa: BLE001
            pass


def cleanup_stale_cancel_markers() -> None:
    if not CANCEL_DIR.is_dir():
        return
    for marker in CANCEL_DIR.glob("*.cancel"):
        job_id = marker.name[: -len(".cancel")]
        if job_id and not (JOBS_DIR / f"{job_id}.json").is_file():
            marker.unlink(missing_ok=True)


def tail_file(path: Path, lines: int = 25) -> str | None:
    try:
        content = path.read_text(encoding="utf-8", errors="replace").splitlines()
    except OSError:
        return None
    return "\n".join(content[-lines:]) if content else None


def sanitize_voice_id(value: str) -> str:
    cleaned = re.sub(r"[^a-z0-9_-]+", "", value.strip().lower())
    return cleaned[:32]


def find_user_audio(job: dict) -> list[Path]:
    user_id = str(job.get("userId") or "").strip()
    username = str(job.get("username") or "").strip().lower()
    allowed_sessions = {str(s) for s in (job.get("sessions") or []) if str(s).strip()}
    audio: list[Path] = []

    if not SAMPLES_DIR.is_dir():
        return audio

    for session_dir in sorted(p for p in SAMPLES_DIR.iterdir() if p.is_dir()):
        if allowed_sessions and session_dir.name not in allowed_sessions:
            continue
        metadata_path = session_dir / "session.json"
        if not metadata_path.is_file():
            continue
        try:
            metadata = json.loads(metadata_path.read_text(encoding="utf-8-sig"))
        except (OSError, ValueError) as exc:
            LOG.warning("Пропускаю %s: %s", metadata_path, exc)
            continue

        users = metadata.get("Users") or metadata.get("users") or []
        for user in users:
            recorded_id = str(user.get("UserId") or user.get("userId") or "").strip()
            recorded_name = str(user.get("Username") or user.get("username") or "").strip().lower()
            matches = (user_id and recorded_id == user_id) or (
                not user_id and username and recorded_name == username
            )
            if not matches:
                continue
            file_name = user.get("FileName") or user.get("fileName")
            if not file_name:
                continue
            safe_name = Path(str(file_name)).name
            if not safe_name or safe_name != str(file_name):
                continue
            path = session_dir / safe_name
            if path.is_file() and path.stat().st_size > 44:
                audio.append(path)
    return audio


def wav_duration(path: Path) -> float | None:
    try:
        with wave.open(str(path), "rb") as wav:
            rate = wav.getframerate()
            return wav.getnframes() / float(rate) if rate > 0 else None
    except (OSError, wave.Error):
        return None


def speech_intervals(source: Path, duration: float) -> list[tuple[float, float]]:
    """Возвращает интервалы речи: участки файла вне тишины по данным ffmpeg."""
    command = [
        "ffmpeg", "-hide_banner", "-nostats", "-i", str(source),
        "-af", f"silencedetect=noise={SILENCE_NOISE}:d={SILENCE_DURATION}",
        "-f", "null", "-",
    ]
    result = subprocess.run(command, capture_output=True, text=True, check=False)
    silences: list[tuple[float, float]] = []
    current_start: float | None = None
    for line in result.stderr.splitlines():
        start_match = re.search(r"silence_start:\s*([0-9.]+)", line)
        if start_match:
            current_start = float(start_match.group(1))
            continue
        end_match = re.search(r"silence_end:\s*([0-9.]+)", line)
        if end_match and current_start is not None:
            silences.append((current_start, float(end_match.group(1))))
            current_start = None
    if current_start is not None:
        silences.append((current_start, duration))

    intervals: list[tuple[float, float]] = []
    cursor = 0.0
    for start, end in sorted(silences):
        start = max(0.0, min(start, duration))
        end = max(0.0, min(end, duration))
        if start > cursor + MIN_CHUNK_SECONDS:
            intervals.append((cursor, start))
        cursor = max(cursor, end)
    if duration > cursor + MIN_CHUNK_SECONDS:
        intervals.append((cursor, duration))

    if not intervals and duration > MIN_CHUNK_SECONDS:
        # ffmpeg мог не найти пауз (или файл без тишины) — берём весь файл.
        intervals.append((0.0, duration))
    return intervals


def split_intervals(intervals: list[tuple[float, float]]) -> list[tuple[float, float]]:
    chunks: list[tuple[float, float]] = []
    for start, end in intervals:
        length = end - start
        if length < MIN_CHUNK_SECONDS:
            continue
        parts = max(1, math.ceil(length / MAX_CHUNK_SECONDS))
        part_length = length / parts
        for i in range(parts):
            chunk_start = start + i * part_length
            chunk_end = end if i == parts - 1 else chunk_start + part_length
            if chunk_end - chunk_start >= MIN_CHUNK_SECONDS:
                chunks.append((chunk_start, chunk_end))
    return chunks


def extract_chunks(
    sources: list[Path], wav_dir: Path, job: dict | None = None
) -> list[tuple[Path, float]]:
    wav_dir.mkdir(parents=True, exist_ok=True)
    # Недописанные при аварийном останове файлы не должны попасть в датасет.
    for stale in wav_dir.glob("*.part.wav"):
        stale.unlink(missing_ok=True)
    chunks: list[tuple[Path, float]] = []
    index = 0
    for source in sources:
        if job is not None:
            check_cancelled(job)
        duration = wav_duration(source)
        if not duration or duration < MIN_CHUNK_SECONDS:
            LOG.info("Пропускаю слишком короткую запись %s", source)
            continue
        intervals = speech_intervals(source, duration)
        for start, end in split_intervals(intervals):
            if job is not None:
                check_cancelled(job)
            index += 1
            target = wav_dir / f"utt_{index:04d}.wav"
            if target.is_file() and target.stat().st_size > 44:
                # Фрагмент уже вырезан до перезапуска — не тратим время на ffmpeg.
                chunks.append((target, end - start))
                continue
            tmp_target = wav_dir / f"utt_{index:04d}.part.wav"
            command = [
                "ffmpeg", "-y", "-hide_banner", "-loglevel", "error",
                "-i", str(source), "-ss", f"{start:.3f}", "-t", f"{end - start:.3f}",
                "-ac", "1", "-ar", str(SAMPLE_RATE), "-sample_fmt", "s16", str(tmp_target),
            ]
            result = subprocess.run(command, capture_output=True, text=True, check=False)
            if result.returncode != 0 or not tmp_target.is_file() or tmp_target.stat().st_size <= 44:
                LOG.warning("Не удалось вырезать фрагмент %s [%.1f–%.1f]: %s",
                            source, start, end, result.stderr.strip())
                tmp_target.unlink(missing_ok=True)
                continue
            os.replace(tmp_target, target)
            chunks.append((target, end - start))
    return chunks


def clean_transcript(text: str) -> str:
    text = re.sub(r"\s+", " ", text).strip()
    return text.replace("|", " ").strip()


def transcribe(path: Path) -> str:
    global _asr_model
    if _asr_model is None:
        from faster_whisper import WhisperModel

        LOG.info("Загружаю ASR-модель %s (%s/%s)", ASR_MODEL_NAME, ASR_DEVICE, ASR_COMPUTE_TYPE)
        _asr_model = WhisperModel(
            ASR_MODEL_NAME, device=ASR_DEVICE, compute_type=ASR_COMPUTE_TYPE
        )

    # Декодируем через ffmpeg в float32 PCM 16 кГц и передаём массив напрямую:
    # так не зависим от несовместимости faster-whisper с новыми версиями PyAV.
    import numpy as np

    result = subprocess.run(
        [
            "ffmpeg", "-nostdin", "-hide_banner", "-loglevel", "error",
            "-i", str(path), "-f", "f32le", "-ac", "1", "-ar", "16000", "-",
        ],
        capture_output=True,
        check=False,
    )
    if result.returncode != 0 or not result.stdout:
        detail = result.stderr.decode("utf-8", errors="replace").strip()
        raise RuntimeError(f"ffmpeg не смог декодировать {path.name}: {detail}")
    audio = np.frombuffer(result.stdout, dtype=np.float32)

    segments, _info = _asr_model.transcribe(
        audio, language=ASR_LANGUAGE, beam_size=1, vad_filter=True
    )
    return clean_transcript(" ".join(segment.text for segment in segments))


def load_existing_dataset(dataset_dir: Path, metadata_path: Path) -> tuple[Path, Path, float, int] | None:
    """Возвращает уже готовый датасет, если распознавание речи успело завершиться."""
    if not metadata_path.is_file():
        return None
    try:
        raw_lines = metadata_path.read_text(encoding="utf-8").splitlines()
    except OSError:
        return None
    wav_dir = dataset_dir / "wavs"
    total_seconds = 0.0
    count = 0
    for line in raw_lines:
        if "|" not in line:
            continue
        name, text = line.split("|", 1)
        wav = wav_dir / name.strip()
        duration = wav_duration(wav) if wav.is_file() else None
        if not text.strip() or not duration:
            return None
        total_seconds += duration
        count += 1
    if count == 0:
        return None
    return dataset_dir, metadata_path, total_seconds, count


def load_transcripts(path: Path) -> dict[str, str]:
    if not path.is_file():
        return {}
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return {}
    if not isinstance(data, dict):
        return {}
    return {str(key): str(value) for key, value in data.items()}


def build_dataset(job: dict, work: Path) -> tuple[Path, Path, float, int]:
    check_cancelled(job)
    write_status(job, "preparing", "Ищу записи пользователя и вырезаю фрагменты речи", progress=0.05)
    sources = find_user_audio(job)
    if not sources:
        raise RuntimeError(
            "Не найдено записей пользователя. Сначала проведите запись командой /voice-record."
        )

    dataset_dir = work / "dataset"
    wav_dir = dataset_dir / "wavs"
    metadata_path = dataset_dir / "metadata.csv"
    existing = load_existing_dataset(dataset_dir, metadata_path)
    if existing is not None:
        _, _, seconds, clips = existing
        LOG.info("Датасет %s уже готов: %d фрагментов, %.1f с речи", job["id"], clips, seconds)
        return existing

    dataset_dir.mkdir(parents=True, exist_ok=True)
    chunks = extract_chunks(sources, wav_dir, job)
    if not chunks:
        raise RuntimeError("В записях не удалось выделить фрагменты речи.")

    # Кэш распознанных фрагментов: после перезапуска не тратим время на ASR заново.
    transcripts_path = dataset_dir / "transcripts.json"
    transcripts = load_transcripts(transcripts_path)
    lines: list[str] = []
    total_seconds = 0.0
    for chunk_index, (chunk_path, duration) in enumerate(chunks, start=1):
        check_cancelled(job)
        name = chunk_path.name
        if name in transcripts:
            text = transcripts[name]
        else:
            progress = 0.1 + 0.4 * (chunk_index / len(chunks))
            write_status(
                job,
                "transcribing",
                f"Распознаю речь: фрагмент {chunk_index} из {len(chunks)}",
                progress=round(progress, 3),
            )
            try:
                text = transcribe(chunk_path)
            except Exception as exc:  # noqa: BLE001
                LOG.warning("Ошибка распознавания %s: %s", chunk_path, exc)
                text = ""
            check_cancelled(job)
            transcripts[name] = text
            atomic_write_json(transcripts_path, transcripts)
        if not text:
            chunk_path.unlink(missing_ok=True)
            continue
        lines.append(f"{name}|{text}")
        total_seconds += duration

    if not lines:
        raise RuntimeError("Не удалось распознать текст ни в одном фрагменте речи.")
    if total_seconds < MIN_SPEECH_SECONDS:
        raise RuntimeError(
            f"Слишком мало чистой речи: {total_seconds:.1f} с из {len(lines)} фрагментов, "
            f"нужно минимум {MIN_SPEECH_SECONDS:.0f} с. Запишите более длинную сессию."
        )

    metadata_path.write_text("\n".join(lines) + "\n", encoding="utf-8")
    return dataset_dir, metadata_path, total_seconds, len(lines)


def find_resume_checkpoint(lightning_dir: Path) -> Path | None:
    """Ищет самый свежий целый checkpoint Lightning для продолжения обучения."""
    if not lightning_dir.is_dir():
        return None
    candidates = [p for p in lightning_dir.rglob("*.ckpt") if p.is_file()]
    candidates.sort(key=lambda p: p.stat().st_mtime, reverse=True)
    for candidate in candidates:
        try:
            with zipfile.ZipFile(candidate) as archive:
                if archive.namelist():
                    return candidate
        except (OSError, zipfile.BadZipFile):
            LOG.warning("Пропускаю повреждённый checkpoint %s", candidate)
    return None


def training_done_file(work: Path) -> Path:
    return work / "training-done.json"


def read_training_done(work: Path) -> Path | None:
    marker = training_done_file(work)
    if not marker.is_file():
        return None
    try:
        data = json.loads(marker.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None
    relative = str(data.get("checkpoint") or "") if isinstance(data, dict) else ""
    if not relative:
        return None
    checkpoint = work / relative
    return checkpoint if checkpoint.is_file() else None


def run_training(job: dict, work: Path, dataset_dir: Path, metadata_path: Path) -> Path:
    check_cancelled(job)
    voice_id = job["voiceId"]
    epochs = int(job.get("epochs") or DEFAULT_EPOCHS)
    cache_dir = work / "cache"
    config_path = work / "voice.json"
    log_path = work / "train.log"

    done_checkpoint = read_training_done(work)
    if done_checkpoint is not None:
        if not config_path.is_file():
            raise RuntimeError("Обучение завершилось, но JSON-конфиг голоса не найден.")
        LOG.info("Обучение %s уже завершено, checkpoint %s", job["id"], done_checkpoint)
        return done_checkpoint

    command = [
        sys.executable, "-m", "piper_tts.train", "fit",
        "--data.voice_name", voice_id,
        "--data.csv_path", str(metadata_path),
        "--data.audio_dir", str(dataset_dir / "wavs"),
        "--model.sample_rate", str(SAMPLE_RATE),
        "--data.espeak_voice", ESPEAK_VOICE,
        "--data.cache_dir", str(cache_dir),
        "--data.config_path", str(config_path),
        "--data.batch_size", str(BATCH_SIZE),
        "--trainer.max_epochs", str(epochs),
        "--trainer.default_root_dir", str(work / "lightning"),
    ]
    if WARMSTART_CKPT:
        warmstart = Path(WARMSTART_CKPT)
        if warmstart.suffix.lower() != ".ckpt":
            raise RuntimeError(
                f"TRAIN_WARMSTART_CKPT={WARMSTART_CKPT}: для тёплого старта нужен "
                "checkpoint обучения .ckpt; ONNX-модель подходит только для синтеза."
            )
        if not warmstart.is_file():
            raise RuntimeError(f"Файл TRAIN_WARMSTART_CKPT не найден: {WARMSTART_CKPT}")
        command += ["--model.warmstart_ckpt", str(warmstart)]
        LOG.info("Тёплый старт из %s", warmstart)
    else:
        LOG.warning(
            "TRAIN_WARMSTART_CKPT не задан: обучение идёт с нуля, качество и скорость "
            "будут значительно хуже, чем при fine-tune из checkpoint .ckpt."
        )

    resume_checkpoint = find_resume_checkpoint(work / "lightning")
    if resume_checkpoint is not None:
        command += ["--ckpt_path", str(resume_checkpoint)]
        LOG.info("Продолжаю обучение с checkpoint %s", resume_checkpoint)
        message = f"Продолжаю обучение голоса «{voice_id}»: эпох {epochs}"
    else:
        message = f"Обучаю голос «{voice_id}»: эпох {epochs}"
    write_status(job, "training", message, progress=0.5)
    LOG.info("Запуск обучения: %s", " ".join(command))

    env = os.environ.copy()
    env["PYTHONUNBUFFERED"] = "1"
    started = time.monotonic()
    deadline = started + TRAIN_TIMEOUT_HOURS * 3600
    mode = "a" if resume_checkpoint is not None else "w"
    with log_path.open(mode, encoding="utf-8", errors="replace") as log_file:
        if resume_checkpoint is not None:
            log_file.write(f"\n--- Продолжение обучения {iso_now()} с {resume_checkpoint} ---\n")
            log_file.flush()
        process = subprocess.Popen(
            command, cwd=str(work), stdout=log_file, stderr=subprocess.STDOUT, env=env
        )
        last_update = 0.0
        while process.poll() is None:
            time.sleep(2)
            if is_cancel_requested(str(job["id"])):
                stop_process(process)
                raise JobCancelled(str(job["id"]))
            now = time.monotonic()
            if now > deadline:
                stop_process(process)
                raise RuntimeError(f"Обучение превысило лимит {TRAIN_TIMEOUT_HOURS:g} ч.")
            if now - last_update >= 30:
                last_update = now
                elapsed = now - started
                last_line = (tail_file(log_path, 1) or "").strip()
                write_status(
                    job,
                    "training",
                    f"Обучение идёт ({elapsed / 60:.0f} мин): {last_line[:160]}",
                    progress=0.5,
                    log_tail=tail_file(log_path, 5),
                )
        if is_cancel_requested(str(job["id"])):
            raise JobCancelled(str(job["id"]))
        if process.returncode != 0:
            raise RuntimeError(
                f"piper_tts.train завершился с кодом {process.returncode}: "
                f"{tail_file(log_path, 5) or 'нет вывода'}"
            )

    check_cancelled(job)
    checkpoints = sorted(work.rglob("*.ckpt"), key=lambda p: p.stat().st_mtime)
    if not checkpoints:
        raise RuntimeError("Обучение завершилось, но checkpoint .ckpt не найден.")
    if not config_path.is_file():
        raise RuntimeError("Обучение не создало JSON-конфиг голоса.")
    checkpoint = checkpoints[-1]
    atomic_write_json(
        training_done_file(work),
        {"checkpoint": checkpoint.relative_to(work).as_posix(), "finishedAt": iso_now()},
    )
    return checkpoint


def export_voice(job: dict, work: Path, checkpoint: Path) -> str:
    check_cancelled(job)
    voice_id = job["voiceId"]
    model_name = f"ru_RU-{voice_id}-medium.onnx"
    export_path = work / model_name
    log_path = work / "export.log"

    write_status(job, "exporting", "Экспортирую модель в ONNX", progress=0.9)
    command = [
        sys.executable, "-m", "piper_tts.train.export_onnx",
        "--checkpoint", str(checkpoint),
        "--output-file", str(export_path),
    ]
    with log_path.open("w", encoding="utf-8", errors="replace") as log_file:
        process = subprocess.Popen(
            command, cwd=str(work), stdout=log_file, stderr=subprocess.STDOUT
        )
        while process.poll() is None:
            time.sleep(1)
            if is_cancel_requested(str(job["id"])):
                stop_process(process)
                raise JobCancelled(str(job["id"]))
    if is_cancel_requested(str(job["id"])):
        raise JobCancelled(str(job["id"]))
    if process.returncode != 0 or not export_path.is_file():
        raise RuntimeError(
            f"Экспорт ONNX завершился с кодом {process.returncode}: "
            f"{tail_file(log_path, 5) or 'нет вывода'}"
        )

    check_cancelled(job)
    MODELS_DIR.mkdir(parents=True, exist_ok=True)
    target_onnx = MODELS_DIR / model_name
    tmp_onnx = MODELS_DIR / (model_name + ".tmp")
    shutil.copy2(export_path, tmp_onnx)
    os.replace(tmp_onnx, target_onnx)

    config_source = work / "voice.json"
    target_config = MODELS_DIR / (model_name + ".json")
    tmp_config = MODELS_DIR / (model_name + ".json.tmp")
    shutil.copy2(config_source, tmp_config)
    os.replace(tmp_config, target_config)
    return model_name


def process_job(job: dict) -> None:
    job_id = str(job.get("id") or "").strip()
    voice_id = sanitize_voice_id(str(job.get("voiceId") or ""))
    if not job_id or not voice_id:
        LOG.error("Некорректное задание: %s", job)
        return
    job["id"] = job_id
    job["voiceId"] = voice_id
    work = WORK_DIR / job_id
    if is_cancel_requested(job_id):
        write_status(job, "cancelled", "Задание отменено до начала обучения.", progress=0.0)
        clear_cancel_marker(job_id)
        shutil.rmtree(work, ignore_errors=True)
        LOG.info("Задание %s отменено до начала обучения", job_id)
        return
    resuming = (work / "dataset").exists() or (work / "lightning").exists()
    work.mkdir(parents=True, exist_ok=True)
    write_status(job, "queued", "Задание принято в работу", progress=0.0)
    LOG.info(
        "Задание %s: голос=%s, пользователь=%s%s",
        job_id, voice_id, job.get("userId"),
        " (продолжаю с сохранённого состояния)" if resuming else "",
    )

    try:
        dataset_dir, metadata_path, seconds, clips = build_dataset(job, work)
        LOG.info("Датасет %s: %d фрагментов, %.1f с речи", job_id, clips, seconds)
        checkpoint = run_training(job, work, dataset_dir, metadata_path)
        model_name = export_voice(job, work, checkpoint)
        check_cancelled(job)
        write_status(
            job,
            "completed",
            f"Голос обучен: {model_name} ({clips} фрагментов, {seconds:.0f} с речи)",
            progress=1.0,
            model_file=model_name,
        )
        LOG.info("Задание %s завершено: %s", job_id, model_name)
    except JobCancelled:
        LOG.info("Задание %s отменено пользователем", job_id)
        write_status(job, "cancelled", "Обучение отменено пользователем.", progress=0.0)
        shutil.rmtree(work, ignore_errors=True)
    except Exception as exc:  # noqa: BLE001
        LOG.exception("Задание %s завершилось ошибкой", job_id)
        write_status(
            job,
            "failed",
            f"Ошибка обучения: {exc}",
            error=str(exc),
            log_tail=tail_file(work / "train.log", 15) or tail_file(work / "export.log", 15),
        )
    finally:
        clear_cancel_marker(job_id)


def main() -> int:
    logging.basicConfig(
        level=os.environ.get("LOG_LEVEL", "INFO").upper(),
        format="%(asctime)s %(levelname)s %(name)s: %(message)s",
        datefmt="%d.%m.%Y %H:%M:%S",
    )
    JOBS_DIR.mkdir(parents=True, exist_ok=True)
    STATUS_DIR.mkdir(parents=True, exist_ok=True)
    WORK_DIR.mkdir(parents=True, exist_ok=True)
    CANCEL_DIR.mkdir(parents=True, exist_ok=True)
    MODELS_DIR.mkdir(parents=True, exist_ok=True)
    LOG.info(
        "voice-trainer запущен: samples=%s, jobs=%s, models=%s, asr=%s",
        SAMPLES_DIR, JOBS_DIR, MODELS_DIR, ASR_MODEL_NAME,
    )

    try:
        while True:
            cleanup_stale_cancel_markers()
            for job_path in sorted(JOBS_DIR.glob("*.json")):
                if job_path.name.endswith(".tmp"):
                    continue
                try:
                    job = json.loads(job_path.read_text(encoding="utf-8-sig"))
                except FileNotFoundError:
                    # Задание отменили и удалили из очереди, пока шло предыдущее.
                    continue
                except (OSError, ValueError) as exc:
                    LOG.error("Не удалось прочитать задание %s: %s", job_path, exc)
                    job_path.unlink(missing_ok=True)
                    continue
                try:
                    process_job(job)
                except KeyboardInterrupt:
                    raise
                except Exception:  # noqa: BLE001
                    LOG.exception("Не удалось обработать задание %s", job_path)
                else:
                    # Задание удаляется только после штатного завершения (completed
                    # или failed). При аварийном останове файл остаётся в очереди,
                    # и после перезапуска работа продолжится с сохранённых файлов.
                    job_path.unlink(missing_ok=True)
            time.sleep(POLL_SECONDS)
    except KeyboardInterrupt:
        LOG.info("Остановка voice-trainer")
        return 0


if __name__ == "__main__":
    raise SystemExit(main())
