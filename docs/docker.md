# Docker: запуск и локальная проверка

## Область и подтверждённое окружение

Контейнер сохраняет модульный монолит: один .NET Host запускает FFmpeg,
Python/Whisper и Node/Remotion дочерними процессами. SQLite не является отдельным
сервисом. `model-download` — одноразовая утилита подготовки, не второй Host.

Проверяемая платформа — `linux/amd64` в Docker Desktop на Windows/WSL2.
Выполнение 20 декабря 2026 года: Docker Desktop 4.44.3, Engine 28.3.2,
Compose 2.39.1, cgroup v1. Linux VPS и ARM64 отдельно не принимались.

В образе: .NET runtime 10.0.11, Node 24.15.0, Python 3.12.3, FFmpeg/FFprobe
6.1.1 из Ubuntu noble, Remotion 4.0.287 и существующие закреплённые Python/npm/NuGet
зависимости. SDK используется только при сборке и в отдельном тестовом образе.
Host работает как UID/GID `1654:1654`, без root и опубликованных портов.

Штатный Remotion 4.0.287 запускает Chromium с `--no-sandbox` и
`--disable-setuid-sandbox`. Владелец согласовал сохранение этого режима для #102.
Дополнительные capabilities, `privileged` и отключение системного seccomp не добавлены.
Изоляция контейнера и non-root не означают включённую браузерную песочницу.

Для повторной сборки доступен необязательный `BROWSER_CACHE_IMAGE`: образ этого же
проекта с уже проверенным браузером. Из него копируется только `.remotion`, после
чего выполняется штатный `ensureBrowser`. При первой сборке этот аргумент не нужен.
В текущем выполнении первоначальная загрузка прошла, но последующие загрузки
замедлились; актуальная пересборка использовала этот кэш:

```powershell
docker build --build-arg BROWSER_CACHE_IMAGE=ai-video-factory:local --target runtime -t ai-video-factory:local .
```

## Подготовка и запуск

В Docker Desktop должны быть включены Linux containers и WSL2. Первоначальная
сборка требует сети для образов, пакетов, браузера и шрифтов. Chromium и Inter
latin/cyrillic подготавливаются при сборке, а не при первом задании.

Из корня репозитория в PowerShell:

```powershell
Copy-Item .env.docker.example .env.docker
docker compose config --quiet
docker compose build video-factory
docker compose run --rm model-download
```

На Linux вместо `Copy-Item` используется `cp .env.docker.example .env.docker`.
Файл `.env.docker` заполняется локально: Telegram token, один разрешённый user ID,
DeepSeek key/model и актуальные цены в USD за миллион токенов. Пустые цены нужно
заменить числами, а не принимать за бесплатный API. `Planning__JobLimitUsd=0.05`
означает предел 0,05 доллара США на планирование одного Job по существующей политике.
Секреты не передаются в аргументах команд и не записываются в образ.

`model-download` загружает публичную модель `Systran/faster-whisper-small` в отдельный
том. В работающем Host этот том подключён read-only, а worker использует
`local_files_only=True`, CPU/int8 и 4 потока. Наличие файлов в health не заменяет
проверку настоящего открытия модели и распознавания.

После настройки и отдельного разрешения реального Telegram/DeepSeek запуска:

```powershell
docker compose run --rm --no-deps video-factory diagnose
docker compose up -d --build
docker compose ps
docker compose logs -f --tail 100 video-factory
```

`diagnose` проверяет инструменты без polling и применения миграций. Обычный запуск
Host применяет существующую SQLite-схему, поэтому подключение существующей БД требует
согласования и резервной копии. В проверках #102 использован только новый тестовый том.
Не запускайте одновременно локальный `dotnet run` и контейнер с тем же ботом/данными.

Не выводите полный `docker compose config`, `docker inspect` environment или `.env.docker`
в отчёты: они могут содержать подставленные секреты. `config --quiet` их не печатает.

## Хранение и права

| Том/каталог | Назначение |
|---|---|
| `workspace` → `/workspace` | `data/jobs.sqlite`, WAL/SHM, оба дерева `jobs/` и `data/jobs/`, intake, `style-profiles/`, артефакты и final MP4 |
| `whisper-model` → `/models/whisper-small` | Предварительно подготовленная локальная модель, read-only для Host |
| `credentials` → `/credentials` | Отдельный каталог для будущей #104, в новом томе режим `0700`; OAuth ещё не реализован |
| `/tmp` | Временные файлы, tmpfs до 1 073 741 824 байт |
| `render-host/public/render-assets` | Временные копии медиа, tmpfs до 1 073 741 824 байт, владелец 1654 |
| Остальное `render-host` | Собранный CLI, исходники шаблонов для bundler, локальные шрифты, npm dependencies и готовый браузер |

Compose даёт томам имена с префиксом проекта. Менять имя проекта без переноса томов —
значит подключить другое хранилище. Изменение `Storage__DataRoot` не перемещает
жёстко заданные `jobs/` и `data/jobs/`; контейнерная конфигурация сохраняет их оба.

Обновление образа не исправляет ownership существующего тома. При переносе заранее
проверяются UID/GID и права на изолированной копии. Не применяйте рекурсивный `chown`
или миграции к данным владельца без согласования.

Для резервной копии: остановить единственный Host либо использовать согласованный
SQLite online backup, сохранять БД с учётом WAL и согласованное дерево артефактов.
Копировать только открытый `jobs.sqlite` недостаточно. Данные credentials сохраняются
отдельно с ограниченным доступом. Полный backup/restore и перенос VPS относятся к #109
и в #102 не объявляются проверенными.

## Здоровье, ресурсы и остановка

Health запускает `scripts/container-health.py`: read-only открытие существующей БД,
`quick_check`, наличие таблиц, файлов локальной модели и возможность записи scratch
в необходимые каталоги. Ошибка не создаёт SQLite и не запускает миграции.
Проверки не обращаются к Telegram/DeepSeek. `healthy` означает готовность локального
хранилища и файлов модели, а не подтверждённую авторизацию или успешный рендер.

Compose: health каждые 30 секунд, timeout 20 секунд, 3 отказа; начальное окно
60 секунд. `restart: unless-stopped` действует при выходе процесса, а не просто
при `unhealthy`. PID 1 — init/reaper; Host получает SIGTERM. Предельное время
остановки — 60 секунд, затем Docker может завершить оставшиеся процессы принудительно.

Настроены 4 CPU, 8 GiB памяти (8 589 934 592 байта), 512 PID и `/dev/shm` 1 GiB.
Сам Remotion ограничен 2 параллельными страницами, 2 потоками декодирования
и кэшем декодированных кадров 256 MiB (268 435 456 байт). Это необходимо отдельно
от Docker CPU/RAM limits: в проверенной среде Node видел 20 CPU и 16 578 359 296 байт
памяти VM, а не ограничения своего cgroup. Лимиты декодирования и кэша передаются явно
и в `selectComposition`, и в `renderMedia`; монтажный JSON не расширяется.
Два tmpfs по 1 GiB входят в общий бюджет памяти. Для дисковых артефактов сохраняются
прикладные квота Job 5 368 709 120 байт и резерв свободного места 1 073 741 824 байта.
Это не системная квота всего тома или общей суммы всех Job. Docker logs ограничены
тремя файлами с Docker-параметром `max-size: 10m`. Размер диска Docker Desktop нужно контролировать отдельно.

Пробный набор рендерит короткие synthetic fixtures; его измерения не доказывают
работоспособность максимального входного профиля длительностью 1 800 секунд.
При нехватке ресурса нельзя считать частичный файл готовым результатом.

Финальный замер с ограниченным Remotion: 9 проверенных MP4 за 83,363 секунды,
пик памяти всего cgroup 1 283 952 640 байт, наблюдаемый максимум 165 PID.
С интервалом выборки 0,25 секунды максимумы `/tmp` и render-assets составили
48 854 388 и 69 614 байт. Источники и выходные файлы набора занимали 355 776 байт.
PID и размеры временных файлов — выборочные максимумы, не точный системный пик.
Скрипт измерения поддерживает cgroup v1 и v2; отсутствие метрики обозначается `null`.

```powershell
docker compose stop video-factory
docker compose up -d --build
```

Остановка/пересоздание сохраняют named volumes. Команды удаления томов не входят
в эту инструкцию. Для `DeliveryUncertain` используется существующая ручная сверка
из `docs/issue-93-recovery-fast-flow.md`; слепой повтор отправки не допускается.

## Воспроизводимые проверки без реальных API

```powershell
docker compose config --quiet
docker build --target runtime -t ai-video-factory:local .
.\scripts\Test-ContainerRuntime.ps1
docker build --target acceptance -t ai-video-factory:acceptance .
.\scripts\Test-ContainerRuntime.ps1 -Image ai-video-factory:acceptance -SmokeRender
docker run --rm --network none --entrypoint /usr/local/bin/node ai-video-factory:acceptance --import tsx --test "tests/*.test.ts"
docker run --rm --network none --entrypoint /opt/venv/bin/python ai-video-factory:acceptance -m unittest discover -s /opt/video-factory/tests/scripts -v
```

`Test-ContainerRuntime.ps1` использует только заведомо фиктивную настройку Telegram
для `diagnose`; все контейнеры этого скрипта работают без сети и без томов владельца.
Настоящая модель в этот smoke не входит. `acceptance` содержит тестовые инструменты,
`runtime` их не включает. В production сохраняются только исходники React,
которые действительно нужны bundler.

Проверка запуска/сохранности использует отдельный проект и файл с фиктивными
настройками. `env_file: !reset []` исключает локальные secrets, `network_mode: none`
исключает внешние запросы. Ошибки polling ожидаемы; их журнал отключён только
в тестовой конфигурации, а сам polling не считается проверенным.

```powershell
docker compose -p vf102acceptance run --rm model-download
docker compose -p vf102acceptance -f docker-compose.yml -f docker-compose.acceptance.yml up -d --no-build --wait --wait-timeout 30 video-factory
docker compose -p vf102acceptance -f docker-compose.yml -f docker-compose.acceptance.yml restart video-factory
docker compose -p vf102acceptance -f docker-compose.yml -f docker-compose.acceptance.yml up -d --force-recreate --no-build --wait --wait-timeout 30 video-factory
docker compose -p vf102acceptance -f docker-compose.yml -f docker-compose.acceptance.yml stop video-factory
```

Использовать существующий `vf102acceptance` можно только если это собственный
изолированный тестовый проект; для новой установки задайте уникальное имя.
`check_container_persistence.py seed/verify` в acceptance-образе проверяет маркеры
в обоих деревьях, style-profiles, credentials и логическую целостность пустой
мигрированной SQLite. `seed` не перезаписывает существующие маркеры. Это проверка
сохранности томов; восстановление незавершённых стадий проверяется отдельно .NET tests.

Для Linux-проверок процессных адаптеров и восстановления:

```powershell
docker build --target linux-tests -t ai-video-factory:linux-tests .
docker run --rm --init --network none -e WHISPER_TEST_PYTHON=/opt/venv/bin/python ai-video-factory:linux-tests --filter "FullyQualifiedName~SystemProcessRunnerTests|FullyQualifiedName~SequentialJobProcessorTests|FullyQualifiedName~DeliveryUncertainRecoveryTests|FullyQualifiedName~WhisperProcessLifetimeTests|FullyQualifiedName~EnvironmentDiagnosticTests|FullyQualifiedName~RenderHostProcessAdapter"
```

Восстановление NuGet и сборка тестов выполняются в тестовом образе при build и требуют сети. Выбранные тесты
используют synthetic материалы и подмену внешних API, не платные запросы.
Дополнительная SIGTERM-матрица требует подготовленного тестового тома модели:

```powershell
docker run --rm --init --network none --cpus 4 --memory 8g --pids-limit 512 --shm-size 1g --tmpfs /tmp:size=1073741824,mode=1777 --mount source=vf102acceptance_whisper-model,target=/models/whisper-small,readonly -e CONTAINER_HOST_DLL=/opt/video-factory/VideoFactory.Bot.dll ai-video-factory:linux-tests --filter FullyQualifiedName~HostSigtermPreservesStageAndStopsChildAcrossRestart
```

## Результаты текущей реализации

- Production-образ реально собран с существующими версиями зависимостей.
- Offline runtime checks успешны: Python imports, worker `--help`, готовый Chromium,
  FFmpeg/FFprobe, Node CLI и Host `diagnose`. Диагностика: 0 ошибок инструментов,
  1 предупреждение об отсутствии настоящего AI API.
- Linux Node: 54 теста прошли после исправления Windows-путей в тестовых данных.
  Production-валидатор по-прежнему требует абсолютные пути текущей ОС.
- Windows .NET: сборка без предупреждений; ранний Bot-запуск — 127 пройдено / 6 пропущено,
  после исправления отображения времени unit — 378 пройдено. В последнем полном integration-запуске: 259 пройдено,
  16 пропущено, 1 отказ очистки каталога в Windows-тесте Mimic (`IOException`,
  файл занят другим процессом). Отдельный повтор обоих Mimic lifetime-сценариев
  прошёл, но это не подменяет исходный отказ общим статусом Passed.
  Общий запуск solution также достиг предела времени оболочки после integration;
  unit проверен отдельно. Целевые `SystemProcessRunnerTests`: 9 пройдено.
  PID тестового child публикуется атомарно; отмена происходит после
  готовности, а не через фиксированные 500 миллисекунд после старта. Проверка
  timeout отдельно ждёт готовности child и затем автоматического истечения 5 секунд.
- Linux .NET на этапе #102 до расширенной матрицы: 63 теста прошли, 1 media-dependent пропущен
  (Bot 19/1, integration 13/0, unit 31/0).
  Включены реальные timeout/cancellation дочерних процессов и Python worker,
  восстановление стадий/SQLite и запрет повторной неопределённой доставки.
- Python: 14 протокольных/readiness тестов прошли на Windows и Linux.
- Offline Remotion: 9 MP4, включая V6 с кириллицей, прошли FFprobe и полный decode.
  Повтор под конечными tmpfs/CPU/RAM/PID ограничениями измеряется отдельным скриптом
  `measure-container-render.py`, его отчёт содержит единицы и интервал выборки.
- Настоящая `small` открылась на CPU/int8 без сети. Прямой вызов worker на
  synthetic audio вернул JSON V1 с интервалами в пределах Master. Это проверка
  запуска/протокола, не качества распознавания: при прямой подаче тишины модель
  вернула один сегмент; штатный pipeline должен отсеивать отсутствие речи до Whisper.
- Host достиг `healthy` на новой SQLite, вышел с кодом 0 после SIGTERM примерно
  за 0,96 секунды без OOM. Restart и recreate сохранили проверяемые маркеры/SQLite.
- `HostSigtermPreservesStageAndStopsChildAcrossRestart`: 3 Linux-сценария проверяют
  SIGTERM при FFmpeg/Whisper/Node и повтор после restart. Проверяются код выхода 0,
  отсутствие дочерних PID, `HOST_STOPPING`, прежний stage, идентичность approved plan
  и отсутствие final MP4. Для FFmpeg замедлен ввод synthetic fixture; сеть отключена,
  план подготовлен детерминированным тестовым провайдером. При Rendering тест ждёт
  запуска настоящего дочернего Chromium, а не только Node. Это не реальная AI-приёмка.
- SIGTERM выявил и исправил ошибку `AnalysisStageExecutor`: `process.cancelled`
  преобразуется в отмену, а не retry, для single- и multi-source. Оба пути прошли
  отдельные циклы red → green; исходный код и сообщение ошибки сохраняются.
- Реальная Telegram/DeepSeek доставка, расходы и Evidence V2 из Docker относятся
  к #103; они требуют отдельного разрешения и credentials и здесь не выполнялись.
- На этапе #102 Mimic/reference-style на Linux не принимался: адаптер требовал `node.exe`.
  ChatGPT OAuth не реализовывался до приёмки Docker/DeepSeek.

## Локальная часть #103

Штатный `Prepare-AcceptanceMedia.ps1` подготовил новую синтетическую ревизию
с голосом Microsoft Irina Desktop, без пользовательских материалов и облачных API.
В контейнере используются настоящие FFmpeg/FFprobe, Whisper и Remotion. Старый
`PositiveSpeechMatrixReachesVerifiedDelivery` намеренно сохраняет детерминированную
подмену транскрипции; отдельный `SpeechWithRealWhisperReachesVerifiedDelivery`
использует настоящий интерпретатор из `WHISPER_TEST_PYTHON` и явно пропускается,
если необходимые предпосылки не заданы. Планировщик и Telegram в обоих случаях тестовые.

Ротационный сценарий выявил ошибку `AnalysisService`: нормализация дала длительность
контейнера 25,002 секунды при Original в 25 секунд, а прежнее пропорциональное
отображение уменьшало длительности всех исходных интервалов. Теперь нормализация
без изменения скорости сохраняет часы 1:1, а хвост Master, не имеющий соответствия
в Original, исключается из Allowed Segments. Два независимых теста через
`IAnalysisService.AnalyzeAsync` прошли red → green. Domain validation не ослаблена;
монтажные контракты и существующие документы не переписываются.

Landscape-сценарий обнаружил `ERR_INSUFFICIENT_RESOURCES`; после ограничения
параллелизма и кэша Remotion он прошёл под теми же Docker limits. Ротационный
сценарий также прошёл после исправления отображения времени. Отдельная реальная
Whisper-проверка создала и проверила MP4 вплоть до совпадения байт тестовой доставки.
Наличие/отсутствие звука проверяется по всей дорожке: произвольная секунда 1–2
может быть естественной паузой, а не свидетельством немого результата.

Воспроизведение доступной части на Windows:

```powershell
$mediaRoot = Join-Path $env:TEMP ('video-factory-acceptance-' + [Guid]::NewGuid().ToString('N'))
.\scripts\Prepare-AcceptanceMedia.ps1 -OutputDirectory $mediaRoot
docker run --rm --init --network none --cpus 4 --memory 8g --pids-limit 512 --shm-size 1g --tmpfs /tmp:size=1073741824,mode=1777 --mount source=vf102acceptance_whisper-model,target=/models/whisper-small,readonly --mount "type=bind,source=$mediaRoot,target=/fixtures,readonly" -e ACCEPTANCE_MEDIA_ROOT=/fixtures -e WHISPER_TEST_PYTHON=/opt/venv/bin/python ai-video-factory:linux-tests --filter "FullyQualifiedName~TelegramToDeliveryAcceptanceTests|FullyQualifiedName~WhisperAcceptanceTests|FullyQualifiedName~AcceptanceMediaTests|FullyQualifiedName~MediaOracleTests" -- xUnit.ParallelizeTestCollections=false
```

Параллельность тестовых коллекций отключается только аргументом этого запуска,
чтобы проверка соответствовала последовательному монолиту. Настройки CI не добавлены.
При необходимости сохранить синтетические артефакты для диагностики можно явно задать
`ACCEPTANCE_RETAIN_ARTIFACTS=1`: это только переключатель тестового Fixture,
по умолчанию временные задания удаляются. Они не являются пользовательскими результатами.

Реальный DeepSeek, реальные Telegram receipt и фактические расходы этим запуском
не подтверждаются. Для оставшейся части #103 нужны заполненная локальная
`.env.docker` и отдельное разрешение владельца на реальные вызовы/доставку.
До принятого положительного реального результата #103 OAuth PoC не начинается.

Результат первого реального прогона и обнаруженное расхождение тарифного окна
зафиксированы отдельно в [отчёте реальной приёмки](issue-103-docker-real-acceptance.md).
Технический успех первого Job не заменяет проверку корректности финансового учёта.
Повторный Job получил корректную финансовую запись и подтверждённую `/resend`-доставку;
после согласованной операции `delivery-complete` итоговый Evidence V2 имеет `Passed`.
История исходной ошибки сохранена; ограниченный Host остановлен.

Финальная объединённая Linux-матрица с подготовленными медиа и моделью завершилась
успешно: **94 пройдено, 0 ошибок, 0 пропусков** (Bot 32, integration 24, unit 38).
В ней вместе проверены сценарии 1/нескольких источников, речь/тишина, rotation,
24/30/60 FPS, corrupt/unsupported input, настоящая транскрипция, сохранённый план,
critic/QA, bytes/SHA-256 тестовой доставки, повтор доставки, SIGTERM и восстановление.
Продолжительность Bot-части — 9 минут 58 секунд, integration — 28 секунд.
Это локальное доказательство с тестовыми планировщиком/Telegram, не замена реальной #103.

Один final MP4 сценария с настоящим Whisper дополнительно выгружен из контейнера
и независимо проверен Windows FFprobe/FFmpeg: H.264 + AAC, 1080x1920, 30 FPS,
16,448 секунды, 8 191 764 байта, полный decode успешен. SHA-256 совпал с записью
артефакта и проверенными байтами тестовой доставки:

```text
b232085d7765defed727bc87d26c80353e73674d1ddd3d6c05fd358c3a429673
```

Копия сохранена вне Git в временном каталоге агента под именем
`vf-103-real-whisper-final-c8c8ed17-verified.mp4`. Это синтетический результат,
не пользовательский материал и не реальная Telegram-публикация.

## Исправление создания шаблона в Linux

После запуска бота обнаружены последовательные блокеры создания профиля:
Windows-only проверка `node.exe`, отсутствие Mimic в образе, поиск CV-worker в
workspace вместо каталога установленных Python workers и несовпадающий формат
GUID сессии в хранилищах intake и vision. Исправление использует `node` на Linux,
пакет `mimic-reels-mcp@0.4.0` из `tools/mimic-runtime/package-lock.json` и единый
формат GUID `N` существующего intake store. Схема SQLite не меняется.

Образ задаёт `Mimic__NodePath=/usr/local/bin/node` и
`Mimic__ServerEntryPath=/opt/video-factory/mimic-runtime/node_modules/mimic-reels-mcp/dist/index.js`.
CV-worker располагается рядом с настроенным `Whisper:WorkerPath`.
Проверки целостности пакета, схемы MCP, traversal и symlink сохраняются.

Проверка контейнера без внешней сети:

```powershell
docker build --build-arg BROWSER_CACHE_IMAGE=ai-video-factory:local --target linux-tests -t ai-video-factory:mimic-tests .
docker run --rm --init --network none --cpus 4 --memory 8g -e MIMIC_CONTAINER_TEST=1 ai-video-factory:mimic-tests --filter "FullyQualifiedName~MimicContainerTests|FullyQualifiedName~StyleProfileContainerTests|FullyQualifiedName~MimicMcpReferenceStyleStructureAnalyzerTests|FullyQualifiedName~MimicMcpProcessLifetimeTests|FullyQualifiedName~SqliteStyleVisionStoreTests|FullyQualifiedName~CreateStyleProfileUseCaseTests|FullyQualifiedName~StyleProfileCreationWorkerTests"
```

`MimicContainerTests` использует настоящий закреплённый MCP-сервер и синтетический
MP4. `StyleProfileContainerTests` запускает настоящий Host с отдельной SQLite,
Mimic, FFmpeg и Python CV, создаёт профиль V3 и проверяет его через новый экземпляр
store. Vision HTTP заменён локальным HTTPS-сервером с фиксированным ответом;
временный сертификат доверяется только дочерним тестовым процессом. Настоящие
DeepSeek и Telegram этим тестом не подтверждаются. Без `MIMIC_CONTAINER_TEST=1`
эти два контейнерных сценария не выполняются.

Проверено 21 декабря 2026 года: Linux-набор — 42 пройдено (Host 8,
integration 6, unit 28), Windows-набор — 40 пройдено, сборки обеих платформ
без предупреждений и ошибок. Дополнительно пройден Linux-тест запрета пути
через symlink с существующим нативным `node`. Первоначальная Windows-сборка
была прервана лимитом оболочки в 20 секунд; повтор с достаточным временем и
`-m:1` успешен. Рабочий образ пересобран, бот пересоздан с сохранёнными томами
и согласованным proxy; `healthy` и `getMe` подтверждены. Повторное создание
профиля из пользовательского референса в Telegram требует новой явной попытки;
старые failed intake не переписывались.

Файлы исправления: `Dockerfile`, `.dockerignore`, `tools/mimic-runtime/package.json`
и `package-lock.json`; `VideoFactoryHost.cs`; `MimicMcpAdapterOptions.cs`,
`MimicMcpReferenceStyleStructureAnalyzer.cs`, `SqliteStyleVisionAttemptStore.cs`,
`SqliteStyleVisionApprovalStore.cs`; тесты `MimicMcpReferenceStyleStructureAnalyzerTests`,
`MimicMcpProcessLifetimeTests`, `SqliteStyleVisionStoreTests`, `MimicContainerTests`,
`StyleProfileContainerTests` и эта инструкция.

## Файлы реализации

Пути во втором столбце указаны относительно каталога в первом.

| Каталог | Изменённые и новые файлы |
|---|---|
| Корень | `Dockerfile`, `docker-compose.yml`, `docker-compose.acceptance.yml`, `.dockerignore`, `.env.docker.example`, `.gitignore`, `README.md` |
| `docs/` | `docker.md`, `issue-103-docker-real-acceptance.md`, `issue-93-recovery-fast-flow.md`, `superpowers/plans/2026-12-20-containerization.md` |
| `src/VideoFactory.Bot/` | `Diagnostics/EnvironmentDiagnostic.cs`, `VideoFactoryHost.cs` |
| `src/Modules/VideoProduction/VideoFactory.VideoProduction.Domain/` | `Jobs/JobProgress.cs` |
| `src/Modules/VideoProduction/VideoFactory.VideoProduction.Application/` | `Analysis/AnalysisService.cs`, `Delivery/DeliveryReceiptStore.cs`, `Delivery/RecoverDeliveredJobUseCase.cs` |
| `src/Modules/VideoProduction/VideoFactory.VideoProduction.Infrastructure/` | `Analysis/AnalysisStageExecutor.cs`, `Rendering/RenderHostProcessAdapter.cs`, `Storage/SqliteDeliveryReceiptStore.cs` |
| `render-host/` | `package.json`, `scripts/prepare-fonts.mjs`, `scripts/smoke-render.ts`, `src/render.ts`, `src/fonts.ts`, `src/templates/DynamicComposition.tsx`, `tests/fonts.test.ts`, `tests/validation.test.ts` |
| `scripts/` | `Test-ContainerRuntime.ps1`, `container-health.py`, `measure-container-render.py` |
| `tests/VideoFactory.Bot.Tests/` | `Acceptance/TelegramToDeliveryAcceptanceTests.cs`, `EnvironmentDiagnosticTests.cs`, `Rendering/RenderHostProcessAdapterTests.cs`, `StartupCommandTests.cs` |
| `tests/Modules/VideoProduction/` | `VideoFactory.VideoProduction.UnitTests/Analysis/AnalysisStageExecutorTests.cs`, `VideoFactory.VideoProduction.UnitTests/Analysis/AnalysisServiceTests.cs`, `VideoFactory.VideoProduction.UnitTests/Delivery/RecoverDeliveredJobUseCaseTests.cs`, `VideoFactory.VideoProduction.IntegrationTests/Processes/SystemProcessRunnerTests.cs`, `VideoFactory.VideoProduction.IntegrationTests/Storage/SqliteDeliveryReceiptStoreTests.cs`, `VideoFactory.VideoProduction.ProcessRunnerFake/Program.cs` |
| `tests/scripts/` | `test_container_health.py`, `check_container_persistence.py` |
