# CurlyParty

Решение с Discord- и Telegram-ботами, сервисом идентификации аккаунтов и
сервисом синтеза речи. Проекты лежат в корне решения, без промежуточной папки
`src`.

## Архитектура

```
Discord ──┐
          ├──► DiscordBot ───┐
Telegram ─┘                  │
                             ├──► RabbitMQ (curlybot.events)
                             │        │
                             │        ├──► SpeechService ──► TTS-движок (piper)
                             │        │         └──► WAV/OGG на общем volume
                             │        │
                             │        └──► IdentityService ──► PostgreSQL
                             │
                             └── HTTP ──► IdentityService
```

### Проекты

| Проект | Назначение |
| --- | --- |
| `CurlyBot.Contracts` | DTO, интеграционные события, топология RabbitMQ, общие модели |
| `CurlyBot.Messaging` | Тонкая обёртка над `RabbitMQ.Client`: publisher, consumer, DLQ |
| `CurlyBot.Clients` | HTTP-клиент IdentityService и клиент TTS через RabbitMQ |
| `CurlyBot.DiscordBot` | Discord-бот: `/talk`, голосовые каналы, DM, связки аккаунтов |
| `CurlyBot.TelegramBot` | Telegram-бот: `/talk` в ЛС и группах, голосовые сообщения, связки |
| `CurlyBot.IdentityService` | Аккаунты, поиск пользователей, связки, HTTP API |
| `CurlyBot.SpeechService` | Синтез речи через TTS-движок (`tts-engine`), кэш WAV/OGG |

`voice-trainer/` — Python-сервис обучения новых голосов Piper по записям
Discord-бота; запускается профилем compose `training` по требованию.

`CurlyBot.Domain` больше не используется: его контракты перенесены в
`CurlyBot.Contracts`.

Для голосового DAVE-шифрования в `CurlyBot.DiscordBot` закреплена ночная сборка
Discord.Net с исправлением проверки MLS welcome/proposal (`RestoreAdditionalProjectSources`
указывает на `baget.discordnet.dev`), а в `CurlyBot.DiscordBot/libs/libdave.so`
лежит нативная библиотека libdave v1.2.2 — её C-API должен совпадать с
биндингами выбранной сборки Discord.Net (в v1.3.0 API распознавания
пользователей изменился, поэтому обновлять версии нужно только вместе).

## Быстрый запуск

1. Скопируйте шаблон и заполните токены:

   ```powershell
   Copy-Item env.example env.env
   ```

   - `DiscordToken` — токен Discord-бота;
   - `TelegramToken` — токен Telegram-бота;
   - при необходимости `Telegram__AdminUserIds__0` — Telegram ID администратора.

2. Положите модели piper в `models/tts-models`: обязательную
   `ru_RU-denis-medium.onnx` (голос по умолчанию) и при необходимости
   `ru_RU-dmitri-medium.onnx`, `ru_RU-irina-medium.onnx`,
   `ru_RU-natasha-medium.onnx`, `ru_RU-ruslan-medium.onnx` (каждой `.onnx`
   нужен одноимённый `.onnx.json`). Чтобы скачать новые и обновить изменившиеся
   голоса из `rhasspy/piper-voices`, выполните `scripts\sync-voices.ps1`
   (или `scripts\sync-voices.ps1 -Language ru_RU,en_US` для других языков):
   скрипт кладёт файлы в `models/tts-models`, а уже актуальные пропускает.
   Список голосов формируется автоматически из реально установленных пар
   `ru_RU-<голос>-<качество>.onnx` + `.onnx.json` (`TtsVoiceCatalog`): дубликаты
   по имени голоса схлопываются, служебные файлы вроде `model.onnx` в список не
   попадают. Описания встроенных голосов — в `CurlyBot.Contracts/Tts/TtsVoices.cs`.

3. Запустите:

```powershell
scripts\compose-up.ps1            # основной оркестр
```

или напрямую:

```bash
docker compose up --build --force-recreate
```

Сервисы:

| Сервис | Адрес |
| --- | --- |
| RabbitMQ Management | http://localhost:15672 (`curlyparty` / `curlyparty_dev`) |
| IdentityService | http://localhost:8081/health |
| SpeechService | http://localhost:8082/health |
| PostgreSQL | `localhost:5432` (`curlyparty` / `curlyparty_dev`) |

## Оркестрация: основной и дебаговый варианты

В репозитории два взаимоисключающих compose-файла:

| Файл | Проект | Назначение |
| --- | --- | --- |
| `docker-compose.yml` | `curlyparty` | Самодостаточный вариант для клонирования: RabbitMQ, локальный PostgreSQL, `identity`, `speech`, боты и `tts` (образ из `tts-engine/Dockerfile`). |
| `docker-compose.debug.yml` | `curlyparty-debug` | Локальный дебаг: без локального PostgreSQL — `identity` ходит во внешнюю БД `postgresdb` через сеть `shared-net`; `tts` не публикует порт 5000. |

Правила:

- основной оркестр главнее: его запуск автоматически останавливает дебаговый;
- если поднят основной, дебаговый не стартует и сообщает:
  «Поднят основной оркестр. Для поднятия дебага — остановите основу»;
- у оркестров одинаковые `container_name`, поэтому одновременно они работать
  не могут.

Скрипт `scripts/compose-up.ps1` реализует эти правила и проверяет занятость
портов 5432 и 5000 перед запуском основного варианта:

```powershell
scripts\compose-up.ps1                     # поднять основной оркестр
scripts\compose-up.ps1 -Mode debug         # поднять дебаговый оркестр
scripts\compose-up.ps1 -Mode main -Down    # остановить основной оркестр
scripts\compose-up.ps1 -Mode debug -Down   # остановить дебаговый оркестр

scripts\compose-up.ps1 -NoBuild            # без пересборки образов
scripts\compose-up.ps1 -Force              # без проверки портов
scripts\compose-up.ps1 -WithTraining       # добавить voice-trainer (профиль training)
```

Сервис `voice-trainer` (обучение голосов Piper, тяжёлый образ с `torch` и
`faster-whisper`) не стартует по умолчанию — его включает ключ `-WithTraining`
или профиль compose `training`:

Скрипт всегда запускает `up -d --build --force-recreate --remove-orphans`:
образы пересобираются по актуальным исходникам, а контейнеры пересоздаются
принудительно, даже если compose-файл и теги образов не менялись.

Файл переменных выбирается по режиму: для основного — `env.env`, для
дебагового — `debug.env`, а если его нет, то `env.env`. Можно указать явно:
`scripts\compose-up.ps1 -Mode debug -EnvFile .\debug.env`.

Эквивалентные команды без скрипта:

```bash
docker compose -f docker-compose.yml up -d --build --force-recreate --remove-orphans
docker compose --profile training -f docker-compose.yml up -d --build --force-recreate --remove-orphans
docker compose --env-file debug.env -f docker-compose.debug.yml up -d --build --force-recreate --remove-orphans
docker compose -f docker-compose.debug.yml down --remove-orphans
```

В дебаговом оркестре данные Discord-бота и кэш озвучки лежат не в именованных
томах, а в локальных каталогах — их видно прямо в репозитории:

| Каталог на хосте | Куда монтируется | Что содержит |
| --- | --- | --- |
| `CurlyBot.DiscordBot/Data` | `/app/Data` | `activity_mapping.json`, `tracking.json`, `discord-state.json`, `voice-samples/`, `voice-training/` |
| `CurlyBot.DiscordBot/Data/tts-records` | `/data/tts` | WAV/OGG, сгенерированные SpeechService |

Оба каталога в `.gitignore`, поэтому записи озвучки не попадут в коммиты.

## Подготовка внешнего PostgreSQL (дебаговый режим)

Дебаговый оркестр использует `postgresdb` из стека `docker-compose.database.yml`
(файл лежит вне репозитория и не изменяется). В нём нужно один раз создать роль,
базу и выдать привилегии — скрипты лежат в `scripts/sql`:

| Скрипт | Где выполнять | Что делает |
| --- | --- | --- |
| `scripts/sql/01-create-role.sql` | база `postgres` | создаёт роль `curlyparty` с паролем `curlyparty_dev` |
| `scripts/sql/02-create-database.sql` | база `postgres` | создаёт базу `curlypartydb` с владельцем `curlyparty` |
| `scripts/sql/03-grant-privileges.sql` | база `curlypartydb` | выдаёт права на схему `public` |

Через Adminer (`http://localhost:9090`):

1. Войдите администратором PostgreSQL (`SuperAdmiral`).
2. Выберите базу `postgres` и выполните по очереди `01-create-role.sql`
   и `02-create-database.sql`.
3. Переключитесь на базу `curlypartydb` и выполните `03-grant-privileges.sql`.

Через `psql` в контейнере:

```powershell
docker exec -i postgresdb-container psql -U SuperAdmiral -d postgres < scripts/sql/01-create-role.sql
docker exec -i postgresdb-container psql -U SuperAdmiral -d postgres < scripts/sql/02-create-database.sql
docker exec -i postgresdb-container psql -U SuperAdmiral -d curlypartydb < scripts/sql/03-grant-privileges.sql
```

Параметры подключения задаются переменными `CURLYPARTY_DB_*` (см.
`env.example`). Значения по умолчанию в `docker-compose.debug.yml`:

```
Host=postgresdb;Port=5432;Database=curlypartydb;Username=curlyparty;Password=curlyparty_dev
```

Таблицы создаёт сам `IdentityService` при старте (`CREATE TABLE IF NOT EXISTS`).

## Переменные окружения

Основные настройки задаются через `env.env` (шаблон — `env.example`) или
переменные окружения.

| Переменная | Описание |
| --- | --- |
| `DiscordToken` | Токен Discord-бота |
| `TelegramToken` | Токен Telegram-бота |
| `Telegram__AdminUserIds__0`, `...__1` | Telegram ID администраторов |
| `IdentityService__BaseUrl` | Адрес IdentityService (в compose — `http://identity:8080`) |
| `IdentityService__ApiKey` / `CURLYPARTY_API_KEY` | Общий API-ключ внутренних эндпоинтов `/api/*` (заголовок `X-Api-Key`); пустой отключает проверку, `/health` всегда открыт |
| `ConnectionStrings__Postgres` | Строка подключения PostgreSQL |
| `CURLYPARTY_DB_HOST`, `CURLYPARTY_DB_PORT` | Внешняя БД для дебагового оркестра (по умолчанию `postgresdb:5432`) |
| `CURLYPARTY_DB_NAME`, `CURLYPARTY_DB_USER`, `CURLYPARTY_DB_PASSWORD` | База, роль и пароль внешней БД (по умолчанию `curlypartydb`, `curlyparty`, `curlyparty_dev`) |
| `RabbitMq__Host`, `RabbitMq__Port` | Подключение к RabbitMQ |
| `RabbitMq__UserName`, `RabbitMq__Password` | Учётные данные RabbitMQ |
| `RabbitMq__MaxRetries`, `RabbitMq__RetryDelaySeconds` | Число повторов обработки сообщения и задержка перед повтором (очередь `<queue>.retry`); после исчерпания сообщение уходит в DLQ |
| `Speech__EngineUrl` | Адрес TTS-движка (в compose — `http://tts:5000`) |
| `Speech__OutputPath` | Каталог кэша озвучки (в compose — `/data/tts`) |
| `Speech__ModelsPath` | Каталог моделей для SpeechService (в compose — `/app/models`) |
| `Tts__ModelsPath` | Каталог моделей для списка голосов ботов (в compose — `/app/models`, только чтение) |
| `TTS_DEFAULT_VOICE` | Голос по умолчанию в TTS-движке (по умолчанию `ru_RU-denis-medium.onnx`) |
| `TZ` | Часовой пояс контейнеров, в котором показываются логи (по умолчанию `Europe/Minsk`, UTC+3); статусы заданий хранят время в UTC |
| `TRAIN_WARMSTART_CKPT` | Checkpoint `.ckpt` для тёплого старта `voice-trainer` внутри контейнера (например `/app/checkpoints/base.ckpt`); ONNX-модель для обучения не подходит |
| `TRAIN_DEFAULT_EPOCHS` | Эпох обучения по умолчанию в `voice-trainer` (50) |
| `VoiceTraining__AdminUsernames__0`, `VoiceTraining__AdminUserIds__0` | Discord-имена и ID администраторов записи голоса (по умолчанию `curly_fox`) |
| `VoiceTraining__SamplesPath` | Каталог голосовых образцов (по умолчанию `Data/voice-samples`) |
| `VoiceTraining__TrainingPath` | Каталог заданий и статусов `voice-trainer` (по умолчанию `Data/voice-training`) |
| `VoiceTraining__DefaultEpochs`, `VoiceTraining__MaxEpochs` | Эпох обучения по умолчанию (50) и допустимый максимум (500) |
| `VoiceSettings__MaxTextLength` | Максимальная длина текста для Discord |
| `Music__FadeOutMilliseconds` | Длительность плавного затухания при `/play_this` с `play_now` (1500) |
| `Music__SuspendTimeoutSeconds` | Сколько ждать остановки музыкального потока перед озвучкой (10) |
| `Music__StatePath` | Файл сохранения музыкальной очереди (`Data/music-queue.json`) |
| `Music__YandexToken` | OAuth-токен Яндекс.Музыки для полного воспроизведения треков (без него отдаются 30-секундные превью) |
| `Telegram__MaxTextLength` | Максимальная длина текста для Telegram |

## Команды

### Discord

- `/talk <text> [user] [is-personal-message] [is-in-current-service-only] [voice]` —
  озвучить текст. Параметр `user` поддерживает автодополнение: участники
  текущего сервера и сохранённые аккаунты из базы связок (Discord и Telegram)
  объединяются по людям — связанные аккаунты одного человека показываются одной
  строкой вида `Иваний Владимирович (ДС: "Иван Владимирович"@curly_fox | ТГ: "Иван Мяк"@ivanmyak)`,
  без дублирования записей; живой поиск работает без учёта регистра по именам,
  никам и идентификаторам всех его аккаунтов. Если
  `is-in-current-service-only=false`, копия уйдёт связанному аккаунту в Telegram.
  `voice` выбирает голос из динамического enum-списка установленных моделей
  (автодополнение в Discord): `denis` (по умолчанию), `dmitri`, `irina`,
  `natasha`, `ruslan` и обученные голоса, например `curlyfox`; можно указать и
  файл модели `ru_RU-curlyfox-medium.onnx`.
- `/play_this <audiolink> [random_play] [play_now] [play_next] [main_user]` —
  воспроизвести аудио из ссылки YouTube (ролик или плейлист) или Яндекс.Музыки
  (трек, альбом или плейлист) в голосовом канале.
  `random_play` (по умолчанию `true`) перемешивает треки плейлиста. `play_now`
  (по умолчанию `false`) плавно сводит текущий звук в ноль и сразу запускает
  новый материал, параллельно подготавливая его поток. `play_next` (по
  умолчанию `false`) ставит треки следующими после текущего. `main_user` —
  пользователь, чей голосовой канал приоритетен; разрешается по правилам `user`
  из `/talk` (упоминание, `@username`, аккаунт из базы связок). Если указанного
  пользователя нет в голосовом канале, берётся канал отправителя; если ни тот,
  ни другой не в голосе — бот подключается к каналу по умолчанию
  «Житьё-Бытьё» и играет там. Аудио извлекается через `yt-dlp` и декодируется
  `ffmpeg`; видеотрансляция (Go Live) в Discord.Net не поддерживается, поэтому
  воспроизводится только звук. Для Яндекс.Музыки поддерживаются ссылки
  `music.yandex.ru` (и зеркал `.com`, `.kz`, `.ua`, `.by`) на трек
  (`/album/.../track/...`, `/track/...`), альбом (`/album/...`) и плейлист
  (`/playlists/<uuid>`, `/users/<логин>/playlists/<id>`); метаданные и поток
  берутся через `api.music.yandex.net`. Без `Music__YandexToken` Яндекс.Музыка
  отдаёт только 30-секундные превью; токен аккаунта с Плюсом даёт полные треки.
  Токен можно получить по ссылке
  `https://oauth.yandex.ru/authorize?response_type=token&client_id=23cabbbdc6cd418abb4b39c32c41195d`
  (скопировать `access_token` из адреса после редиректа) и прописать в `env.env`
  или `debug.env` как `Music__YandexToken=...`. Настройки лимитов и таймаутов:
  `Music__MaxPlaylistItems` (100), `Music__StreamStartTimeoutSeconds` (60),
  `Music__TrackTimeoutSeconds` (1800), `Music__FadeOutMilliseconds` (1500),
  `Music__SuspendTimeoutSeconds` (10), `Music__StatePath` (`Data/music-queue.json`),
  `Music__AnnouncementLifetimeHours` (48), `Music__AnnouncementCleanupIntervalSeconds` (60),
  `Music__AnnouncementStatePath` (`Data/music-announcements.json`).
  Информационные сообщения о воспроизводимых треках («Сейчас играет» и ошибки
  воспроизведения) публикуются в текстовый канал «Музыка» на сервере (если его
  нет — в канал, где вызвана команда или ЛС) и автоматически удаляются через
  двое суток; для удаления боту нужно право «Управление сообщениями» в этом
  канале. Ссылку YouTube или Яндекс.Музыки можно также прислать боту в личные сообщения:
  он попробует воспроизвести её как `/play_this` в голосовом канале, где вы
  находитесь (или в резервном канале «Житьё-Бытьё» на сервере с ботом), и
  ответит в ЛС. Обычные текстовые сообщения в ЛС по-прежнему озвучиваются.
  Очередь, текущий трек, история и состояние сохраняются в этот JSON-файл после
  каждого изменения и восстанавливаются после перезапуска бота или контейнера;
  в compose каталог `Data` смонтирован с хоста, поэтому очередь переживает и
  пересоздание контейнера.
- `/give_me_this <link> [format] [items] [merge] [archive] [archive_format]` —
  скачать материал по ссылке YouTube или Яндекс.Музыки файлом и отправить автору
  команды в личные сообщения. Ссылки Яндекс.Музыки и `music.youtube.com`
  считаются аудиоматериалом: доступны форматы `mp3` (по умолчанию), `m4a`, `ogg`.
  Для видео (`youtube.com`, `youtu.be`) без параметра `format` бот поясняет, что
  это видеоматериал, и просит выбрать `mp4` (видео) либо `mp3`/`m4a`/`ogg`
  (только звук). Для плейлистов и альбомов поддерживаются:
  `items` — номера файлов через запятую и диапазоны (`1`, `1, 3, 5, 8`,
  `1-4, 7`; пусто — все по порядку; нумерованный список показывается в ответе
  команды); `merge` (по умолчанию `false`) — склеить выбранные материалы
  `ffmpeg` в один файл (видео в видео, аудио в аудио), название берётся из
  плейлиста, а при его отсутствии — `<ник>_<ЧЧ_мм_дд_ММ_гггг>`.
  Видео `mp4` готовится как H.264/AAC с `+faststart`: в Telegram оно
  отправляется как видео (проигрывается и скачивается внутри чата), в Discord —
  вложением, которое играет встроенный плеер и можно скачать;
  `archive` (по умолчанию `false`) — упаковать результат в единый архив и
  отправить только его; `archive_format` — `zip` (по умолчанию) или `tar_gz`.
  Без `merge` и `archive` файлы приходят в ЛС по мере готовности. Настройки:
  `Music__YtDlpPath` (`yt-dlp`), `Music__FfmpegPath` (`ffmpeg`),
  `GiveMeThis__DownloadTimeoutSeconds` (900).
- `/play_list` — показать текущий трек, состояние, очередь и историю.
- `/play_pause` — поставить музыку на паузу.
- `/play_stop` — остановить воспроизведение, сохранив текущий трек.
- `/play_play` — продолжить после паузы или остановки.
- `/play_next`, `/play_prev` — переключить на следующий трек или вернуться к
  предыдущему из истории.
- `/play_clean [clean_current]` — очистить очередь, оставив текущий трек; с
  `clean_current=true` также остановить и убрать текущий.
- `/play_queue_swap <index_1> <index_2>` — поменять местами два трека из списка
  «Далее» в `/play_list` (текущий трек занимает позицию 1, следующие — 2, 3, …;
  текущий трек не переставляется); параметры
  поддерживают автодополнение с названиями треков.
- `/play_queue_remove <index>` — удалить трек из очереди по позиции (с
  автодополнением).
  При приветствии участника музыка временно ставится на паузу, бот
  переключается в канал участника, произносит приветствие и возвращается в
  канал воспроизведения. Ручное перемещение бота администратором в другой
  канал не ломает воспроизведение: музыка продолжает играть в новом канале,
  при этом каналом по умолчанию остаётся «Житьё-Бытьё».
- `/clean_this_channel [hard_clean] [channel_name] [clean_after] [clean_before]` —
  очистить историю текстового канала (только администратор сервера; для работы
  боту нужны права «Просмотр каналов» и «Управление сообщениями» в выбранном
  канале). По умолчанию очищается канал, в котором вызвана команда; параметр
  `channel_name` с автодополнением позволяет выбрать другой канал сервера (в
  личных сообщениях с ботом выбор канала обязателен, список содержит каналы
  общих с ботом серверов). `hard_clean=true` удаляет и закреплённые сообщения
  (по умолчанию они пропускаются). `clean_after` и `clean_before` задают
  границы дат в формате `ДД.ММ.ГГГГ` (включительно): удаляются сообщения
  начиная с `clean_after` и по `clean_before`; дата трактуется в часовом поясе
  контейнера (`TZ`). Сообщения младше 14 суток удаляются пакетно, более
  старые и закреплённые — по одному; сообщения, уже удалённые вручную,
  пропускаются.
- `/voice-record start [record_user] [duration_seconds]` и `/voice-record stop` —
  запись голосовых образцов участника голосового канала (только администратору,
  по умолчанию `curly_fox`; работает и в личных сообщениях с ботом). Без
  `record_user` записывается только сам администратор, вызвавший команду; если
  его нет в голосовом канале, возвращается сообщение. `record_user` — выбранный
  участник из списка автодополнения (только те, кто сейчас в голосовом канале
  сервера; также принимаются ID, упоминание, имя или связанный аккаунт).
  `duration_seconds` — сколько секунд вести запись (по умолчанию 3600, то есть
  60 минут; это значение из `VoiceTraining__MaxRecordingMinutes`). Бот подключается
  к голосовому каналу выбранного пользователя и пишет только его WAV в
  `Data/voice-samples/session_*` вместе с `session.json`. Запись автоматически
  останавливается через заданное время.
- `/voice-train <user> [voice_name] [epochs]` — поставить задание на обучение
  нового голоса Piper по записям участника (только администратору). `user` — чьи
  записи взять: с автодополнением, как `user` в `/talk`, но среди участников
  сервера и связанных аккаунтов показываются только пользователи с сохранёнными
  сессиями записи; также принимаются Discord ID, упоминание или имя, а выбранный
  связанный Telegram-аккаунт разрешается в записанного Discord-пользователя.
  Берутся все найденные сессии этого пользователя. `voice_name` — имя готовой модели
  (латинские буквы, цифры, `_`, `-`, 2–32 символа; по умолчанию выводится из
  имени пользователя): именно так голос будет называться в `/talk` и в файле
  `ru_RU-<voice_name>-medium.onnx`. `epochs` — число эпох. Задание кладётся в
  `Data/voice-training/jobs`, его забирает сервис `voice-trainer`.
- `/voice-train-status <job>` — состояние задания (ID задания или идентификатор
  голоса): подготовка записей, распознавание речи, обучение, экспорт, готово,
  ошибка. Когда статус становится `готово`, в `models/tts-models` уже лежат оба
  файла `ru_RU-<голос>-medium.onnx` и `.onnx.json`, а голос сразу появляется в
  `/talk` под коротким именем `<голос>`.
- `/voice-train-cancel [job]` — отменить обучение. Без параметра отменяется
  запущенное задание, а при его отсутствии — первое ожидающее в очереди;
  `job` — ID задания или идентификатор голоса. Задание из очереди сразу убирается
  и получает статус `отменено`; запущенный процесс обучения останавливается
  сервисом `voice-trainer` по файлу-маркеру, рабочий каталог задания очищается.
- `/voice-train-listjobs` — список заданий обучения и установленных кастомных голосов.
- `/voice-train-refresh` — перепроверить историю обучения: удалить завершённые
  статусы, чьи модели уже отсутствуют в `models/tts-models`, и осиротевшие файлы
  заданий; активные задания не трогаются.
- `/voice-train-clear [voice]` — очистить завершённые записи обучения (статусы,
  оставшиеся файлы заданий и рабочие каталоги) для указанного голоса или для
  всех голосов; активные и ожидающие задания сохраняются.
- `/linkme <@username|ссылка|ID>` — запросить связку с аккаунтом другого сервиса.
- `/linkuser <@discord-user> <@username|ссылка|ID>` — связка администратором.
- `/unlinkme`, `/unlinkuser`, `/linkstatus` — управление и просмотр связок.

### Отставшие сообщения

Если бот был недоступен, а сообщение всё же накопилось в очереди Telegram
(`DropPendingUpdates = false`), бот выполняет его и помечает как отставшее с
датой-временем `дд.мм.уууу ЧЧ:ММ`. В Discord на серверах слэш-команды не
накапливаются; догоняются личные сообщения боту, отправленные, пока он лежал:
при старте бот читает историю ЛС после сохранённой метки из
`Data/discord-state.json`, озвучивает их и отправляет пометку отставшего
сообщения.

### Голоса и запись образцов

TTS-движок — собственный контейнер `tts-engine` (`python:3.12-slim` +
`piper-tts`), HTTP API: `GET /?text=...&voice=ru_RU-denis-medium.onnx`
(без `voice` — голос по умолчанию), `GET /health`, `GET /voices`. Голос
передаётся в `SpeechRequested.Voice`, кэш SpeechService учитывает модель, а
файлы кэша называются `<sha256>_<enum-имя-голоса>.wav` и `.ogg` (например
`..._irina.wav`), чтобы разные модели не путались.
Записанные в Discord образцы (`Data/voice-samples/session_*/*.wav` и
`session.json`) — сырьё для обучения нового голоса. Порядок обучения:
1. Записать образцы: `/voice-record start` (по умолчанию запишется только
   вызвавший администратор; другого участника можно указать в `record_user`,
   длительность в секундах — в `duration_seconds`), затем `/voice-record stop`
   (бота стоит подключить в голосовой канал на время записи).
2. Запустить стек с профилем обучения: `scripts\compose-up.ps1 -WithTraining`
   (или `docker compose --profile training up -d --build`).
3. Поставить задание: `/voice-train <user> [voice_name] [epochs]`; сервис
   `voice-trainer` забирает его из `Data/voice-training/jobs`, берёт записи
   пользователя из всех сохранённых сессий, режет их по паузам, распознаёт речь
   `faster-whisper`, обучает `piper_tts.train fit` и экспортирует
   `ru_RU-<voice_name>-medium.onnx` + `.onnx.json` в `models/tts-models`
   (`voice_name` — имя готовой модели, под которым она появится в `/talk`).
4. Следить за прогрессом: `/voice-train-status <job>` (статусы пишутся в
   `Data/voice-training/status/*.json`). Модель считается готовой, когда статус
   `completed`/«готово» и в каталоге моделей есть оба файла; тогда голос сразу
   доступен в `/talk` как `<голос>` (или `--voice <голос>` в Telegram).
5. Общий список заданий и обученных голосов: `/voice-train-listjobs` — показывает
   очередь и статусы заданий, а для каждого кастомного голоса владельца, статус
   («актуален» / «можно обновить»), число новых сессий записи этого пользователя
   по сравнению с последним обучением и активное задание, если голос сейчас
   переучивается.

Обучение устойчиво к перезапуску: `voice-trainer` сохраняет в
`Data/voice-training/work/<job>` вырезанные фрагменты, кэш распознанного текста,
checkpoint Lightning (`last.ckpt`) и маркер завершённого обучения. Если
контейнер, Docker или компьютер остановились посреди задания, файл задания
остаётся в `Data/voice-training/jobs/`, и после запуска `voice-trainer`
продолжает с сохранённого этапа: уже распознанные фрагменты не обрабатываются
повторно, а обучение идёт с последней сохранённой эпохи.

Важно: ONNX-файл модели озвучки (`ru_RU-*-medium.onnx`) — только инференс, он
не подходит для обучения. Для тёплого старта нужен checkpoint `.ckpt` (например
из `rhasspy/piper-checkpoints`): положите его в `models/tts-checkpoints/` и
передайте `TRAIN_WARMSTART_CKPT=/app/checkpoints/<файл>.ckpt`. Без checkpoint
`voice-trainer` обучает с нуля — на CPU это крайне долго и качество с десятками
секунд записи будет низким. Число эпох по умолчанию — `TRAIN_DEFAULT_EPOCHS`.

Русские модели Piper (`espeak.voice: ru`) уже умеют читать латинские слова:
espeak-ng автоматически переключает их на английскую фонетику, а в phoneme map
модели есть нужные символы, поэтому английские слова в русском тексте
произносятся с русским акцентом. Для более естественного «гибридного» голоса с
тем же тембром запишите образцы, где диктор читает смешанный русско-английский
текст, и переобучите голос по ним тем же `/voice-train` — фонемы английских слов
попадут в датасет автоматически.

### Telegram

- `/talk <текст>` — озвучить в текущий чат (в группе — в группу).
- `/talk` без аргументов (в том числе выбор команды в меню команд Telegram)
  открывает мастер параметров: бот присылает сообщение с inline-кнопками
  «Текст», «Кому», «Личное», «Только здесь», «Озвучить» и «Отмена». Текст
  вводится обычным сообщением, флаги переключаются кнопками. Команда
  отправляется только после того, как задан обязательный текст, а готовая
  озвучка дублируется отправителю в личные сообщения Telegram.
- «Кому» показывает список зарегистрированных в базе людей, отсортированный
  по недавним контактам. По мере ввода ника список фильтруется (живой поиск),
  человека можно выбрать кнопкой или отправить `@username`, ID либо ссылку.
  Связанные аккаунты Discord и Telegram показываются как один человек; выбор
  «Кому» задаёт основного получателя, а копию на вторую платформу можно
  включить, сняв флаг «Только здесь».
- `/talk <@username|ссылка|ID> <текст> [true|false] [true|false] [--voice голос]` —
  озвучить другому пользователю. Последние два флага: личное сообщение и
  «только текущий сервис». Поддерживаются именованные флаги `--pm`, `--only`,
  `--cross`, `--voice` (он же `--голос`), например `--voice irina`,
  `--voice curlyfox` или `--voice ru_RU-curlyfox-medium.onnx`. Голос также
  выбирается кнопкой «Голос» в мастере (список строится из установленных
  моделей). Готовая озвучка всегда дублируется
  отправителю в личные сообщения Telegram, как и в Discord: получатель слышит её
  у себя, автор — у себя.
- `/cancel` — закрыть незавершённый мастер. Любая другая команда тоже
  прерывает сценарий. Черновик живёт 10 минут и хранится только в памяти бота.
- Команды с параметрами (`/play_this`, `/give_me_this`, `/play_clean`,
  `/play_queue_swap`, `/play_queue_remove`, `/voice_record`, `/voice_train`,
  `/voice_train_cancel`, `/voice_train_status`, `/voice_train_clear`,
  `/linkme`, `/linkuser`, `/linkstatus`, `/unlinkuser`) без аргументов тоже
  открывают мастер с inline-кнопками: текстовые поля, переключатели, выбор из
  списка, выбор пользователя и кнопки «Выполнить» / «Отмена». Текстовый ввод
  параметров после команды продолжает работать.
- `/linkme <@username|ссылка|ID>`, `/unlinkme`, `/linkstatus` — связки.
- `/linkuser <пользователь> <@username|ссылка|ID>` и `/unlinkuser` — команды
  администратора. Администратор определяется по `Telegram__AdminUserIds`
  или по правам администратора в группе.
- Музыка в Discord (нужна связка Telegram с Discord через `/linkme`):
  `/play_this <ссылка> [random_play=true|false] [play_now=true] [play_next=true] [main_user=пользователь]`
  включает трек или плейлист YouTube/Яндекс.Музыки в голосовом канале связанного
  Discord-аккаунта (или указанного `main_user`). Ссылка YouTube/Яндекс.Музыки,
  отправленная боту в личку, тоже запускает воспроизведение в Discord.
  `/play_list`, `/play_pause`, `/play_stop`, `/play_play`, `/play_next`,
  `/play_prev`, `/play_clean [true|false]`, `/play_queue_swap <поз. 1> <поз. 2>`,
  `/play_queue_remove <позиция>` работают с той же очередью Discord-бота.
  В `/play_list` текущий трек занимает позицию 1, следующие — 2+;
  `/play_queue_remove 1` удаляет текущий и запускает следующий.
- `/give_me_this <ссылка> [format=mp3|m4a|ogg|mp4] [items=1,3-5] [merge=true] [archive=true] [archive_format=zip|tar_gz]`
  скачивает материал по ссылке и присылает файлы в чат Telegram по мере
  готовности: видео `mp4` (H.264/AAC, `+faststart`) отправляется как видео для
  просмотра и скачивания внутри чата, остальные файлы — документами;
  поддерживаются те же правила выбора формата, склейки и архивации, что и в Discord.
- Обучение голоса (администратор записи голоса; проверка по связанному
  Discord-аккаунту): `/voice_record start [record_user] [duration_seconds]` и
  `/voice_record stop` (запись в голосовом канале; без `record_user` — только
  вызвавший администратор), `/voice_train <пользователь> [voice_name] [epochs]`,
  `/voice_train_cancel [job_id или голос]`, `/voice_train_status <job или голос>`,
  `/voice_train_refresh`, `/voice_train_clear [голос]`, `/voice_train_listjobs`.
  Также принимаются варианты с дефисом (`/voice-train`, `/voice-train-cancel` и т. п.).
  Команды обучения доступны не только на сервере, но и в личных сообщениях с ботом.

## Как работает связка аккаунтов

1. Пользователь вызывает `/linkme` и указывает аккаунт в другом сервисе.
2. IdentityService ищет аккаунт в базе. Если найдено несколько — просит
   уточнить платформу, ссылку или ID. Если аккаунт заблокировал бота —
   сообщает об этом.
3. Целевому пользователю уходит запрос с кнопками «Подтвердить» / «Отклонить».
4. При подтверждении аккаунты объединяются в `link_group`.
5. При отклонении инициатор получает уведомление, повторная попытка
   ограничена 30 минутами (администратор может связать напрямую).

Учитываются только пользователи, которые когда-либо писали боту: их аккаунты
автоматически сохраняются в IdentityService. Telegram не позволяет ботам
инициировать переписку, поэтому для связки пользователь Telegram должен сам
открыть бота и отправить `/start` — только после этого его `@username` попадёт
в базу и станет доступен для поиска.

Отображаемое имя хранится для каждой платформы отдельно в
`platform_accounts.display_name`: для Discord — имя в профиле или на сервере,
для Telegram — имя и фамилия из профиля. Оба имени видны в `/linkstatus`, в
подсказках `/talk` и в уведомлениях о связке.

## Тесты и CI

Тестовый проект `CurlyBot.Tests` использует xUnit и покрывает основные области:

| Область | Что проверяется |
| --- | --- |
| `Contracts` и разбор команд Telegram | `AccountQuery`, `AccountPeople`, `TelegramCommandParser` (`SplitCommand`, `ParseFlags`, `LooksLikeReference`), `TtsVoices`, `TtsVoiceCatalog`, `LateMessage` |
| `CurlyBot.TelegramBot` | `TelegramSender` (доставка, блокировки, голос), `TelegramTalkDialogHandler` (мастер `/talk`, кнопки, голос, получатели), `TelegramCommandDialogHandler` (мастер параметров команд), `TalkDialogState`, `CommandDialogState` |
| `CurlyBot.DiscordBot` | `VoiceTrainingService`: поиск записей по пользователю, задание для `voice-trainer`, статусы обучения; `MusicPlaybackQueue`: нумерация позиций, очистка, перестановка и удаление треков |
| `CurlyBot.Messaging` | публикация JSON в RabbitMQ, обработка события consumer'ом, повторы через `.retry` и отправка в DLQ |
| `CurlyBot.Clients` | `SpeechSynthesisClient` (публикация запроса, ответ, ошибка, таймаут), `CrossPlatformDeliveryClient` |
| `CurlyBot.SpeechService` | `SpeechSynthesisService`: выбор голоса и обученной модели, кэш `<хэш>_<голос>`, ошибки HTTP |
| `CurlyBot.IdentityService` | `IdentityStore` на PostgreSQL, `LinkService`: поиск, связка, подтверждение, отказ, cooldown, административная связка и разрыв; HTTP API через `WebApplicationFactory`: аккаунты, поиск, связки, admin/unlink |

Интеграционные тесты поднимают временные контейнеры `postgres:17-alpine` и
`rabbitmq:4-management` через Testcontainers и удаляют их после прогона. Нужен
запущенный Docker (локально — Docker Desktop, в CI — Docker на runner'е).

```powershell
dotnet test CurlyParty.sln
```

Сборка с запретом предупреждений:

```powershell
dotnet build CurlyParty.sln -p:TreatWarningsAsErrors=true
```

`.github/workflows/ci.yml` запускается на каждый push и pull request: восстанавливает
пакеты, собирает решение в `Release` с `TreatWarningsAsErrors=true`, прогоняет тесты
и сохраняет `TestResults/test-results.trx` артефактом. Токены Discord/Telegram и
секреты для CI не нужны.

CI только проверяет код и не выполняет деплой. Развёртывание остаётся локальным:
после успешной проверки (или пуша) запустите `scripts\compose-up.ps1` либо
`docker compose up -d --build --force-recreate --remove-orphans`. Если нужно
автоматическое локальное обновление после зелёного CI, на машине можно завести
self-hosted GitHub Actions runner и добавить job, который вызывает
`scripts\compose-up.ps1`; секреты при этом продолжают лежать в `env.env` и
`debug.env` вне репозитория.

## Локальная разработка

```bash
dotnet build CurlyParty.sln
dotnet test CurlyParty.sln
```

Для запуска отдельного сервиса:

```bash
dotnet run --project CurlyBot.IdentityService
dotnet run --project CurlyBot.SpeechService
dotnet run --project CurlyBot.DiscordBot
dotnet run --project CurlyBot.TelegramBot
```

Infrastructure (RabbitMQ, PostgreSQL, TTS) удобнее поднять через compose:

```bash
docker compose up rabbitmq postgres tts
```

Для запуска на внешней БД без локального PostgreSQL используйте дебаговый
оркестр (см. раздел «Оркестрация»).
