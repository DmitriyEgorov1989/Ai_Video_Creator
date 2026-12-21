# Контейнеризация: аудит #101 и план выполнения #102–#110

**Дата:** 20 декабря 2026 года.

**Спецификация:** [#100](https://github.com/DmitriyEgorov1989/Ai_Video_Creator/issues/100),
[#101](https://github.com/DmitriyEgorov1989/Ai_Video_Creator/issues/101) и связанные подзадачи.

**Цель:** воспроизводимый запуск существующего монолита в Docker Desktop/WSL2 и Linux,
затем отдельная, последовательно принимаемая интеграция официального ChatGPT OAuth.

**Архитектура:** один .NET Host владеет состоянием и запускает FFmpeg, Python и Node
дочерними процессами; SQLite и файлы сохраняются на локальном постоянном томе.

**Стек:** .NET 10, SQLite, Node.js, Remotion 4.0.287, Python/Whisper, FFmpeg/FFprobe.

Для исполнителя: выполнять шаги последовательно в текущей сессии по `AGENTS.md`;
для изменения поведения использовать `tdd`. Новые контракты, зависимости, разрешения
и применение миграций требуют предварительного согласования. Этот план не разрешает
пропускать зависимости задач, запускать платные операции или публиковать `main`.

## 1. Назначение, сценарии и изменение для владельца

Сейчас владелец отдельно подготавливает .NET, Node, Python, браузер, модель и FFmpeg
на Windows. После #102 сборка образа и Compose должны воспроизводить окружение,
а пересоздание контейнера должно сохранять входные файлы и результаты.

- Успех: одно поддерживаемое видео длительностью 15 секунд, инструкция и `/done`
  создают один Job и один проверенный MP4, доставленный в Telegram. Это критерий
  реальной #103, а не утверждение о результате настоящего аудита.
- Ожидание: рендер ещё работает; остановка контейнера сохраняет завершённые этапы,
  перезапуск продолжает Job с безопасного места. Текущий lease — 60 секунд,
  heartbeat — 10 секунд, опрос очереди — 5 секунд.
- Ошибка: отсутствует локальная модель Whisper или обязательная настройка;
  диагностика даёт отказ, незавершённый результат не объявляется готовым MP4.

## 2. Подтверждённая исходная точка

- `git fetch origin` выполнен. `main`, `HEAD` и `origin/main` совпадали на
  `f48e22bf3768544b05e4461f11e0c43a62f48fae`; `git rev-list --left-right --count
  HEAD...origin/main` вернул `0 0`. До аудита рабочее дерево было чистым.
- Есть основной worktree и отдельный исторический detached worktree
  `ai-video-v0.1.0-mvp` на `5677d1e`. Историческое дерево не изменялось;
  его незакоммиченные данные и окружение не проверялись.
- Открытых PR на момент проверки нет. Task-ветка не создавалась, разрешение на
  создание ветки, commit и push в этом выполнении не получено.
- Изучены `AGENTS.md`, `CONTEXT.md`, `TASKS.md`, `README.md`, оба ADR,
  `.harness/README.md`, отчёт MVP, описание Whisper и восстановления #93,
  исходники и тесты ниже. Harness проверен без изменения vendored skills.
- Прочитаны тела и комментарии #100–#110, #95 и #96. У #100–#110 комментариев
  на момент чтения нет. #96 уже закрыта с исправлением в `f48e22b`:
  её упоминание как открытого блокера в #100/#108 устарело. Нужна регрессия,
  а не повторная реализация исправления доставки.
- В репозитории нет Dockerfile и Compose. Docker CLI `28.3.2`, Compose
  `v2.39.1-desktop.1`; контекст `desktop-linux`. `docker version` не соединяется
  с `dockerDesktopLinuxEngine`. `docker desktop status` не ответил за 10 секунд.
- Затем `docker desktop start --detach --timeout 15` подтвердил начало запуска.
  Повторный `docker version` не завершился за 15 секунд; готовность daemon
  после начала запуска пока не подтверждена.
- WSL сообщает версию по умолчанию 2; зарегистрированы `docker-desktop` и
  `Ubuntu-24.04`. Это не доказывает доступность Linux daemon.

### Версии: что закреплено, а что только наблюдалось

| Компонент | Источник и факт | Следствие для образа |
|---|---|---|
| .NET | `global.json`: SDK `10.0.400`; `Directory.Build.props`: `net10.0`; локально runtime `10.0.11` | Собирать этим SDK; Linux runtime и совместимость native SQLite проверить отдельно |
| NuGet | `VideoFactory.Bot.csproj`: Hosting `10.0.11`, Telegram.Bot `22.7.0`; Infrastructure: SQLite `10.0.14`, ModelContextProtocol.Core `2.4.1` | Сохранить версии; Windows native assets не переносить в Linux publish |
| Node | Локально `v24.15.0`; точная версия самого Node в проекте не закреплена | Версию базового Node-образа явно выбрать и проверить, не выдавать локальную установку за lock |
| Remotion/React | `render-host/package.json` и lock v3: Remotion `4.0.287`, React `18.3.1` | `npm ci` внутри Linux build; `node_modules` хоста исключить |
| Python | Локально `3.12.10`; документация требует Python 3.12 или совместимый 3.9+ | Изолированное Linux venv; проверка доступности wheels без смены versions |
| Whisper | `scripts/requirements-whisper.txt`: faster-whisper `1.2.1`, av `16.0.1`, ctranslate2 `4.9.0`, onnxruntime `1.32.0`, numpy `2.5.4` | Использовать весь существующий список, не обновлять или заменять пакеты при ошибке восстановления без согласования |
| Модель | `whisper-worker.py`: локальный `small`, CPU/int8, 4 потока, 1 worker | Предварительная загрузка, `local_files_only=True`; не скачивать во время Job |
| FFmpeg/FFprobe | Локальная диагностика: `9.0.2-full_build-www.gyan.dev`; версия бинарников в проекте не закреплена | Linux build пакетов и codecs/filters подлежат проверке; это отдельный факт от версии Windows |
| Браузер | Управляется закреплённым `@remotion/renderer`; явный путь не передаётся | Заранее подготовить совместимый Linux браузер и зависимости; исключить скачивание при первом Job |

## 3. Карта конвейера и проверок

Ниже `A/`, `I/`, `D/` обозначают соответственно Application, Infrastructure и Domain
в `src/Modules/VideoProduction/VideoFactory.VideoProduction.*`.
Тесты модуля находятся в `tests/Modules/VideoProduction/`, тесты Host —
в `tests/VideoFactory.Bot.Tests/`. Имена в таблице — существующие типы и файлы.

| Часть | Реализация и конфигурация | Проверка поведения |
|---|---|---|
| Приём Telegram | `src/VideoFactory.Bot/Telegram/TelegramUpdateHandler.cs`, `TelegramPollingService.cs`, `I/Storage/SqliteTelegramIntakeStore.cs`; `Telegram`, `Limits` | `TelegramUpdateHandlerTests`, `TelegramDownloaderReliabilityTests`, `SqliteTelegramIntakeStoreTests`, `TelegramToDeliveryAcceptanceTests` |
| Создание Job | `A/Jobs/CreateJob`, `I/Storage/SqliteJobCreationStore.cs`, `SqliteJobWriter.cs` | Тесты создания Job, persistent intake, duplicate `/done` в `TelegramToDeliveryAcceptanceTests` |
| Очередь и восстановление | `A/Pipeline/SequentialJobProcessor.cs`, `I/Queue/SqliteJobWorkQueue.cs`, `I/Storage/SqliteStageAttemptStore.cs`; `Worker` | `SequentialJobProcessorTests.RestartRecoversInterruptedAttemptAtEveryStage`, `SequentialJobWorkerTests`, SQLite queue/stage tests |
| Процессы | `I/Processes/SystemProcessRunner.cs` за `A/Processes/IProcessRunner.cs`; `ProcessTimeouts` | `SystemProcessRunnerTests`: literal arguments, exit code, bounded output, cancellation, timeout, остановка дочернего дерева |
| Подготовка | `I/Media/PreparationStageExecutor.cs`, `FfprobeMediaProbe.cs`, `FfmpegMezzanineBuilder.cs`, `FfmpegAudioStemBuilder.cs`; `FFmpeg`, `Limits`, `AudioNormalization` | `PreparationStageExecutorTests`, `MediaInputProfileValidatorTests`, `AcceptanceMediaTests` |
| Анализ и речь | `A/Analysis/AnalysisService.cs`, `I/Analysis/AnalysisStageExecutor.cs`, `FfmpegAnalysisFeatureExtractor.cs`, `WhisperProcessTranscriber.cs`, `scripts/whisper-worker.py`; `Whisper` | `AnalysisServiceTests`, `AnalysisStageExecutorTests`, `WhisperAcceptanceTests`, `WhisperProcessLifetimeTests`, `tests/scripts/test_whisper_worker.py` |
| Планирование | `A/Planning/PlanningContracts.cs`: `IEditPlanProvider`; `EditPlanPlanner.cs`; `I/Planning/DeepSeekEditPlanProvider.cs`, `PlanningStageExecutor.cs`; `AiApi` | `EditPlanPlannerTests`, `DeepSeekEditPlanProviderTests`, `PlanningStageExecutorTests`, положительные/отрицательные fixtures схем |
| Ограничение расходов | `PlanningCostPolicy`, `IPlanningAttemptStore`, `IPlanningApprovalStore`, SQLite stores; `Planning:JobLimitUsd` | `PlanningCostPolicyTests`, `EditPlanPlannerTests`, `SqlitePlanningAttemptStoreTests`, `SqlitePlanningApprovalStoreTests` |
| Рендер | `I/Rendering/RenderingStageExecutor.cs`, `RenderHostProcessAdapter.cs`, `render-host/src/render.ts`; `Remotion`, `ProcessTimeouts` | `RenderHostProcessAdapterTests`, `RenderHostProcessAdapterIntegrationTests`, Node tests, `render-host/scripts/smoke-render.ts` |
| Критик | `A/Critique/ReelsEditingCritic.cs`, `RemountPolicy.cs`, `I/QualityAssurance/CritiqueStageExecutor.cs`, `FfmpegRenderedMediaObserver.cs`; `Critic` | `CritiqueStageExecutorTests`, `FfmpegRenderedMediaObserverTests`, critic/remount tests |
| QA | `I/QualityAssurance/VerificationStageExecutor.cs`, `I/Media/OutputQualityAssurance.cs`, `FfmpegDecodeVerifier.cs`; `OutputQuality` | `VerificationPrivacyTests`, QA tests, media oracle, полный decode |
| Финализация | `I/Packaging/PackagingStageExecutor.cs`, manifest dispatcher; `OutputQuality`, `Storage` | `PackagingSafetyTests`, `PackagingStageExecutorRecoveryTests`, acceptance evidence |
| Доставка | `TelegramBotAdapters.cs`: `TelegramVideoDelivery`; `I/Delivery/DeliveryStageExecutor.cs`, `RepeatDeliveryUseCase`, `SqliteDeliveryReceiptStore`; `Telegram` | `DeliveryStageExecutorTests`, `DeliveryUncertainRecoveryTests`, Telegram delivery tests и проверка SHA-256 отправленного потока |
| Доказательства | `A/Acceptance/AcceptanceEvidenceCollector.cs`, `I/Acceptance/SqliteAcceptanceEvidenceSource.cs`; команда `acceptance-evidence` | `StartupCommandTests`, acceptance collector tests, `contracts/acceptance-evidence.v2.schema.json` |
| Reference/vision | `I/StyleProfiles/DeepSeekStyleVisionProvider.cs`, `LocalStyleReferenceAnalyzer.cs`, `PythonStyleReferenceCvAnalyzer.cs`, `MimicMcpReferenceStyleStructureAnalyzer.cs`; `StyleProfileVision`, `Mimic` | `DeepSeekStyleVisionProviderTests`, `MimicMcpReferenceStyleStructureAnalyzerTests`, `StyleProfileInfrastructureAdaptersTests`, `StyleSimilarityCritiqueTests` |
| Композиция и диагностика | `src/VideoFactory.Bot/VideoFactoryHost.cs`, `Configuration/ConfigurationRegistration.cs`, `Diagnostics/EnvironmentDiagnostic.cs` | `ConfigurationTests`, `EnvironmentDiagnosticTests`, `StartupCommandTests`, `DotEnvLoaderTests` |

### Разрешение расхождений документации

Текущий `TelegramUpdateHandler` создаёт Job после `/done`, а не немедленно после
пары «видео + комментарий». Persistent intake поддерживает 1–5 отдельных исходников;
`CONTEXT.md` и текущий README соответствуют этому поведению. Исторический single-source
roadmap в `TASKS.md` не ограничивает регрессию до одного источника. Legacy-контракты
сохраняются; Node tests уже принимают Edit Plan до V6 и RenderRequest V2.

## 4. Блокеры и минимальные решения для Linux

| Наблюдение по коду | Решение и необходимое доказательство |
|---|---|
| `Paths:WorkspaceRoot=../..` рассчитан на `dotnet run --project`; относительные worker paths | В контейнере `Paths__WorkspaceRoot=/workspace`; приложение и инструменты в `/opt/video-factory`, пути к worker/CLI абсолютные. `diagnose` проверяет фактические пути |
| Original загружается в `jobs/intake/…/original.bin`; `LocalArtifactStorage` публикует в `jobs/{jobId}/assets`; preparation пишет `data/jobs/{jobId}/normalized` | Сохранять весь `/workspace`, включая оба дерева, `style-profiles` и intake. Один mount только для `data` недостаточен. `FileSystemStorageBudget` и cleanup уже учитывают оба дерева |
| `render.ts` использует `src/entry.tsx` при `bundle`, даже когда вход — `dist/cli.js` | В образ копировать `render-host/src`, конфигурацию сборки и необходимые runtime npm dependencies вместе с `dist`; один `dist` не работает |
| `render.ts` копирует все используемые медиа в `public/render-assets`; browser/bundle также используют temp/cache | Отдельный записываемый каталог render-assets и конечный временный бюджет; не объявлять всю файловую систему read-only без проверки рендера. Дубликаты медиа учитывать при измерении диска |
| `DynamicComposition.tsx` вызывает Google `loadFont` для Inter, 400/600/700/800, latin/cyrillic; пакет содержит URL `fonts.gstatic.com` | Наличие системного шрифта не делает этот вызов локальным. Для воспроизводимого offline render подготовить те же шрифты при сборке, локальную загрузку и проверить кириллицу; изменения шаблона требуют Node tests и smoke |
| `@remotion/renderer/dist/open-browser.js:123–124` всегда передаёт `--no-sandbox`, `--disable-setuid-sandbox` | Требуется явное решение владельца по условию #102. Не считать non-root эквивалентом браузерной песочницы, не добавлять `privileged`/`SYS_ADMIN`/unconfined автоматически. Пакет не патчить вручную |
| Браузер не задан; `ensure-browser.js` умеет скачивать недостающий | Подготовить browser cache при сборке тем же закреплённым renderer и проверить разрешения non-root; первый Job не должен требовать загрузки браузера |
| Mimic требует имя `node.exe`, абсолютные пути без symlinks и закреплённое дерево пакета `mimic-reels-mcp 0.4.0` | Linux `node` этим валидатором отвергается. Fast без профиля не вызывает Mimic (`CritiqueStageExecutor` и его тест). Reference-style Linux нельзя объявить поддержанным без отдельного согласованного расширения проверки и установки текущего pinned runtime |
| `ResolveNodeExecutablePath` ищет в PATH только `node.exe` | Для будущего Linux Mimic использовать доверенный абсолютный реальный путь, затем расширять публичное поведение адаптера с тестом. Переименование Linux бинарника в `node.exe` не является решением аудита |
| Есть `OrdinalIgnoreCase` при сравнении filesystem paths, например в `RenderHostProcessAdapter` и `VerificationStageExecutor` | На Linux сравнение должно учитывать регистр. До изменения написать отрицательный тест через публичный seam; не менять сравнения enum/hash/команд, где игнорирование регистра намеренно |
| `SafeFileTree` отклоняет traversal, неоднозначные имена и `ReparsePoint`; другие readers используют собственную проверку containment | Не считать все пути автоматически защищёнными. На Linux отдельно проверить symlink source/parent, различающийся регистр и Windows separators через storage/verification seams |
| .NET/native SQLite, av/ctranslate2/onnxruntime и Chromium зависят от ОС/архитектуры | Начальная проверяемая платформа `linux/amd64`, glibc-based образ. ARM64, GPU и musl не подтверждены. Нужны Linux restore/publish/install и реальные encode/decode |
| Acceptance preparation/measurement и запуск реального flow написаны на PowerShell | Можно оставить подготовку fixture на Windows-хосте и передавать mount в тестовый Linux-контейнер. Не добавлять PowerShell в production только ради тестового сценария |
| `diagnose` запускает FFmpeg/FFprobe и `node … list-templates`, но Python только находит; модель, Chromium и прогресс Host не проверяет | Расширить диагностический срез проверкой Python/локальной модели; container health отдельно проверяет readiness, доступность SQLite/хранилища и процесс. Нельзя называть его доказательством работающего Telegram или рендера |
| Host автоматически вызывает `SqliteMigrationRunner.InitializeAsync` перед polling | В #102 сначала отдельный новый тестовый том; применение существующих миграций на БД владельца требует согласования и backup. Новая миграция для упаковки не нужна |

## 5. Предлагаемая топология и постоянные данные

Рекомендуется один сервис `video-factory` в `docker-compose.yml`. Раздельные сервисы
Node/Python потребовали бы нового RPC/process boundary, общей схемы путей и второй
точки отмены; для текущей последовательной обработки преимуществ не подтверждено.

- `/opt/video-factory`: опубликованный Host, appsettings, scripts и `render-host`;
  исходники C# и SDK в production не нужны, исходники Remotion нужны для bundler.
- `/workspace`: постоянный том для `data/jobs.sqlite`, его `-wal`/`-shm`,
  `data/jobs`, `jobs`, `style-profiles`, intake и текущих служебных файлов.
- Модель Whisper — отдельный предварительно заполненный read-only mount,
  явный `WHISPER_MODEL_PATH`; загрузка выполняется отдельно от Job.
- Будущее `/credentials`: отдельный owner-only том для #104. Не смешивать с медиа,
  не помещать сессию в образ или обычную резервную копию. До #104 не создавать
  фиктивные токены/host IDs или несуществующий формат OAuth store.
- Browser binaries и локальные fonts — подготовленные при сборке файлы;
  browser profile/bundler cache/temp — воспроизводимые временные данные.
  Их потеря не должна удалять Job или утверждённые артефакты.
- Non-root владелец записываемых каталогов назначается при сборке. Для свежего
  named volume проверить начальный ownership, для переноса с хоста — согласовать
  UID/GID и права без рекурсивного изменения чужих данных.
- SQLite backup: online backup API либо остановка единственного Host и согласованный
  snapshot всей БД/дерева артефактов. Копирование только открытого `jobs.sqlite`
  при WAL не считается резервной копией. Проверка restore — на изолированной копии.
- Secret-файлы, `.env`, User Secrets, `.git`, `.vs`, venv, host `node_modules`,
  `bin`, `obj`, локальные медиа и evidence с данными исключить из build context.
  В образ попадают только явные `COPY` и результаты Linux build/install.

## 6. Проверяемые ресурсы, остановка и здоровье

Текущие настройки: свободный резерв 1 073 741 824 байта, квота Job
5 368 709 120 байт, upload до 524 288 000 байт, duration до 1 800 секунд.
Ограничения intake session проверяются отдельно от per-file options.
Probe/decode/normalize/render имеют пределы 30/300/600/1 800 секунд,
stdout/stderr process runner ограничены 65 536 байтами каждый.

Whisper уже использует 4 CPU-потока. В отчёте MVP память 148 779 008 байт
измерена только для `dotnet`/`testhost` на старом Windows fixture: это не предел
всего дерева Chromium/FFmpeg/Python и не основание назначить Docker memory limit.

Начальные **гипотезы для измерения**, не подтверждённые требования: 4 CPU,
8 GiB памяти (8 589 934 592 байта), 512 PID, `/dev/shm` 1 GiB
(1 073 741 824 байта). Максимум temporary storage определить по реальному
1080x1920 render, копиям источников и одновременной памяти browser/FFmpeg;
без замера не назначать tmpfs, который занимает память и может вызвать OOM.
В #102 записать peak memory, PID, CPU-время, размер temp/тома и время остановки;
после этого утвердить конечные CPU/RAM/PID/shm/temp/disk пределы.

Предлагаемые проверяемые настройки остановки: `init: true`, exec-form ENTRYPOINT
с `dotnet`, SIGTERM, `stop_grace_period: 60s`, внутренний shutdown budget 30 секунд
с отдельным 5-секундным окном сохранения результата `SequentialJobProcessor`.
Точные пределы подтвердить остановкой каждого тяжёлого процесса. `SystemProcessRunner`
умеет `Kill(entireProcessTree: true)`, но результат Windows-тестов не доказывает
отсутствие orphan Chromium на Linux. Принудительный kill может оставить temp,
который нельзя зарегистрировать как final MP4.

Для Compose: один polling Host, `restart: unless-stopped`, без published ports.
Browser asset server уже слушает `127.0.0.1` на случайном порту. Будущий OAuth
callback должен оставаться на Windows-хосте по #104, а не открывать порт контейнера.
Compose healthcheck не перезапускает unhealthy-контейнер автоматически:
restart policy реагирует на выход процесса, эти механизмы различаются.

Health проверяет не только PID: runtime checks, локальную модель, корректное чтение
существующей SQLite и возможность записи в служебный scratch без изменения
пользовательских артефактов. Интервал-кандидат 30 секунд, timeout 20 секунд,
3 отказа; дорогую загрузку модели выполнять при подготовке/приёмке, не каждые
30 секунд. Такой health означает готовность зависимостей, но не гарантирует
работу внешнего Telegram/DeepSeek или прогресс зависшего stage.

## 7. Последовательный план #102: короткие проверяемые срезы

Все пути новых файлов ниже — предложения. До каждого изменения поведения:
один тест, осмысленное падение, минимальная реализация, повтор теста.
Документационные изменения не требуют искусственного теста.

### 7.1. Диагностика локального Python

- [ ] Согласовать минимальное расширение диагностического поведения.
- [ ] Публичный seam: `EnvironmentDiagnostic.RunAsync(CancellationToken)` и
  существующий `IProcessRunner.RunAsync`. Первый тест в
  `tests/VideoFactory.Bot.Tests/EnvironmentDiagnosticTests.cs`: настроенный Python
  не запускается → runtime check Failed даже при наличии executable и worker-файла.
  Проверять конкретное имя check и независимый статус, не private-методы.
- [ ] Запустить `dotnet test .\tests\VideoFactory.Bot.Tests --filter
  FullyQualifiedName~EnvironmentDiagnosticTests`; получить падение нового теста.
- [ ] Минимально изменить `src/VideoFactory.Bot/Diagnostics/EnvironmentDiagnostic.cs`:
  bounded Python runtime check с cancellation, без вывода environment/секретов.
- [ ] Следующим отдельным тестом проверить успешный запуск, затем локальную модель
  и безопасный отказ при её отсутствии. Настоящую транскрипцию оставить acceptance.

### 7.2. Образ, Linux-пути и постоянный workspace

- [ ] Создать `Dockerfile`, `.dockerignore`, `docker-compose.yml`,
  `.env.docker.example` и контейнерную инструкцию `docs/docker.md`.
  `.env.docker.example` содержит имена настроек и пустые placeholders, не secrets.
- [ ] Восстановить NuGet/npm/Python в Linux build stages, опубликовать Host,
  собрать `dist`, подготовить браузер и non-root ownership. Потребитель образа:
  существующие Host/process adapters, без изменения монтажного контракта.
- [ ] Публичный seam: образ и Compose. Первая интеграционная проверка:
  `docker compose config --quiet`, build, запуск `diagnose` без polling на свежем
  изолированном томе. Отсутствие credentials должно дать известный отказ настроек,
  а не успешную имитацию рабочего бота.
- [ ] Добавить `scripts/Test-ContainerRuntime.ps1` для проверки с хоста: реальный
  FFmpeg encode/probe/decode, Python import и versioned worker на synthetic media,
  Node CLI, browser/font/model checks. Не печатать Compose config или environment
  с подставленными секретами. Скрипт не вызывает платные API и SendVideo.
- [ ] Перед startup с валидной конфигурацией получить разрешение на применение
  существующей схемы только в новой тестовой SQLite; БД владельца не подключать.
- [ ] Проверить restart/recreate: marker в `jobs/` и `data/jobs/`, записи Job и
  hashes зарегистрированных файлов сохраняются, завершённый этап переиспользуется.
  Использовать отдельные synthetic artifacts, не проверять на пользовательских MP4.

Представительное изменение конфигурации, не реализованный файл:

```yaml
environment:
  Paths__WorkspaceRoot: /workspace
  Storage__DataRoot: data
  Whisper__PythonPath: /opt/venv/bin/python
  Whisper__WorkerPath: /opt/video-factory/scripts/whisper-worker.py
  Remotion__NodePath: /usr/local/bin/node
  Remotion__RenderHostPath: /opt/video-factory/render-host/dist/cli.js
```

### 7.3. Локальные fonts и проверка рендера

- [ ] Сначала согласовать решение по фактическим sandbox flags закреплённого renderer.
- [ ] Публичный seam: Node `renderRequest(request: RenderRequest)` и выходной MP4.
  Первый тест: реальный короткий V6 render с кириллицей в окружении без доступа
  к Google Fonts; ожидается конкретный исправный MP4 и контрольная caption region.
  Сейчас внешний `loadFont` не обеспечивает это поведение.
- [ ] Подготовить те же latin/cyrillic Inter weights при сборке; минимально изменить
  `render-host/src/templates/DynamicComposition.tsx` и добавить проверяемую локальную
  загрузку. Не менять preset, палитру, JSON-контракт и версии npm packages.
- [ ] Запустить typecheck, Node tests и существующий smoke; независимо проверить
  streams, размеры кадра, FPS, duration и полный decode в Linux.

### 7.4. Различение регистра путей

- [ ] Seam: `IRenderHostAdapter.RenderAsync` через `RenderHostProcessAdapter`.
  В `tests/VideoFactory.Bot.Tests/Rendering/RenderHostProcessAdapterTests.cs`
  первый Linux-тест передаёт expected `/workspace/jobs/a.mp4`, а completed event
  `/workspace/Jobs/a.mp4`; результат обязан быть `render.output_path_mismatch`.
- [ ] После осмысленного падения выбрать OS-specific comparison в
  `I/Rendering/RenderHostProcessAdapter.cs`; Windows поведение сохранить.
- [ ] Для `VerificationStageExecutor` и других найденных containment checks сначала
  отдельные тесты через их публичные seams: sibling с различающимся регистром,
  symlink parent/source, `..` и `\` separators. Исправлять только подтверждённые
  обходы, не менять сравнение hash/enum/команд.

### 7.5. Health, завершение и ресурсы

- [ ] Новый deployment seam: `scripts/container-health.py` с exit code 0/1.
  Первый тест в `tests/scripts/test_container_health.py`: existing corrupt SQLite
  должна дать 1 и не создавать новую БД; затем отдельные проверки отсутствующей
  модели, недоступного хранилища и корректной synthetic SQLite.
- [ ] Реализовать узкую read-only readiness-проверку, применять её из Compose.
  Не выдавать PID/readiness за evidence работы Telegram или AI.
- [ ] Проверить `docker compose stop` во время FFmpeg, Python и Chromium: конечное
  время выхода, отсутствие дочерних процессов, отсутствие опубликованного partial
  final, восстановление с прежними Job/Variant и без повторной подтверждённой доставки.
  Основа — существующие process lifetime и recovery tests, повторенные в Linux.
- [ ] Измерить ресурсы, выбрать конечные ограничения и повторить один реальный
  render под этими ограничениями. Зафиксировать результаты в `docs/docker.md`.

Mimic Linux требует собственного среза с первым тестом через
`IReferenceStyleStructureAnalyzer`: существующий абсолютный Linux `node` допускается,
symlink/неверный executable отклоняется. До его согласования и установки pinned
runtime reference-style остаётся явно неподтверждённым. Это не блокирует независимый
Fast-срез по условиям #100, но не позволяет объявить весь reference flow перенесённым.

## 8. Критерии приёмки следующих задач и зависимости

| Задача | Куда привязаны критерии | Требуемое доказательство и граница перехода |
|---|---|---|
| #102 | Разделы 4–7; Host diagnostics, storage, process runner, Node render | Linux build/start/health, non-root ownership, sandbox decision, model/fonts/browser, restart/recreate, SIGTERM/no-orphans, measured limits, build/tests/smoke. Все пункты до #103 |
| #103 | `TelegramToDeliveryAcceptanceTests`, preparation/analysis/planning/render/critic/QA/delivery, `acceptance-evidence` | Речь и отсутствие речи, allowlist/unsupported upload, single-/multi-source; отдельно разрешённый реальный DeepSeek и Telegram, MP4 FFprobe/full decode, hashes/receipt/cost, restart/recreate. Без этого #95 не запускать как PoC |
| #95 | Существующие `IEditPlanProvider`, `IStyleVisionProvider`; официальные ссылки в issue | Перепроверить текущую официальную документацию и eligibility аккаунта, владелец проходит свой login/consent. Models/Responses и минимальные JSON/image capability проверяются отдельно. Go/No-go; не использовать чужие credentials или внутренние endpoints |
| #104 | Новый OAuth provider/session boundary в Infrastructure и composition root; существующей реализации в аудите не найдено | Сначала согласовать seams, token/JWKS library и protected storage; тесты PKCE/state/nonce, client/account/scopes, loopback callback, atomic import/refresh/rotation, owner-only permissions, конкурентный refresh и revocation. Реальный вход отдельно от mock |
| #105 | Новый узкий HTTP/SSE adapter за согласованным provider boundary | Тесты документированного Models payload и формы Responses request; split UTF-8/SSE, byte limits, first-token/idle/total deadlines, ошибки после 200, отсутствие success до completed, request-id. Реальные endpoints только после #104 |
| #106 | `IEditPlanProvider`, `PlanningCostPolicy`, attempt ledger, configuration и Host | Согласовать выражение subscription allowance: текущие `EstimatedCostUsd`, `ActualCostUsd`, revision cost и ledger выражают деньги и не представляют неизвестную подписку. Затем failing tests выбора провайдера/JSON semantics, no fallback, DeepSeek regression. Не выдавать allowance за 0 USD |
| #107 | `SequentialJobProcessor`, planning attempts, SQLite stores, delivery reconciliation | Одна политика ограниченных повторов, различение 401/403/429/quota/5xx, сохранённое ожидание, refresh/recovery и fault injection до/после HTTP 200. Новые outcomes/миграции сначала согласовать. #96 уже исправлена, сохраняется regression |
| #108 | `AcceptanceEvidenceCollector`, media oracle, весь pipeline | Отдельные DeepSeek и ChatGPT реальные evidence, модели/запрос/refresh/лимиты/restart, synthetic fault injection отдельно. MP4 decode/hash/receipt и реальные usage. #96 закрыта, но проверки неизвестной доставки обязательны |
| #109 | `README.md`, `docs/docker.md`, `docs/whisper-worker.md`, safe config templates | Проверенный Windows/WSL2 и Linux runbook, backup/restore WAL + artifacts, ownership, single polling/refresh owner, OAuth import и no blind resend. Финальная приёмка после #108 |
| #110 | `DeepSeekStyleVisionProvider`, существующий vision seam, frame analyzers, `ReelsEditingCritic` | Только проектирование после #109: bounded sampling/dedup/bytes/pixels/deadlines, capability image input, source mapping, validation и fallback. Отдельно согласованные implementation issues; не заменять FFmpeg/Whisper и не отправлять целое видео |

Все подробные OAuth-поля и protocol capabilities в issue являются требованиями
к перепроверке на фазе #95, а не подтверждёнными результатами настоящего аудита.
Фазы после #103 не реализуются заранее. No-go останавливает зависимую OAuth-ветку.

## 9. Фактически выполненные проверки #101

| Команда | Результат в текущей Windows-среде |
|---|---|
| `dotnet build .\Ai_Video_Creator.slnx` | Успех, 0 предупреждений, 0 ошибок |
| `dotnet test .\Ai_Video_Creator.slnx --no-build -m:1` | Bot 125 пройдено / 5 пропущено; integration 260 / 16; unit 374 / 0. Всего 759 пройдено, 21 пропущен, 0 ошибок |
| `npm run typecheck --prefix .\render-host` | Успех |
| `npm run build --prefix .\render-host` | Успех |
| `npm test --prefix .\render-host` | 53 пройдено, 0 ошибок |
| `npm run smoke-render --prefix .\render-host` | 9 MP4, успешные FFprobe/streams/dimensions/FPS/frame count/duration/full decode; также source order, audio bands и переходы по synthetic fixtures |
| `python -m unittest discover -s tests/scripts -v` | 10 пройдено; протокол workers, не реальная модель Whisper |
| `.\.harness\health.ps1` | 12 skills, проверка успешна |
| `dotnet run --no-build --project .\src\VideoFactory.Bot -- diagnose` | 2 Failed: отсутствуют Telegram token и allowed user ID; 1 Warning: AI API не настроен. FFmpeg/FFprobe и Node CLI фактически запущены успешно. Это не успешный startup бота |
| `docker version` | Сначала Linux daemon недоступен; после фонового запуска Desktop проверка не ответила за 15 секунд. Build/start/health/recreate не выполнены |
| `git diff --check` и `git diff --no-index --check -- NUL docs/superpowers/plans/2026-12-20-containerization.md` | После удаления пробелов в конце строк обе проверки успешны; новая незарегистрированная документация проверена отдельно |

Пропуски .NET относятся к настоящим приёмочным медиа, отдельному Whisper Python
и связанным media/render сценариям. Они не компенсируются mocks или synthetic smoke.
Ни Telegram polling/SendVideo, ни платные AI вызовы в этом аудите не запускались.
Linux native restore, реальная транскрипция, Docker resource measurements, shutdown,
backup/restore, перенос на VPS и OAuth не подтверждены.

После добавления этого документа обязательны `git diff --check`, проверка внутренних
путей/ссылок и итоговый `git status`. Runtime-код в #101 не меняется, новый тест
поведения для чисто документационного результата не нужен.

## 10. Решения владельца и текущая точка остановки

Обновление после аудита: владелец ответом «продолжай» принял аудит, штатный режим
Remotion и применение существующей схемы на новой тестовой БД. Linux engine запущен;
реализация #102 и текущие результаты описаны в `docs/docker.md`. Пункты ниже
сохраняют первоначальные границы согласования; разрешение на Git-публикацию и
реальные DeepSeek/Telegram вызовы этим ответом не запрашивалось и не получено.

1. Принять результат #101 и план перехода к #102. Сам аудит ещё не означает
   закрытие GitHub issue: нет commit/integration/push по жизненному циклу проекта.
2. Согласовать использование текущего Remotion с его штатными отключающими sandbox
   flags в non-root контейнере, либо отдельный пересмотр browser/dependency boundary.
   Пересмотр зависимости без разрешения не выполняется.
3. До проверок startup согласовать применение существующей схемы на новой
   изолированной тестовой SQLite; существующую БД владельца не мигрировать.
4. Подтвердить готовность Linux engine после начатого фонового запуска Docker Desktop.
   Без доступного daemon #102 нельзя принять.
5. Создание task-ветки и commit/push/main integration требуют разрешения по `AGENTS.md`;
   явное поручение закрыть #101 даст разрешение на необходимые безопасные Git-операции.
6. Для #103 отдельно разрешить реальные DeepSeek расходы и Telegram-доставку,
   обеспечить конфигурацию безопасным локальным способом без передачи токенов в чат.

Рекомендуемый следующий шаг: принять аудит и перечисленные решения для #102,
затем реализовать срезы 7.1–7.5 последовательно. OAuth не обходит gate реальной #103.
