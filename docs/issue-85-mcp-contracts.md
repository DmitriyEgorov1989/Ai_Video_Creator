# MCP dependency and versioned contracts: issue #85

## Owner approval

The owner approved the dependency update, public JSON contracts and SQLite migration 23
on 10 December 2026 before production application code was changed.

## Dependency pins

| Item | Pin |
|---|---|
| C# package | `ModelContextProtocol.Core@2.4.1` |
| NuGet repository commit | `668a3f817e379f3b74353328ea75b9ac476c56eb` |
| NuGet SHA-512 | `FSJuHZYGU+DumuNEOY8ITHsIapCiTNxbleEoK7AzRBRApyMjG5cAs3JwQ1hQM+yr8HxcHmu3XoOhb4Z30b+0Tg==` |
| Mimic package | `mimic-reels-mcp@0.4.0` |
| Mimic `gitHead` | `25d1e8f7b8a2f98f960aca376d1ec2290a6e9db0` |
| Mimic npm integrity | `sha512-9qA6Z5Q9xsBkcvJ7lxTvTtSTMRgHJzurLoSdIhOpxEfg+wrHyzjfJ8O721yPxC7vq+17a3c7jUBZRTvA8J6Eag==` |
| Mimic tool schema SHA-256 | `cba68e7557b43bff16485a1a14f326328decabaa811f55b3d6dd025e6d3eb265` |

Only `analyze_reference` is allowed. Mimic Recipe, scaffold, render, review_render and
arbitrary TSX are outside the MVP.

## Contract decisions

`StyleProfile V3` wraps the untrusted Mimic result in an owned DTO. Technical duration
uses milliseconds; shot boundaries use normalized fractions. Only hard-cut shots,
coarse motion categories, BPM and explicit Windows OCR unavailability are retained.
Soft transitions, exact motion vectors, raw beat timestamps, caption content and raw
paths are rejected.

`Edit Plan V6` uses frames for all output timing. It adds hard-cut frame boundaries and
closed motion presets. Exact pan, scale and easing values remain forbidden. Render
Request remains V2 and accepts Edit Plan V3 through V6 so approved historical plans
remain readable.

`Style Similarity V1` contains six equally weighted metrics: normalized cut timing,
normalized shot duration, hard-cut transitions, coarse motion, optional caption bbox
IoU and BPM. `coverageFraction` is the number of measured metrics divided by six. The
`0..100` score uses the same fixed denominator, so a skipped metric never increases the
result. The report records the analyzer identity and `style-similarity-thresholds.v1`.

SQLite migration 23 widens immutable style profile revisions from schema versions 1/2
to 1/2/3 without modifying existing JSON, fingerprints or active selections.
