using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using SecondBrain.Core.Ports;
using SecondBrain.Infrastructure.Ollama;
using IChatRouter = SecondBrain.Core.Ports.IChatRouter;

namespace SecondBrain.Infrastructure.Linking;

/// <summary>
/// Кандидат для узкого precision-фильтра. <see cref="Text"/> — сырая выжимка секции,
/// фильтр сам детерминированно обрезает её до 150–180 символов.
/// </summary>
public sealed record Top5Candidate(
    int Ordinal,
    string Path,
    string Title,
    string Text);

public sealed record LlmTop5FilterRequest(
    string InputText,
    IReadOnlyList<Top5Candidate> Candidates,
    IReadOnlyList<string>? UpMapTitles = null);

public sealed record LlmTop5FilterOptions(
    int MaxConcurrency = 1,
    int TimeoutSeconds = 5,
    int MaxInputChars = 200,
    int MaxSummaryChars = 180,
    string? SystemPromptOverride = null,
    int MaxTitleChars = 60,
    int MaxUserPromptChars = 500);

public sealed record LlmTop5FilterResult(
    IReadOnlyList<string> ProposedLinks,
    bool UsedFallback,
    string? RawResponse,
    string? ParseError,
    int PromptTokens,
    IReadOnlyList<int> RejectedOrdinals,
    IReadOnlyList<string> CandidateLines);

/// <summary>
/// Ответ одного по-кандидатного бинарного вызова LLM: связан ли данный кандидат со входной
/// заметкой. JSON-схема допускает строго <c>{"related":true|false}</c>.
/// </summary>
public sealed record LlmRelatedVerdict(
    [property: JsonPropertyName("related")] bool? Related);

/// <summary>
/// ТРЕК TA2. LLM как узкий precision-фильтр top-5 Related-кандидатов в по-кандидатном
/// режиме (решение проекта: сравниваем каждую заметку в отдельности, не пачкой —
/// максимально простая задача для 7B-модели; анти-паттерн 2026-11-27 давал 74% пустых
/// ответов на широком промпте). На каждого кандидата — ОДИН короткий бинарный вызов
/// <c>ExtractAsync&lt;LlmRelatedVerdict&gt;</c> (профиль "extract", T=0.15): входная заметка
/// до 200 символов, заметка-кандидат «Title» с выжимкой до 180 символов без YAML и тегов,
/// ответ строго {"related":true} или {"related":false}.
/// Fallback ПО-КАНДИДАТНО: пустой ответ / битый JSON / Related=null / исключение /
/// таймаут 5 с per-attempt → кандидат СОХРАНЯЕТСЯ (паритет с H+G по-кандидатно);
/// полный отказ LLM = побитовый детерминированный top-5 H+G
/// (<see cref="LlmTop5FilterResult.UsedFallback"/> = true).
/// <see cref="LlmTop5FilterResult.RejectedOrdinals"/> — кандидаты, которые LLM явно
/// отклонил (related=false). Поля up и mentions в LLM не передаются и не меняются;
/// заголовки up-карт не входят в короткий по-кандидатный промпт (параметр upMapTitles
/// сохранён для совместимости контракта раннера). MaxConcurrency ограничивает
/// одновременные LLM-вызовы глобально — и по кандидатам одного кейса, и между кейсами
/// FilterBatchAsync (по умолчанию 1 — локальная Ollama с OLLAMA_NUM_PARALLEL=1).
/// </summary>
public sealed class LlmTop5Filter
{
    // Канонический промпт лежит в 90_Meta/Prompts/linking/filter_top5.md; здесь — встроенный fallback.
    public const string DefaultSystemPrompt = """
        Ты — строгий фильтр связей базы знаний.
        Даны две короткие записи: входная заметка и заметка-кандидат.
        Связанной считается заметка, развивающая ту же тему, технологию или тезис.
        Контрастные двойники — другая система, технология, персона или период при частичном совпадении терминов — НЕ связаны.
        Ответ строго JSON: {"related":true} или {"related":false}.
        """;

    public const string JsonSchema = """
        {
          "type": "object",
          "properties": {
            "related": { "type": "boolean" }
          },
          "required": ["related"],
          "additionalProperties": false
        }
        """;

    public const string PromptRelativePath = "90_Meta/Prompts/linking/filter_top5.md";

    private const string InputHeader = "Входная заметка:\n";
    private const string CandidateHeaderPrefix = "\n\nЗаметка-кандидат «";
    private const string CandidateHeaderSuffix = "»:«\n";
    private const string CandidateFooter = "\n\nСвязана ли она по теме с входной заметкой? Ответ строго JSON.";

    private static readonly JsonSerializerOptions NdjsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly IChatRouter _chatRouter;
    private readonly TimeProvider _timeProvider;
    private readonly LlmTop5FilterOptions _options;

    public LlmTop5Filter(
        IChatRouter chatRouter,
        TimeProvider? timeProvider = null,
        LlmTop5FilterOptions? options = null)
    {
        _chatRouter = chatRouter ?? throw new ArgumentNullException(nameof(chatRouter));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _options = options ?? new LlmTop5FilterOptions();

        if (_options.MaxConcurrency < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), _options.MaxConcurrency, "MaxConcurrency must be >= 1.");
        }
    }

    public string SystemPrompt => string.IsNullOrWhiteSpace(_options.SystemPromptOverride)
        ? DefaultSystemPrompt
        : _options.SystemPromptOverride!.Trim();

    public int MaxConcurrency => _options.MaxConcurrency;

    public int TimeoutSeconds => _options.TimeoutSeconds;

    public string? LastRawResponse { get; private set; }

    public string? LastParseError { get; private set; }

    /// <summary>Читает русский промпт из <c>90_Meta/Prompts/linking/filter_top5.md</c>, иначе — встроенный.</summary>
    public static string LoadSystemPrompt(string? vaultRoot)
    {
        if (!string.IsNullOrWhiteSpace(vaultRoot))
        {
            try
            {
                string path = Path.Combine(
                    vaultRoot!,
                    PromptRelativePath.Replace('/', Path.DirectorySeparatorChar));

                if (File.Exists(path))
                {
                    string text = File.ReadAllText(path, Encoding.UTF8).Trim();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        return text;
                    }
                }
            }
            catch (IOException)
            {
                // Best-effort: падаем на встроенный промпт.
            }
            catch (UnauthorizedAccessException)
            {
                // Best-effort: падаем на встроенный промпт.
            }
        }

        return DefaultSystemPrompt;
    }

    public Task<LlmTop5FilterResult> FilterAsync(
        string inputText,
        IReadOnlyList<Top5Candidate> candidates,
        IReadOnlyList<string>? upMapTitles = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(inputText);
        ArgumentNullException.ThrowIfNull(candidates);
        return FilterWithGateAsync(new LlmTop5FilterRequest(inputText, candidates, upMapTitles), ct);
    }

    /// <summary>
    /// Параллельный батч: <see cref="LlmTop5FilterOptions.MaxConcurrency"/> ограничивает одновременные
    /// LLM-вызовы глобально — и по кандидатам внутри одного запроса, и между запросами батча.
    /// </summary>
    public async Task<IReadOnlyList<LlmTop5FilterResult>> FilterBatchAsync(
        IReadOnlyList<LlmTop5FilterRequest> requests,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count == 0)
        {
            return Array.Empty<LlmTop5FilterResult>();
        }

        ct.ThrowIfCancellationRequested();

        using var gate = new SemaphoreSlim(_options.MaxConcurrency, _options.MaxConcurrency);
        var results = new LlmTop5FilterResult[requests.Count];
        var tasks = new Task[requests.Count];

        for (int i = 0; i < requests.Count; i++)
        {
            int index = i;
            tasks[index] = RunRequestAsync(requests[index], results, index, gate, ct);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return results;
    }

    /// <summary>
    /// Юзер-промпт одного бинарного вызова: Входная заметка (до MaxInputChars символов),
    /// затем Заметка-кандидат «Title» (до MaxTitleChars) с выжимкой до MaxSummaryChars
    /// (YAML-шапка срезается StripFrontMatter) и финальный вопрос о тематической
    /// связанности. Детерминированно укладывается в MaxUserPromptChars (по умолчанию
    /// 500 символов на один вызов).
    /// </summary>
    public string BuildUserPrompt(string inputText, Top5Candidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        string input = TruncateDeterministic(inputText, _options.MaxInputChars);
        string title = TruncateDeterministic(candidate.Title, _options.MaxTitleChars);
        string summary = BuildExcerpt(candidate.Text, _options.MaxSummaryChars);

        int fixedLength =
            InputHeader.Length +
            CandidateHeaderPrefix.Length +
            CandidateHeaderSuffix.Length +
            CandidateFooter.Length +
            input.Length +
            title.Length;

        int summaryBudget = _options.MaxUserPromptChars - fixedLength;
        if (summary.Length > summaryBudget)
        {
            summary = summaryBudget <= 0 ? string.Empty : TruncateDeterministic(summary, summaryBudget);
        }

        string prompt = string.Concat(
            InputHeader,
            input,
            CandidateHeaderPrefix,
            title,
            CandidateHeaderSuffix,
            summary,
            CandidateFooter);

        return prompt.Length <= _options.MaxUserPromptChars
            ? prompt
            : TruncateDeterministic(prompt, _options.MaxUserPromptChars);
    }

    public IReadOnlyList<string> BuildCandidateLines(IReadOnlyList<Top5Candidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        var lines = new List<string>(candidates.Count);
        foreach (Top5Candidate candidate in candidates.OrderBy(static c => c.Ordinal))
        {
            string title = TruncateDeterministic(candidate.Title, 80);
            string summary = BuildExcerpt(candidate.Text, _options.MaxSummaryChars);
            lines.Add($"{candidate.Ordinal}. {title} — {summary}");
        }

        return lines;
    }

    private async Task<LlmTop5FilterResult> FilterWithGateAsync(LlmTop5FilterRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        using var gate = new SemaphoreSlim(_options.MaxConcurrency, _options.MaxConcurrency);
        return await FilterOneAsync(request, gate, ct).ConfigureAwait(false);
    }

    private async Task RunRequestAsync(
        LlmTop5FilterRequest request,
        LlmTop5FilterResult[] results,
        int index,
        SemaphoreSlim gate,
        CancellationToken ct)
    {
        results[index] = await FilterOneAsync(request, gate, ct).ConfigureAwait(false);
    }

    private async Task<LlmTop5FilterResult> FilterOneAsync(
        LlmTop5FilterRequest request,
        SemaphoreSlim gate,
        CancellationToken ct)
    {
        IReadOnlyList<Top5Candidate> candidates = request.Candidates ?? Array.Empty<Top5Candidate>();
        List<Top5Candidate> ordered = candidates.OrderBy(static c => c.Ordinal).ToList();
        IReadOnlyList<string> candidateLines = BuildCandidateLines(ordered);

        if (ordered.Count == 0)
        {
            LastRawResponse = null;
            LastParseError = null;
            return new LlmTop5FilterResult(
                ProposedLinks: Array.Empty<string>(),
                UsedFallback: false,
                RawResponse: null,
                ParseError: null,
                PromptTokens: 0,
                RejectedOrdinals: Array.Empty<int>(),
                CandidateLines: candidateLines);
        }

        var verdicts = new CandidateVerdict[ordered.Count];
        var tasks = new Task[ordered.Count];
        for (int i = 0; i < ordered.Count; i++)
        {
            Top5Candidate candidate = ordered[i];
            int index = i;
            tasks[index] = JudgeCandidateAsync(request.InputText, candidate, verdicts, index, gate, ct);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        var proposedLinks = new List<string>(ordered.Count);
        var rejectedOrdinals = new List<int>();
        var rawLines = new List<string>(ordered.Count);
        var errors = new List<string>();
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        int successfulVerdicts = 0;
        int promptTokens = 0;

        foreach (CandidateVerdict verdict in verdicts)
        {
            promptTokens += verdict.PromptTokens;

            if (verdict.Related is bool related)
            {
                successfulVerdicts++;
                rawLines.Add(JsonSerializer.Serialize(
                    new VerdictLine(verdict.Ordinal, related, null),
                    NdjsonOptions));

                if (related)
                {
                    if (seenPaths.Add(verdict.Path))
                    {
                        proposedLinks.Add(verdict.Path);
                    }
                }
                else
                {
                    rejectedOrdinals.Add(verdict.Ordinal);
                }
            }
            else
            {
                // Fallback по-кандидатно: сбой конкретного вызова не выкидывает кандидата —
                // паритет с детерминированным top-5 H+G по каждому кандидату отдельно.
                if (seenPaths.Add(verdict.Path))
                {
                    proposedLinks.Add(verdict.Path);
                }

                string error = verdict.Error ?? "unknown error";
                errors.Add($"ordinal {verdict.Ordinal}: {error}");
                rawLines.Add(JsonSerializer.Serialize(
                    new VerdictLine(verdict.Ordinal, null, error),
                    NdjsonOptions));
            }
        }

        bool usedFallback = successfulVerdicts == 0;
        string rawResponse = string.Join("\n", rawLines);
        string? parseError = errors.Count == 0
            ? null
            : $"LLM filter per-candidate errors: {errors.Count}/{ordered.Count} ({string.Join("; ", errors)})";

        LastRawResponse = rawResponse;
        LastParseError = parseError;

        return new LlmTop5FilterResult(
            ProposedLinks: proposedLinks,
            UsedFallback: usedFallback,
            RawResponse: rawResponse,
            ParseError: parseError,
            PromptTokens: promptTokens,
            RejectedOrdinals: rejectedOrdinals,
            CandidateLines: candidateLines);
    }

    /// <summary>
    /// Один бинарный вызов по одному кандидату: per-attempt CTS-таймаут строго вокруг
    /// HTTP-вызова, свежий клиент на вызов (изоляция LastRawResponse/LastParseError),
    /// результат пишется в слот массива по индексу — порядок вердиктов детерминирован
    /// порядком ординалов, независимо от фактического завершения задач.
    /// </summary>
    private async Task JudgeCandidateAsync(
        string inputText,
        Top5Candidate candidate,
        CandidateVerdict[] verdicts,
        int index,
        SemaphoreSlim gate,
        CancellationToken ct)
    {
        string userPrompt = BuildUserPrompt(inputText, candidate);
        int promptTokens = EstimateTokens(SystemPrompt) + EstimateTokens(userPrompt) + EstimateTokens(JsonSchema);

        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            IChatClient? client = null;
            LlmRelatedVerdict? verdict = null;
            Exception? failure = null;
            bool timedOut = false;

            try
            {
                client = _chatRouter.Resolve("extract");

                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                using var timer = CreateTimeoutTimer(attemptCts);

                try
                {
                    verdict = await client
                        .ExtractAsync<LlmRelatedVerdict>(SystemPrompt, userPrompt, JsonSchema, attemptCts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && attemptCts.IsCancellationRequested)
                {
                    timedOut = true;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            string? error = null;
            if (failure is not null)
            {
                error = $"{failure.GetType().Name}: {failure.Message}";
            }
            else if (timedOut)
            {
                error = $"LLM top-5 filter timed out after {_options.TimeoutSeconds}s.";
            }
            else if (verdict is null)
            {
                error = client is ILlmDiagnostics diagnostics && !string.IsNullOrWhiteSpace(diagnostics.LastParseError)
                    ? diagnostics.LastParseError
                    : "ExtractAsync returned null.";
            }
            else if (verdict.Related is null)
            {
                error = "LLM verdict 'related' is missing or not a boolean.";
            }

            verdicts[index] = new CandidateVerdict(
                Ordinal: candidate.Ordinal,
                Path: candidate.Path,
                Related: verdict?.Related,
                Error: error,
                PromptTokens: promptTokens);
        }
        finally
        {
            gate.Release();
        }
    }

    private ITimer? CreateTimeoutTimer(CancellationTokenSource attemptCts)
    {
        if (_options.TimeoutSeconds <= 0)
        {
            return null;
        }

        // Per-attempt CTS строго вокруг HTTP-вызова, а не вокруг всей очереди батча.
        return _timeProvider.CreateTimer(
            static state => TryCancel((CancellationTokenSource)state!),
            attemptCts,
            TimeSpan.FromSeconds(_options.TimeoutSeconds),
            Timeout.InfiniteTimeSpan);
    }

    private static void TryCancel(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Попытка уже завершилась — поздний тик игнорируем.
        }
    }

    private static string BuildExcerpt(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return TruncateDeterministic(StripFrontMatter(text), maxChars);
    }

    private static string StripFrontMatter(string text)
    {
        string trimmed = text.TrimStart();
        if (!trimmed.StartsWith("---", StringComparison.Ordinal))
        {
            return text;
        }

        int firstLineEnd = trimmed.IndexOf('\n');
        if (firstLineEnd < 0 || trimmed[..firstLineEnd].Trim() != "---")
        {
            return text;
        }

        int closing = trimmed.IndexOf("\n---", firstLineEnd, StringComparison.Ordinal);
        if (closing < 0)
        {
            return text;
        }

        int afterClosing = trimmed.IndexOf('\n', closing + 1);
        return afterClosing < 0 ? string.Empty : trimmed[(afterClosing + 1)..];
    }

    private static string TruncateDeterministic(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || maxChars <= 0)
        {
            return string.Empty;
        }

        string collapsed = CollapseSpaces(text);
        return collapsed.Length <= maxChars ? collapsed : collapsed[..maxChars].TrimEnd();
    }

    private static string CollapseSpaces(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool prevSpace = true;
        foreach (char ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
        }

        if (sb.Length > 0 && sb[^1] == ' ')
        {
            sb.Length--;
        }

        return sb.ToString();
    }

    private static int EstimateTokens(string? text)
        => string.IsNullOrEmpty(text) ? 0 : (text.Length + 3) / 4;

    private sealed record CandidateVerdict(
        int Ordinal,
        string Path,
        bool? Related,
        string? Error,
        int PromptTokens);

    private sealed record VerdictLine(
        [property: JsonPropertyName("ordinal")] int Ordinal,
        [property: JsonPropertyName("related")] bool? Related,
        [property: JsonPropertyName("error")] string? Error);
}
