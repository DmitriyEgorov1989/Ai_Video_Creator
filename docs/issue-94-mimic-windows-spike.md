# Mimic 0.4.0 Windows spike: issue #94

## Решение

**AdoptWithLimits.** Mimic 0.4.0 пригоден как недоверенный измеритель ограниченного
набора признаков: длительности и технических metadata, жёстких границ сцен, грубой
категории движения внутри уже выделенной сцены и BPM. Он не пригоден как источник
soft transitions, точных motion vectors, raw beat grid или captions на Windows.

Это spike-решение. Оно не добавляет production dependency, публичный JSON-контракт,
SQLite migration или вызов Mimic из приложения.

## Закрепление

| Элемент | Значение |
|---|---|
| npm package | `mimic-reels-mcp@0.4.0` |
| npm `gitHead` | `25d1e8f7b8a2f98f960aca376d1ec2290a6e9db0` |
| npm integrity | `sha512-9qA6Z5Q9xsBkcvJ7lxTvTtSTMRgHJzurLoSdIhOpxEfg+wrHyzjfJ8O721yPxC7vq+17a3c7jUBZRTvA8J6Eag==` |
| npm shasum | `125d9c842423b72031c16a39200849e72925a4b4` |
| MCP tool | только `analyze_reference` |
| tool schema SHA-256 | `cba68e7557b43bff16485a1a14f326328decabaa811f55b3d6dd025e6d3eb265` |
| ОС | `Microsoft Windows NT 10.0.26300.0` |
| Node / npm | `24.15.0` / `11.12.1` |
| FFmpeg | `9.0.2-full_build-www.gyan.dev` |

У репозитория Mimic нет тега `v0.4.0`; опубликованный npm package содержит `gitHead`,
поэтому pin основан на package metadata и соответствующем release commit, а не на
текущем `main`.

## Методика

`scripts/Prepare-MimicWindowsSpikeMedia.ps1` создаёт три project-authored MP4 по
разметке `tests/scripts/fixtures/mimic-0.4.0-windows-ground-truth.json`. Каждый файл
имеет 360×640 пикселей, 30 кадров/с, H.264/AAC, проходит FFprobe и полный decode с
`-xerror`. Пользовательские и сторонние материалы не используются.

Каждый fixture проанализирован 3 раза, всего 9 запусков. Runner выполняет MCP
handshake, проверяет версию и schema hash, вызывает только `analyze_reference`,
ограничивает wall-clock deadline и атомарно пишет локальный результат. Raw output,
абсолютные пути, strips и MP4 остаются в исключённом каталоге `data/`.

## Измерения

| Fixture | Ground truth | Результат 3 запусков | Время, секунды |
|---|---|---|---|
| `hard-cuts-motion` | cuts `2,00` и `4,00`; pan, zoom, static; 120 BPM | boundaries MAE `0,00`; pan, zoom+pan, static; 120 BPM | `3,262`; `3,770`; `3,936` |
| `transitions-captions` | dissolve `0,50`, wipe-left `0,50`; text; 120 BPM | обе soft transitions пропущены; ложный pan всей сцены; captions `Unavailable`; 120 BPM | `1,764`; `1,967`; `1,697` |
| `different-duration` | 9 секунд; static; 90 BPM | 9 секунд; static; 90 BPM | `2,081`; `1,837`; `1,728` |

StyleSpec побайтово стабилен после canonical JSON normalization внутри каждой
тройки: `9/9`, или `100%`. Среднее wall-clock время равно `2,449 секунды`, диапазон
от `1,697` до `3,936 секунды`.

RMS fallback правильно восстановил BPM `120` и `90`, но создавал близкие дубли
beat timestamps вокруг одного синтетического импульса. Поэтому BPM допустим, а raw
beat grid без дополнительной нормализации не допускается.

OCR использует macOS Vision и на Windows во всех 9 запусках вернул `captions: null`.
Это трактуется как `Unavailable`, а не как отсутствие текста.

## Timeout

Реальный Mimic запущен с deadline `1 миллисекунда`. Runner вернул `TimedOut` за
`0,510 секунды`, включая запуск и принудительную остановку; после проверки осталось
`0` процессов Mimic. Отдельный автоматизированный тест создаёт зависший дочерний
Node-процесс и подтверждает остановку всего process tree.

## Ограничения полей

Допустимо для будущего StyleProfile V3:

- analysis duration, dimensions и FPS только как provenance metadata;
- shot boundaries только для обнаруженных hard cuts;
- coarse motion category только внутри уже выделенного hard-cut shot;
- BPM;
- captions availability `Unavailable` с причиной Windows OCR.

Допустимо для будущего Edit Plan V6:

- hard-cut boundaries;
- закрытый motion preset по coarse category, но не прямое копирование измеренного
  `scaleTo`, `panX`, `panY` или `easing`.

Допустимо для будущего Style Similarity V1:

- duration delta;
- hard-cut boundary error;
- coarse per-shot motion category match;
- BPM delta;
- coverage и skipped reason для недоступных метрик.

Исключено из MVP: soft transition kind/duration/direction, exact motion vector,
raw beat timestamps, Windows caption content/geometry, `overlayChanges`, raw paths,
Mimic Recipe, scaffold, renderer и произвольный TSX.

Машиночитаемый безопасный агрегат находится в
`docs/issue-94-mimic-windows-spike.json`.
