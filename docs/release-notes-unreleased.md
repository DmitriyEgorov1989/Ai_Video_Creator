# Подтверждённый current release после v0.1.0-mvp

## Статус

Current flow подтверждён для выпуска успешным реальным Telegram Job, Evidence V2,
независимой проверкой MP4 и доставкой тех же байтов. Baseline `v0.1.0-mvp`
остановился в Planning и не создал MP4, поэтому comparison issue `#59` честно
остаётся `Failed`, а объективное A/B и слепая субъективная оценка отсутствуют.
Владелец принял это как известное неблокирующее ограничение current release.

## Подтверждено

- current single-source Telegram Job прошёл Evidence V2;
- создан и ровно один раз доставлен MP4;
- SHA-256 и размер final artifact совпали с отправленными байтами;
- FFprobe и полный decode прошли;
- измерены media и resource metrics;
- Comparison Evidence V1 отделяет объективные данные от субъективной оценки.
- FFmpeg 9 `loudnorm` output `-inf/-inf` обрабатывается как подтверждённая цифровая
  тишина; no-speech Telegram-to-delivery acceptance проходит без фиктивных уровней.

## Не подтверждено

- преимущество current output над baseline по качеству;
- baseline/current delta для пауз, повторов, captions, focal marker и звука;
- субъективные оценки hook, смысла, pacing, captions, оформления, звука и общего впечатления;
- focal-marker assertion на project-authored media oracle fixture.

Release и tag допустимы после зелёной финальной проверки, интеграции commit в `main`
и подтверждения совпадения локальной и remote-вершин. Если будущий baseline создаст
MP4, полный objective и blind A/B снова обязателен до заявления о превосходстве.
