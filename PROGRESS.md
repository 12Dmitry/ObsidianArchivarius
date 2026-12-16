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
