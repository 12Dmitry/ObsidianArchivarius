# AGENTS.md — ObsidianArchivarius (SecondBrain)

Источник правил для агентов и людей, работающих с репозиторием. Файл читается в начале
сессии: держите его коротким и правдивым. Устаревшее правило исправляется отдельным PR,
а не молча.

Актуализировано: 2026-12-08.

## 1. Что это

`ObsidianArchivarius` (внутреннее имя **SecondBrain**) — локальный «архивариус» для
Obsidian: захват заметок и дневника, русский полнотекстовый и гибридный поиск, автолинки
`[[wiki]]`, дедупликация, up-map'ы и резолв упоминаний. Всё работает локально: SQLite и
Ollama, облачных вызовов нет. CLI-команда — `secondbrain`.

## 2. Стек (фактический; не добавлять обёртки поверх него)

- .NET `net10.0`, `Nullable=enable`, `TreatWarningsAsErrors=true`, центральный менеджер
  пакетов (`Directory.Packages.props`), решение `SecondBrain.slnx`.
- Проекты: `src/SecondBrain.Core` (замороженные контракты), `src/SecondBrain.Infrastructure`
  (реализация), `src/SecondBrain.Cli` (CLI). Тесты: `tests/SecondBrain.Tests` (офлайн) и
  `tests/SecondBrain.Tests.Live` (живые, только с Ollama). Gold-набор:
  `tests/gold/corpus.yaml` (34 заметки) и `tests/gold/links.yaml` (38 кейсов).
- Зависимости (исчерпывающе): `YamlDotNet`, `Microsoft.Data.Sqlite` + `sqlite-vec`,
  `System.Text.Json`, `Spectre.Console` / `Spectre.Console.Cli`, `xUnit` + `FluentAssertions`
  + `NSubstitute`, `Microsoft.Extensions.*` (Logging.Abstractions, Options, DI, Hosting).
- LLM и эмбеддинги — **собственные** контракты в `SecondBrain.Core.Ports`:
  `IChatClient` (`ExtractAsync<T>`, `CompleteAsync`), `IChatRouter` (`Resolve(profile)`,
  `Describe(profile)`), `IEmbeddingClient`. Реализации — `OllamaChatClient` и
  `OllamaEmbeddingClient` поверх `HttpClient` + `System.Text.Json`; `HttpCassettes` —
  кассеты для офлайн-тестов.
- Модели: эмбеддинги `bge-m3` (1024-d, CPU `num_gpu:0`, без префиксов, `truncate:false`);
  LLM `hf.co/t-tech/T-lite-it-2.1-GGUF:Q4_K_M` через Ollama, профиль `extract`
  (`T=0.15`, `presence_penalty=0.0`, формат `json_schema`).
- **Запрещены**: `Microsoft.Extensions.AI`, `OllamaSharp`, `System.CommandLine`, MCP,
  Qdrant, Obsidian Local REST API, `nomic-embed-text`, агентные циклы на 50+ tool-call,
  `cron`. Новые NuGet — только с явного одобрения в задаче.

## 3. Карта кода

`src/SecondBrain.Core` — заморожен (см. §5, правило 1):

- `Ports/Ports.cs` — `IVaultStore`, `IVaultIndex`, `IChatClient`, `IChatRouter`,
  `IEmbeddingClient`, `IEmbeddingQueue`, `IMapGraph`, `IPrivacyGate`, `IUseCaseHandler`,
  `IWriteJournal`, `IElicitationSessionStore` и связанные record'ы.
- `Model/NoteMetadata.cs`, `Eval/EvalContracts.cs`, `Linking/RelationContracts.cs`,
  `Recipes/UseCaseRecipe.cs`, `Tags/`.

`src/SecondBrain.Infrastructure`:

- `Vault/` — безопасная запись: `AtomicWriter`, `FileSystemVaultStore`, `FrontmatterCodec`,
  `ManagedBlockCodec`, `Slugger`, `VaultPathPolicy`, `WritePlanExecutor`, `JsonlWriteJournal`.
- `Indexing/` — `SqliteVaultIndex` (FTS5 + векторы + граф), `MarkdownChunker`,
  `RuNormalizer`, `RuStemmer`, `RrfMerger`, `SimdCosine`, `SqliteEmbeddingQueue`,
  `GoldDatasetLoader`.
- `Graph/SqliteMapGraph.cs` — up-map'ы и рёбра заметок.
- `Ollama/` — `OllamaChatClient`, `OllamaEmbeddingClient`, `HttpCassettes`.
- `Eval/` — `LinkEvalRunner`, `LinkMetricsCalculator`, `EvalReportWriter`,
  `EvalRegressionGate`.
- `Linking/` — `DedupCascade`, `DedupPairDataset`, `LlmTop5PrecisionFilter`.
- `Capture/` — `LocalCaptureService` (capture и diary).

`src/SecondBrain.Cli/CliApp.cs` — самописный диспетчер аргументов, без
`System.CommandLine`.

## 4. Архитектурные решения

- **Поиск гибридный**: FTS5 `trigram` (поэтому `RuStemmer` держит основу ≥ 3 символов) +
  векторы `bge-m3` в `chunk_vectors` (`SimdCosine`) + слияние `RrfMerger` (`k=60`) +
  однопрыжковый буст по граф-рёбрам (`edges`, `SqliteMapGraph`).
- **Чанкинг**: `MarkdownChunker`, текущий вариант `title_header`; YAML-шапка и теги никогда
  не попадают в текст эмбеддинга; `ChunkId = sha256(path + "#" + anchor)`; кэш эмбеддингов —
  по криптографическому отпечатку контента и модели.
- **Безопасная запись**: файлы — только через `AtomicWriter`; CAS по `ExpectedHash`;
  `WritePlan` + `JsonlWriteJournal` откатывают заметку при сбое; ручные правки вне
  `<!-- brain:X:begin/end -->` неприкосновенны; чужие YAML-ключи сохраняются, `updated`
  не меняется без причины.
- **Захват**: `UseCaseRecipe` + `IUseCaseHandler`; dry-run по умолчанию, запись только с
  `--apply`; дневник — `20_Areas/Diary/YYYY-MM-DD.md` с якорями `^e-HHMM`.
- **Детерминированные решения**: резолв упоминаний и up-map'ы решает код, не LLM.
- **LLM-слой (closed world)**: модель выбирает только из переданных кандидатов (ID `1..N`),
  всё остальное отсекает C#-валидатор (`OutOfCandidateLinks = 0`, `RejectedHallucinations = 0`);
  один вызов на решение, строгая JSON-схема + семантическая проверка; любой сбой — fallback
  на детерминированный результат; сырой ответ и ошибка пишутся в отчёт (`LlmRawResponse` /
  `LlmParseError`).
- **Приватность**: `IPrivacyGate`; облачных вызовов нет по определению проекта.

## 5. Железные правила

1. **`src/SecondBrain.Core/**` заморожен.** Если контракт не подходит — STOP: объясните
   проблему и предложите Contract Change Request словами; Core не править.
2. **Время** — только через `TimeProvider`; запрещены `DateTime.Now` и `DateTimeOffset.UtcNow`.
3. **Файлы** — только через `AtomicWriter`; запрещены `File.WriteAllText` и
   `File.AppendAllText`.
4. **Код**: без `TODO` и `NotImplementedException`; полные компилируемые реализации,
   явные usings; warnings считаются ошибками.
5. **LLM никогда не генерирует** `id`, `path`, `created`/`updated`, `[[wikilinks]]` и вообще
   ничего вне переданного списка кандидатов.
6. **Тесты**: каждый компонент — с xUnit-тестами; всё, кроме `Tests.Live`, проходит
   **без Ollama** (NSubstitute, кассеты).
7. **Зависимости** — только из §2; новые — с одобрения.
8. **Язык**: идентификаторы в коде — английские; промпты, лингвистические ассеты и ответы —
   русские.
9. **Решения** фиксируются заметкой в `80_Decisions` (контекст → решение → альтернативы →
   метрики); up-map'ы живут в `90_Meta/Maps`.
10. **Метрики — арбитр**: улучшение подтверждается прогоном `LinkEval` до/после на том же
    gold-наборе; пороги — в `EvalRegressionGate` (§7).
11. **Время в тестах** — детерминированное: в тестах инжектится фиксированный
    `TimeProvider` (развитие правила 2), реальное время не используется.

## 6. Команды

```bash
dotnet build SecondBrain.slnx -warnaserror
dotnet test SecondBrain.slnx --no-build

# CLI (из корня репозитория)
dotnet run --project src/SecondBrain.Cli -- help
dotnet run --project src/SecondBrain.Cli -- doctor --live        # проверка Ollama и эмбеддера
dotnet run --project src/SecondBrain.Cli -- search "<запрос>" --limit 8
dotnet run --project src/SecondBrain.Cli -- eval                 # офлайн: прогон 1 конфигурации на gold-наборе
dotnet run --project src/SecondBrain.Cli -- eval --live          # живой прогон всех 5 конфигураций абляции
dotnet run --project src/SecondBrain.Cli -- eval --compare a.json b.json # сравнение двух отчётов eval
dotnet run --project src/SecondBrain.Cli -- rebuild-index        # переиндексация хранилища (SQLite)
dotnet run --project src/SecondBrain.Cli -- eval --live --metrics-log # прогон всех конфигов + запись в runs.jsonl
dotnet run --project src/SecondBrain.Cli -- eval --metrics-report <count> # генерация Markdown-таблицы из последних записей журнала
```

Переменные окружения: `SECONDBRAIN_VAULT` (путь к хранилищу), `SECONDBRAIN_OLLAMA_URL`
(адрес Ollama). Отчёты eval пишутся в `.brain/eval/` (`json`, `md`, `trace.log`,
`trace.ndjson`); каталог в `.gitignore`.

CI нет: арбитр качества — локальный прогон `dotnet build SecondBrain.slnx -warnaserror &&
dotnet test SecondBrain.slnx --no-build` (см. §9.3).

Переменные окружения для eval: `SECONDBRAIN_EVAL_GATE_ENABLED` (true/false).

## 7. Метрики и регрессионный гейт

- Конфигурации абляции: `L` (лексика), `V` (векторы), `H` (гибрид), `H+G` (гибрид + граф),
  `H+G+LLM`. Gold: 38 кейсов, корпус 34 заметки.
- Пороги `EvalRegressionGate` для `H+G`: `RecallAt10 ≥ 0.89`, `Mrr ≥ 0.98`,
  `UpMapAccuracy ≥ 0.99`, `MentionAccuracy ≥ 0.84`, `P95Ms ≤ 300`,
  `LinkPrecisionAt5Related ≥ 0.30`; для LLM-конфигураций `RecallAt10` и `Mrr` не ниже
  не-LLM fallback более чем на `0.02`.
- `LinkPrecisionAt5Related` считается только по gold `Related` (без up-map'ов) и хранится
  в DTO отчёта Infrastructure; `LinkPrecisionAt5` в `Core.LinkMetrics` — legacy-поле с общим
  знаменателем.
- **Обновление gold-набора** (`corpus.yaml` / `links.yaml`) — осознанное действие, не «по
  каждому чиху»: только при существенных изменениях ключевых модулей (чанкинг, индекс,
  граф, LLM-слой), отдельным PR с обоснованием и полным перегоном `eval` до/после; счётчики
  в §2 синхронно обновляются. Цель — сохранение возможности сравнения версий системы.
- **Зафиксированные прогоны — бейзлайны для истории**: старые строки бейзлайнов не удаляются
  и не переписываются, новый бейзлайн добавляется отдельной строкой с датой и пометкой
  «актуальный».
- Зафиксированный прогон 2026-11-27, актуальный (профиль `extract`, промпт-пак
  `link-eval-v2`): `H+G` — `Recall@10=0.901`, `MRR=0.986`, `UpMap=1.0`, `Mention=0.84`,
  `LinkP@5=0.305`, `HardNegativeInTop5=0.762`, `P95=276 мс`.

## 8. Известные ограничения (факты, не задачи)

- Дедупликация по одному косинусу не разделяет классы: пары-дубликаты лежат в
  `[0.608..0.797]`, «новые» пары доходят до `0.822`; лучший порог даёт `F1=0.40` (0.74),
  а рабочий порог `0.92` не срабатывает ни разу.
- Широкий LLM-промпт (~1845 токенов на кейс) в конфигурации `H+G+LLM` даёт 74% пустых
  ответов: `LinkP@5=0.136`, `UpMap=0.242`, `P95=12 с` — анти-паттерн; правильный контур
  описан в §4 (closed world, один вызов, fallback).
- `MentionAccuracy=0.84`: не разрешаются падежные формы полных имён и коллокации
  «прилагательное + имя» («ранний/поздний Витгенштейн»), часть одиночных токенов
  срабатывает лишний раз.
- Hard negatives (ранний/поздний Витгенштейн, SQLite WAL против PostgreSQL WAL и т. п.)
  попадают в top-5 выдачи.

## 9. Рабочий процесс агента

1. Одна задача — одна ветка или worktree и один MR; не смешивайте несвязанные изменения.
   Параллельные задачи ведутся независимыми MR — по одному на чат/сессию, общий
   накопительный WIP-бранч не используется.
2. Меняйте только файлы своей задачи; в общие файлы (`LinkEvalRunner`, `CliApp`) входите
   минимальными точками подключения, чтобы не ломать параллельную работу.
3. Перед завершением: `dotnet build -warnaserror && dotnet test` — 0 warnings, всё зелёное;
   обновите `PROGRESS.md`.
4. Нужен другой контракт или новая зависимость — остановитесь и опишите запрос словами,
   не делайте сами.
5. Финальный отчёт: что сделано, метрики до/после, изменённые файлы, команды проверки,
   открытые вопросы.
6. Изменение правил этого файла — отдельным PR, не смешанным с кодовой задачей; в
   финальном отчёте перечисляются затронутые правила. Строка «Актуализировано» в шапке
   обновляется тем же PR.
