# Recovery and Fast flow regression: issue #93

## Guarantees

- Mimic analysis uses a stable SHA-256 operation key derived from the reference SHA-256,
  pinned analyzer version, owned contract version, and pinned tool schema SHA-256.
- SQLite migration 24 persists the operation intent before the external tool call. A timeout,
  cancellation, or transport failure after the call starts becomes `UnknownResult`; recovery
  does not call Mimic again. A known failure before the call releases the intent for a later
  explicit attempt.
- Successful analysis is immutable and reusable across intake sessions. Session artifacts are
  still published atomically, and existing legacy session artifacts remain readable.
- Mimic limits include `MaxWorkspaceBytes` in bytes and `StaleWorkingDirectoryHours` in hours.
  Current temporary directories are removed in `finally`; stale `mimic-*` directories are
  removed before a new session without following reparse points.
- A Fast Job without a Style Profile bypasses Style Similarity and therefore does not invoke
  the MCP analyzer. Its existing stage path remains unchanged.
- Delivery persists `sending` before `SendVideo`. If Telegram may have accepted the upload but
  completion was not persisted, recovery reports `DeliveryUncertain` and does not send again.
  A new `/resend` update cannot bypass this barrier.
- `IDeliveryReceiptStore.ReconcileAsync` is the owner-only reconciliation seam, exposed locally
  through `delivery-reconcile`. Confirmation requires `RemoteMessageId`, SHA-256, and byte size
  matching the final artifact; a confirmed absence of delivery releases the barrier for a
  separate explicit `/resend` even when the Job ended as `Failed` at Delivery.
- Acceptance Evidence V2 and Telegram diagnostics distinguish `Confirmed`, `Failed`, and
  `DeliveryUncertain` without adding a new `JobStatus`.

## Evidence

- `StyleProfileInfrastructureAdaptersTests` covers stable operation recovery, successful reuse,
  contextless Style Similarity recovery, known pre-call failure, and partial-output exclusion.
- `MimicMcpReferenceStyleStructureAnalyzerTests` covers one-call timeout behavior, workspace
  budget, stale cleanup, cancellation, and typed failures.
- `DeliveryUncertainRecoveryTests` reproduces the crash window after accepted upload and before
  receipt completion with real SQLite, then verifies that recovery performs no second send.
- `SqliteDeliveryReceiptStoreTests` covers confirmed and failed manual reconciliation.
- `RepeatDeliveryUseCaseTests.NewUpdateCannotBypassUncertainDeliveryIntent` covers a new Telegram
  update after an uncertain primary delivery.
- `CritiqueStageExecutorTests.RenderWithoutObjectiveDefectsAdvancesToVerification` uses a spy to
  prove that Fast flow without a profile makes zero Style Similarity calls.
- Telegram handler, worker, notification, allowlist, and callback tests cover safe user messages
  and idempotent callback behavior.

## Operational limits

- An unresolved Mimic or delivery operation intentionally remains blocked until owner
  reconciliation; there is no blind timeout retry.
- Workspace size is checked before and after the MCP call and every 100 milliseconds during
  session startup and tool execution. The limit is sampled, not an operating-system disk quota.
- Concurrent requests with the same operation key may observe the conservative unknown-result
  barrier while the first request is still active. This favors duplicate-side-effect prevention
  over availability.

Manual delivery reconciliation is local and is not exposed as a Telegram callback:

```powershell
dotnet run --project src/VideoFactory.Bot -- delivery-reconcile `
  --receipt=<receipt-guid> --resolution=failed --reason="Owner checked the Telegram chat"
```

For `--resolution=confirmed`, also provide `--message=<remote-message-id>`,
`--sha256=<uploaded-sha256>`, and `--size=<uploaded-size-bytes>`.

## Завершение восстановленной доставки

Штатный `/resend` сохраняет историческое состояние Job. Если Job завершился
ошибкой именно на Delivery, после ручной сверки и успешной повторной отправки
владелец может явно завершить его отдельной локальной операцией:

```powershell
dotnet run --project src/VideoFactory.Bot -- delivery-complete --job=<job-guid>
```

Оператор предварительно останавливает единственный polling Host и другие команды
доставки этой установки. Операция проверяет final через существующий artifact seam,
успешную receipt V2 для того же Job/Variant/artifact/получателя, непустой remote
message ID, фактические SHA-256 и размер. Незавершённый `sending` блокирует переход.
После проверки выполняется конкурентно проверяемый переход Failed/Delivery →
Completed/Delivery. Повторный запуск проверяет тот же барьер и возвращает
`AlreadyCompleted`. Другие состояния восстановлению этой командой не подлежат.

Команда не запускает hosted services, не применяет миграции и не отправляет файл.
Исходные failed stage attempts, receipt и финансовые записи сохраняются. Код выхода:
0 — завершено или уже завершено, 1 — отказ проверки/конфликт/отсутствие существующей
БД, 2 — неверные аргументы или конфигурация. После операции Evidence собирается
в новый файл обычной командой `acceptance-evidence`.

## Возобновление неудачного рендера

После исправления причины ошибки оператор может явно возобновить только
`Failed / Rendering`, используя уже утверждённую ревизию:

```powershell
dotnet run --project src/VideoFactory.Bot -- render-resume `
  --job=<job-guid> --failed-attempt=<last-permanent-render-attempt-guid>
```

Перед операцией остановите единственный Host. Команда требует существующую БД,
не запускает polling, внешние процессы и миграции. Проверяются последняя завершённая
`Permanent`-попытка для текущего Variant, указатель утверждённой ревизии, Job/Variant/Revision
в плане и SHA-256 его содержимого вместе с presentation/audit. SQLite атомарно сверяет
статус, этап, Variant, ревизию, последнюю попытку и отсутствие начатой очистки.
После перехода старый lease очищается, очередь может захватить Running/Rendering.

Повтор во время Rendering возвращает `AlreadyRunning`; после новой ошибки прежний
`--failed-attempt` отклоняется. История попыток и их номера сохраняются, автоматический
бюджет повторов не обнуляется. Если прежние три попытки исчерпаны, команда разрешает
одну дополнительную: её повторяемая ошибка снова завершит Job как Failed.
После успеха возобновляется обычная цепочка critique → verification → packaging → delivery.
Сохранённый план не переписывается; планировщик DeepSeek этой командой не вызывается.

Код выхода: 0 — `Resumed` или `AlreadyRunning`, 1 — отказ/конфликт/ошибка чтения,
2 — неверные аргументы или конфигурация. `Cancelled`, другие этапы и задания без
проверенного плана не возобновляются. После команды запускается обычный Host.

Для технической ошибки уже начатой критики готового рендера доступна отдельная команда:

```powershell
dotnet run --project src/VideoFactory.Bot -- critique-resume `
  --job=<job-guid> --failed-attempt=<last-permanent-critique-attempt-guid>
```

Она допускает только `Failed / Critique`, проверяет ту же идентичность плана и
атомарно сверяет последнюю попытку именно Critique. Повтор при Running/Critique
возвращает `AlreadyRunning`; команда рендера это состояние не возобновляет.
Готовый render-output заново проверяется штатным Critique executor. Сохранённые
окончательные решения критика не удаляются и не обходятся; штатный перемонтаж,
если его потребует критик, остаётся частью обычного конвейера. Команда сама
не запускает рендер, DeepSeek или доставку и не изменяет ревизию/артефакты.

## Уточнения по ревью #96 и #98

`VideoDeliveryResult.Outcome` различает `Confirmed`, `ConfirmedFailure` и
`UnknownResult`. Потеря ответа транспорта или отмена после начала `SendVideo`
дают `delivery.unknown_result`, сохраняют receipt в `sending` с диагностикой и
запрещают автоматический повтор. Подтверждённый отказ API сохраняется как
`failed`. Существующие сверка SHA-256 отправленного потока, отчёт
`DeliveryUncertain` и ручная сверка владельцем применяются также к потере ответа
без остановки приложения и к явной повторной доставке.

Перед запуском MCP адаптер вызывает `IMediaProbe`: превышение
`MaxReferenceDuration` или отсутствие видеопотока отклоняется до создания сессии.
Фактические измерения результата по-прежнему проверяются повторно.
`TEMP`, `TMP`, `TMPDIR` дочернего процесса направлены в уникальный рабочий
каталог. Превышение `MaxWorkspaceBytes` отменяет текущую операцию, после чего
SDK завершает дерево процессов. Если вызов инструмента уже начался, результат
остаётся `UnknownResult`, без автоматического повтора. Частичный результат не
публикуется. Очистка повторяется при краткой блокировке каталога в пределах
общего срока; оставшийся каталог `mimic-*` подбирается существующей очисткой
по `StaleWorkingDirectoryAge`.

Ограничения: опрос каждые 100 миллисекунд допускает превышение между проверками;
это не файловая песочница и не ограничение памяти процесса. У закреплённого
`ModelContextProtocol.Core@2.4.1` в `StdioClientTransportOptions` отсутствует
настройка предельного размера сообщения. Поэтому `MaxOutputBytes` ограничивает
принятие текста после его материализации SDK, а не пиковую память при чтении
недоверенного ответа. Этот остаточный риск сохранён явно; смена транспорта или
введение системной изоляции в эти исправления не входит.
