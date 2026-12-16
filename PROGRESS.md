# Progress

## Initial Setup
- [x] Create solution with projects:
  - `src/SecondBrain.Core`
  - `src/SecondBrain.Infrastructure`
  - `src/SecondBrain.Cli`
  - `tests/SecondBrain.Tests`
  - `tests/SecondBrain.Tests.Live`
- [x] Configure `Directory.Build.props` (net10.0, nullable, warnaserror, implicit usings)
- [x] Configure `Directory.Packages.props` (CPM)
- [x] Configure `global.json`
- [x] Add `NoteMetadata.cs` and related records to `src/SecondBrain.Core/Model/NoteMetadata.cs`
- [x] Pass Gate: `dotnet build SecondBrain.slnx -warnaserror; dotnet test SecondBrain.slnx --no-build --verbosity normal`

## Milestone T1
- [x] T0: Scaffold solution & core setup (`DONE`)
- [x] T1 (P1): Core contracts & initial setup verified (`DONE`)
- [x] P2: DONE add FrontmatterCodec with unknown keys, canonical order and golden tests
- [x] P3 DONE
- [x] P4 DONE 

## Milestone Integration (feat/integrate-eval-and-dedup)
- [x] Merge `origin/fix/link-eval-runner-tests` — гейтинг LLM-арбитража дедупа по вызываемому + контекст up-карт в промпте LlmTop5Filter (`[type:map]`)
- [x] Merge `origin/t0-eval-honest-green-gate` — честная `LinkPrecisionAt5Related`, `RejectedHallucinations` из rejected ordinals, sweep порогов дедупа от 0.62, трекинг `SecondBrain.slnx`, `RUNS.md`, дроп `SecondBrain.sln.DotSettings.user`
- [x] Merge `origin/tb/dedup-cascade-honest-features` — пайплайн `DedupCandidateFeatures` (title/folder/noteType/snippet из корпуса), таймаут арбитража 5 с через `TimeProvider`, дедуп пар `(caseId, config)` с `configName` в `DedupPairRecord`
- [x] Интеграционные правки: сигнатура `DedupCascade.DecideAsync(input, allowArbitration=false, ct)` — арбитраж выключен по умолчанию; связка `UpMapTitles` в `LinkEvalRunner` (заголовки up-карт — только контекст промпта, в выбор keep не входят); имена параметров теста приведены к замороженному контракту `LinkCaseEvaluation`
- [x] Gate: `dotnet build SecondBrain.slnx -warnaserror` — 0 warnings; офлайн-прогон `dotnet test` — 236/236 зелёные (`Tests.Live` требует Ollama, исключены); CLI smoke `eval` офлайн работает
- [x] Замороженный `SecondBrain.Core` не изменён; форматы заметок (frontmatter, `<!-- brain:X:begin/end -->`) без изменений

## Трек TA2 — по-кандидатный LLM-фильтр top-5 (ta2-per-candidate-llm-filter)
- [x] `LlmTop5PrecisionFilter` переведён на по-кандидатный режим: одна заметка-кандидат = один короткий бинарный вызов `ExtractAsync<LlmRelatedVerdict>` (профиль `extract`, `T=0.15`, ответ строго `{"related":true|false}`); `LlmKeepSelection` удалён
- [x] Fallback по-кандидатно: пустой ответ / битый JSON / `Related=null` / исключение / таймаут 5 с per-attempt → кандидат СОХРАНЯЕТСЯ (паритет с H+G по каждому кандидату); полный отказ LLM = побитовый top-5 H+G (`UsedFallback=true`)
- [x] Семантика полей: `RejectedOrdinals` = явно отклонённые кандидаты (related=false); `RawResponse` = компактный NDJSON по строкам `{"ordinal":N,"related":bool}` / `{"ordinal":N,"error":"…"}`; `ParseError` = сводка сбоев; `PromptTokens` = сумма по всем вызовам
- [x] `MaxConcurrency` — глобальный гейт одновременных LLM-вызовов (и по кандидатам одного кейса, и между запросами `FilterBatchAsync`); per-attempt CTS-таймаут сохранён; бюджеты: системный промпт ≤ 400 симв., юзер-промпт одного вызова ≤ 500 симв. (детерминированная подгонка выжимки)
- [x] Раннер — только трейс-поля: `LlmParsedSelection` заполняется сводкой оставшихся путей, лейбл трейса `LLM RejectedCandidates`, док-комментарий `RejectedHallucinations` (теперь = явные отклонения; порядковых галлюцинаций в новом режиме структурно нет)
- [x] Тесты переписаны: фильтр — микс вердиктов / полный отказ / `related=null` / битый JSON / таймаут кандидата / бюджеты промптов / `MaxConcurrency` (кейс и батч) / NDJSON-формат / пустой список кандидатов / стабильность; раннер — мок `LlmRelatedVerdict`, по-кандидатные промпты (≤ 500 симв., без `[type:map]`), новые трейс-лейблы
- [ ] `dotnet build SecondBrain.slnx -warnaserror && dotnet test` — прогон на стороне пользователя (в этой сессии недоступен), итерируем по выводу до зелёного
## Track TD — MarkdownChunker: вариант `title_once` и набор конфигов (track/td-chunker)
- [x] `MarkdownChunker.VariantTitleOnce = "title_once"`: заголовок заметки только в первом чанке заметки, крошка родительских заголовков — в каждом чанке; правило первого чанка зафиксировано в xml-doc и тестом
- [x] `MarkdownChunker.BuildEmbedText(..., bool isFirstChunkOfNote = true)` — существующие сигнатуры и `TextProcessingAndChunkerTests` не сломаны; `BuildEmbedTexts` строит тексты для всех чанков одной заметки
- [x] `LinkEvalRunner.ChunkerAblationConfigs` — четыре конфигурации `H+G:{variant}` (Lexical+Vector+Graph, Llm=false), отличаются только `ChunkTextVariant`; `StandardAblationConfigs` без изменений
- [x] `LinkEvalRunner` прокидывает `isFirstChunkOfNote` в тексты эмбеддинга (первая строка пути в выборке `ORDER BY path, chunk_index`)
- [x] CLI: `eval --live --chunk-variants` (новый флаг, старое поведение `eval --live` сохранено); `--chunk-variants` без `--live` — ошибка
- [x] `tests/SecondBrain.Tests/Indexing/ChunkerVariantsTests.cs` — 5 тестов (4 варианта на многосекционной заметке, отсутствие frontmatter/тегов, идентичность `ChunkId`, состав `ChunkerAblationConfigs`, прогон раннера с четырьмя вариантами)
- [x] Gate: `dotnet build SecondBrain.slnx -warnaserror` — 0 warnings; `dotnet test --filter "FullyQualifiedName!~Tests.Live"` — 245/245 зелёные

---
| Этап | Что уже собрано и проверено | Ключевая гарантия |
| :--- | :--- | :--- |
| **T0 + T1 (P1)** | `SecondBrain.slnx` (.NET 10), 5 проектов, CPM, `AGENTS.md`, правила Continue, весь замороженный `SecondBrain.Core` (Appendix A). | Строгая граница `Cli → Infrastructure → Core`, `TreatWarningsAsErrors`, контракты заморожены. |
| **P2 (Кодек)** | `Slugger` (RU→ASCII, ё/й до FormD, ≤60, коллизии) + `FrontmatterCodec` (YamlDotNet, UnknownKeys, порядок ключей, CRLF/LF). | Метаданные и неизвестные YAML-ключи переживают round-trip; `updated` сам не меняется. |
| **P3 (Хранилище и откат)** | `ManagedBlockCodec`, `VaultPathPolicy`, `AtomicWriter` (`File.Replace`/`File.Move`), `FileSystemVaultStore` (100 циклов CAS `ExpectedHash`), `JsonlWriteJournal` + `WritePlanExecutor`. | Ручные правки вне `<!-- brain:X:begin/end -->` неприкосновенны байт-в-байт; сбой в середине `WritePlan` автоматически откатывает заметку и обратную ссылку. |
| **P5 (Eval-контур и метрики)** | `LinkEvalRunner` (абляции L/V/H/H+G/H+G+LLM, переиспользование векторов и кэшей между конфигурациями, trace log/ndjson + отчёты json/md в `.brain/eval/`), `LinkMetricsCalculator` (Recall@10, MRR, LinkP@5, hard negatives, up-map, mentions, stability, sweep порогов дедупа), `EvalReportWriter`, `GoldDatasetLoader`, CLI `eval` / `--live` / `--compare`. | Метрики воспроизводимы офлайн (моки LLM/эмбеддера, фиксированный `TimeProvider`); gold-набор `tests/gold` (34 заметки / 38 кейсов); отчёты пишутся атомарно через `AtomicWriter`. |
| **P6 (Дедуп, LLM-фильтр, гейт)** | `DedupCascade` (единая граница серой зоны `GrayZoneFloor=0.70`, LLM-арбитраж только для LLM-конфигураций, безопасный «new» без арбитража), `DedupPairDataset`, `LlmTop5Filter` (closed world `{"keep":[номера]}`, fallback на детерминированный top-5), `EvalRegressionGate` (H+G: Recall@10≥0.89, MRR≥0.98, UpMap≥0.99, Mention≥0.84, LinkP@5Related≥0.30, P95≤300 мс), честная метрика `LinkPrecisionAt5Related` (среднее по кейсам только по gold Related), бейзлайн 2026-11-27 в `RUNS.md`. | Арбитраж серой зоны гейтится на `cfg.Llm`; галлюцинации LLM отсекаются closed-world валидатором и считаются в `RejectedHallucinations`; регрессию ловит гейт на каждом прогоне; бейзлайны фиксируются строками и не перезаписываются. |
| **Интеграция (feat/integrate-eval-and-dedup)** | Последовательное слияние трёх параллельных веток: `DedupCascade` с дефолтом `allowArbitration=false` и таймаутом арбитража 5 с через `TimeProvider`; пайплайн `DedupCandidateFeatures` (title/folder/noteType/snippet из корпуса); `DedupPairRecord` с `configName`; связка `UpMapTitles` — заголовки up-карт в промпте LLM-фильтра только как контекст `[type:map]`, в выбор keep не входят. | Одна ветка = зелёные `dotnet build -warnaserror` и 236/236 офлайн-тестов; арбитраж выключен по умолчанию и гейтится на `cfg.Llm`; замороженный `SecondBrain.Core` не тронут; форматы заметок (frontmatter / managed-блоки) без изменений. |
| **TA2 (по-кандидатный LLM-фильтр)** | `LlmTop5PrecisionFilter` в бинарном по-кандидатном режиме: один кандидат = один вызов `{"related":true\|false}` (T=0.15), fallback по-кандидатно (сбой вызова → кандидат сохраняется, полный отказ = побитовый H+G top-5), NDJSON-диагностика по вызовам, глобальный гейт `MaxConcurrency` на одновременные вызовы, бюджеты промптов (системный ≤ 400, юзер ≤ 500 симв.), раннер — только трейс-поля (`LLM RejectedCandidates`, `LlmParsedSelection`-сводка). | Максимально простая задача для 7B-модели (анти-паттерн 2026-11-27 — 74% пустых ответов на широком промпте — снят); паритет с H+G по каждому кандидату; closed world сохранён (`OutOfCandidateLinks=0`); офлайн-тесты без Ollama (NSubstitute, детерминированный `TimeProvider`). |
| **TF-M (автосбор метрик)** | `MetricsRunRecorder` (Infrastructure/Eval): append-only журнал прогонов `<vault>/.brain/metrics/runs.jsonl` (JSONL, схема `metrics-run/1`); запись строится из объекта `LinkEvalReport` + вердикта `EvalRegressionGate` — run_id, время (TimeProvider), mode (offline/live/live-chunk-variants), git-коммит, манифест корпуса, модель/профиль/промпт-хэш, по-конфигные метрики, гейт PASS/FAIL + failures; CLI `eval --metrics-log [--metrics-log-path]`, env `SECONDBRAIN_METRICS_LOG=1`, `eval --metrics-report [--last N]` — таблица в колонках RUNS.md. | Числа пишутся из самого отчёта (без пересчёта, пороги не дублируются); фиксация бейзлайна в RUNS.md остаётся осознанным действием человека (AGENTS §7); Core не тронут, новых зависимостей нет; append через FileStream+flush-to-disk (паттерн `JsonlWriteJournal`); build 0 warnings, 260/260 офлайн-тестов. |
---

Сценарий        Статус на T4c-1 Что уже умеет движок / что откроется после T4c-2
Заметки (capture) без LLM       Логика готова и протестирована  Парсинг >> folder: / >> type: / >> #tag / >> map: / >> alias: / >> url:, транслит-слаг ≤60, уникальный ID, dry-run diff по умолчанию, атомарная запись + мгновенный индекс FTS5 при --apply. После T4c-2 — запуск одной командой из терминала.
Дневник (diary) без LLM Логика готова и протестирована  Автофайл 20_Areas/Diary/YYYY-MM-DD.md, append записи с якорем ^e-HHMM (и ^e-HHmm-2 при коллизии в ту же минуту), чанкинг by_entry, мгновенная индексация. После T4c-2 — быстрый ввод из консоли + --stats.
Русский полнотекстовый поиск (search)   Индекс готов и протестирован    ё→е + RuStemmer (основы ≥3 для trigram), защита от спецсимволов в MATCH, fallback для <3 символов, мягкие бусты тегов/типов/префиксов вместо жёсткого WHERE. После T4c-2 — ранжированная выдача в терминале со сниппетами.
Безопасная запись, UnknownKeys, ManagedBlocks, откат    Полностью готово (P2–P3)        Чужие YAML-поля не теряются, updated не трогается без повода, ручные правки вне <!-- brain:X:begin/end --> неприкосновенны, мульти-операции откатываются целиком (WritePlanExecutor + JsonlWriteJournal).
CLI (doctor / show / rebuild-index)     Следующий шаг (T4c-2)   Пока Program.cs — заглушка. Сделаем самописный диспетчер (~80 строк, без System.CommandLine).
LLM, bge-m3, Eval/абляция, Insight      Дальше (P5–P8)  Пока нет локальных моделей (Ollama), векторного поиска vec0/RRF, контура метрик §8 (LinkEvalRunner) и сценария инсайтов.
## Трек TC (track/tc-mentions2)
- [x] Резолвер упоминаний вынесен из `LinkEvalRunner` в `src/SecondBrain.Infrastructure/Linking/MentionResolver.cs` (контракт `Resolve(inputText, retrievedTop10, corpusByPath)`); индекс алиасов строится один раз в конструкторе.
- [x] Падежные формы полных имён: n-граммы 1–3 токена по основам `RuStemmer` + падежная основа для коротких имён; перекрытые под-спаны не резолвятся отдельно.
- [x] Коллокации «прилагательное + существительное» из заголовков («ранний/поздний Витгенштейн») бьют униграмму по длине спана.
- [x] Тесты: `tests/SecondBrain.Tests/Linking/MentionResolverTests.cs` (без Ollama).
 - [x] Оффлайн-эвал: build+test и `eval` прогоняет пользователь; цель MentionAccuracy ≥ 0.95.

## Анализ регрессии резолвинга упоминаний (`MentionResolver`)
- [x] Зафиксирован анализ детерминированного поведения резолвера упоминаний в отдельном документе: [docs/eval/mention-resolution-regression.md](docs/eval/mention-resolution-regression.md). Рассмотрены причины смещения приоритета для неоднозначного упоминания «SecondBrain» в кейсе `m-person-tech` конфигурации `L` на карту архитектуры и обновлен тест в `LinkEvalRunnerTests.cs`.

## Трек TF-M — автосбор метрик (`feat/metrics-autolog`)
- [x] `MetricsRunRecorder` (Infrastructure/Eval): append-only JSONL-журнал прогонов `<vault>/.brain/metrics/runs.jsonl` (схема `metrics-run/1`; паттерн `JsonlWriteJournal` — FileStream Append + flush-to-disk, без `File.AppendAllText`)
- [x] Запись строится из объекта `LinkEvalReport` + вердикта `EvalRegressionGate` — числа не пересчитываются, пороги не дублируются; в записи: run_id, at (TimeProvider), mode (offline | live | live-chunk-variants), git-коммит, манифест корпуса, модель/профиль/промпт-пак/хэш, cases/corpus, гейт PASS/FAIL + failures, по-конфигные метрики (Recall@10, MRR, честный LinkPrecisionAt5Related, UpMap, Mention, HardNegTop5, FalseMerges/Splits, OutOfCandidateLinks, RejectedHallucinations, Stability, ArbitrationRate, P95Ms, PromptTokens), пути отчётов json/md
- [x] CLI: `eval --metrics-log [--metrics-log-path <path>]` — автозапись прогона; env `SECONDBRAIN_METRICS_LOG=1` включает запись без флага; `eval --metrics-report [--last N]` печатает таблицу в колонках RUNS.md (строка бейзлайна фиксируется человеком — осознанное действие по AGENTS §7); при `--json` подтверждение пишется в stderr, JSON-выход не ломается
- [x] Тесты: `MetricsRunRecorderTests` (маппинг всех полей, вердикт гейта в записи, round-trip JSONL, TakeLast, формат таблицы RUNS.md, отсутствие файла) + CLI-smoke: `--metrics-log` пишет ровно одну строку, `--metrics-report` рендерит таблицу
- [x] Gate: `dotnet build SecondBrain.slnx -warnaserror` — 0 warnings; `dotnet test --filter "FullyQualifiedName!~Tests.Live"` — 260/260 зелёные; ручной CLI-прогон: `--metrics-log`, `SECONDBRAIN_METRICS_LOG=1`, `--metrics-report` работают; Core не тронут; новых зависимостей нет
