# Video Production

Video Production описывает подготовку одного-пяти пользовательских материалов,
создание одного монтажного варианта и доставку проверенного результата. Несколько
вариантов являются последующим расширением.

## Language

**Job**:
Один запрос пользователя на производство одного видео из одного-пяти исходных материалов.
_Avoid_: Task, request, batch

**Variant**:
Один самостоятельно воспроизводимый результат монтажа внутри Job.
_Avoid_: Version, copy

**Artifact**:
Неизменяемый входной, промежуточный или итоговый файл, известный системе по идентификатору.
_Avoid_: Blob, arbitrary file

**Revision**:
Неизменяемая редакция анализа, плана или утверждаемого документа.
_Avoid_: Mutable version

**Original**:
Неизменённый материал, полученный от пользователя.
_Avoid_: Source file

**Master**:
Нормализованный или очищенный материал, из которого разрешено строить монтаж.
_Avoid_: Original, output

**Allowed Segment**:
Утверждённое анализом сопоставление интервала Original с интервалом Master, которое можно использовать в монтаже.
_Avoid_: Arbitrary clip, invented timestamp

**Edit Plan**:
Версионированное детерминированное описание одного Variant, ссылающееся только на известные Artifacts и Allowed Segments.
_Avoid_: Prompt, React composition

**Editing Skill Audit**:
Неизменяемая часть ревизии Edit Plan с идентификатором, версией, статусом и причинами решения каждого из 11 настроенных editing skills.
_Avoid_: Reels Critic, runtime log

**Evidence Manifest**:
Версионированная связь утверждённой ревизии и её skill audit с critic/remount chain, render, QA и final MP4.
_Avoid_: Mutable report, user content

**Comparison Evidence**:
Версионированный отчёт, который раздельно хранит объективные измерения baseline/current,
субъективную оценку и явно пропущенные проверки. Отсутствующие измерения обозначаются
`null`, а не нулевыми значениями.
_Avoid_: Release approval, Acceptance Evidence

**Output Timeline**:
Последовательность кадров итогового Variant.
_Avoid_: Original timeline, master timeline

**Stage**:
Предметный этап производства, например Analysis, Planning, Rendering или Delivery.
_Avoid_: Status

**Status**:
Положение Job относительно выполнения: ожидает, выполняется, ждёт подтверждения или завершено.
_Avoid_: Stage
