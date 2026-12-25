# AGENTS.md — CurlyParty

Карта репозитория для агента. Архитектура, запуск, команды и переменные окружения
уже описаны в `README.md` — здесь только навигация и правила, чтобы не
перечитывать исходники.

## Что это

Discord- и Telegram-боты с озвучкой текста (TTS) и связкой аккаунтов между
платформами. .NET 10 (`net10.0`), 7 проектов сервисов и тестовый `CurlyBot.Tests` в корне решения, без папки `src/`.
Межсервисный транспорт — RabbitMQ topic-exchange `curlybot.events`, плюс HTTP из
ботов в IdentityService. Хранилище — PostgreSQL, и только в IdentityService.

## Команды

| Что | Команда |
| --- | --- |
| Сборка | `dotnet build CurlyParty.sln` |
| Тесты | `dotnet test CurlyParty.sln` (нужен Docker для интеграционных тестов) |
| Один сервис | `dotnet run --project CurlyBot.IdentityService` (так же Speech/Discord/Telegram) |
| Весь стек | `scripts\compose-up.ps1` |
| Дебаг-стек (внешняя БД) | `scripts\compose-up.ps1 -Mode debug` |
| Остановить | `scripts\compose-up.ps1 -Down` или `-Mode debug -Down` |
| Только инфраструктура | `docker compose up rabbitmq postgres tts` |

Тестовый проект — `CurlyBot.Tests` (xUnit; unit-тесты контрактов и разбора команд,
интеграционные тесты RabbitMQ и IdentityService через Testcontainers, нужен Docker).
Проверка изменений — `dotnet build` без предупреждений, `dotnet test` плюс ручной
прогон сценария в compose. CI — `.github/workflows/ci.yml` (build + test, без деплоя).

## Проекты

| Проект | Роль | Ключевые файлы |
| --- | --- | --- |
| `CurlyBot.Contracts` | DTO, события, модель данных | `Messaging/RabbitTopology.cs` — **единственный источник** имён exchange/очередей/routing key; `Messaging/*Events.cs` — интеграционные события; `Identity/*` — DTO аккаунтов и связок |
| `CurlyBot.Messaging` | Обёртка над `RabbitMQ.Client`: publisher, consumer, DLQ | `RabbitMqConsumerService.cs` (215), `RabbitMqEventPublisher.cs`, `MessagingServiceCollectionExtensions.cs` |
| `CurlyBot.Clients` | HTTP-клиент Identity + клиент TTS через очередь | `IdentityServiceClient.cs` (305), `SpeechSynthesisClient.cs`, `ClientServiceCollectionExtensions.cs` (+ `CrossPlatformDeliveryClient`) |
| `CurlyBot.DiscordBot` | Discord: `/talk`, голос, связки | `Program.cs` (DI и регистрация consumer'ов), `Commands/TalkModule.cs` (422), `Services/VoiceQueueService.cs` (431), `Commands/LinkModule.cs` (218) |
| `CurlyBot.TelegramBot` | Telegram: `/talk`, мастер параметров, связки | `Program.cs`, `Services/TelegramCommandHandler.cs` (760), `Services/TelegramTalkDialogHandler.cs` (563), `Services/TalkDialogState.cs` |
| `CurlyBot.IdentityService` | Аккаунты, поиск, связки, HTTP API | `Program.cs` — все эндпоинты (`/api/accounts/*`, `/api/links/*`, `/api/admin/*`); `Data/IdentityStore.cs` (809) — SQL; `Services/LinkService.cs` (465); `Data/DatabaseSchema.cs` |
| `CurlyBot.SpeechService` | TTS через `tts-engine` (piper) + файловый кэш | `Program.cs`, `Handlers/SpeechRequestHandler.cs`, `Services/SpeechSynthesisService.cs` (163) |

## Как идёт `/talk`

1. Команда → `TalkModule` (Discord) или `TelegramCommandHandler` (Telegram).
2. `SpeechSynthesisClient` публикует `SpeechRequested` в `speech.request`.
3. `SpeechService` синтезирует через piper, кладёт WAV/OGG в `Speech:OutputPath`,
   публикует `SpeechCompleted` в очередь ответа своей платформы.
4. Бот проигрывает файл. Если «только здесь» выключено, `CrossPlatformDeliveryClient`
   публикует `SpeechDeliveryRequested` в `delivery.{platform}`, и второй бот
   доставляет копию.

Связка аккаунтов: `/linkme` → `IdentityServiceClient` → `LinkService` → события
`link.confirmation.{platform}` / `link.result.{platform}` → `*LinkEventsHandler`
в ботах (кнопки «Подтвердить»/«Отклонить»).

## Правила

- Имена exchange, очередей и routing key — только через `RabbitTopology`. Новый
  маршрут = константа или метод там + регистрация consumer'а в `Program.cs` бота.
- Новое интеграционное событие — `record` в `Contracts/Messaging/*Events.cs`,
  а не в проекте сервиса.
- DI-регистрация живёт в `Program.cs` сервиса или в `*ServiceCollectionExtensions`.
- `nullable` включён, file-scoped namespaces, implicit usings через `GlobalUsings.cs`.
- XML-документация на русском, как в существующих файлах.
- Коммиты — Conventional Commits на русском: `feat(telegram): …`, `chore(compose): …`.

## Экономия токенов

- Не читать файлы длиннее ~250 строк целиком: сначала `rg -n "<символ>" <файл>`,
  затем читать нужный диапазон.
- Самые большие файлы (`IdentityStore.cs`, `TelegramCommandHandler.cs`,
  `TelegramTalkDialogHandler.cs`, `VoiceQueueService.cs`, `TalkModule.cs`) — только
  адресно.
- На вопрос «кто это использует» искать по имени типа или константы в `Contracts`
  и по регистрациям в `Program.cs`, а не читать сервисы подряд.
- `README.md` — источник истины по запуску и переменным окружения; не дублировать
  его пересказом.

## Не трогать

`bin/`, `obj/`, `.vs/`, `models/` (веса piper), `env.env` и `debug.env` (секреты),
`CurlyBot.DiscordBot/Data/` (рантайм-данные, в `.gitignore`).
