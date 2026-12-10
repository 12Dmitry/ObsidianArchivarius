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
    string? SystemPromptOverride = null);

public sealed record LlmTop5FilterResult(
    IReadOnlyList<string> ProposedLinks,
    bool UsedFallback,
    string? RawResponse,
    string? ParseError,
    int PromptTokens,
    IReadOnlyList<int> RejectedOrdinals,
    IReadOnlyList<string> CandidateLines);

public sealed record LlmKeepSelection(
    [property: JsonPropertyName("keep")] int[]? Keep);

/// <summary>
/// ТРЕК A. LLM как узкий precision-фильтр top-5 Related-кандидатов.
/// LLM получает входную заметку (~200 символов) и ровно 5 строк кандидатов и возвращает
/// строго <c>{"keep":[номера 1..5]}</c>. Любой отказ (пустой/битый JSON, все номера вне
/// диапазона, исключение, таймаут 5 с per-attempt) откатывается на детерминированный
/// top-5 H+G. Поля <c>up</c> и <c>mentions</c> в LLM не передаются и не меняются; заголовки
/// up-карт попадают в промпт только как контекст с маркером <c>[type:map]</c> и в выбор keep не входят.
/// </summary>
public sealed class LlmTop5Filter
{
    // Канонический промпт лежит в 90_Meta/Prompts/linking/filter_top5.md; здесь — встроенный fallback.
    public const string DefaultSystemPrompt = """
        Ты — строгий фильтр связей базы знаний.
        Даны входная заметка и кандидаты 1..N.
        Верни JSON {"keep":[номера]} — только тематически связанные с входом.
        Исключай контрастных двойников (другая система/технология/тезис при совпадении терминов).
        Новых целей не добавляй. Если ничего не подходит — {"keep":[]}.
        """;

    public const string JsonSchema = """
        {
          "type": "object",
          "properties": {
            "keep": { "type": "array", "items": { "type": "integer" } }
          },
          "required": ["keep"],
          "additionalProperties": false
        }
        """;

    public const string PromptRelativePath = "90_Meta/Prompts/linking/filter_top5.md";

    private static readonly JsonSerializerOptions DiagnosticsJsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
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
        return FilterOneAsync(new LlmTop5FilterRequest(inputText, candidates, upMapTitles), ct);
    }

    /// <summary>Параллельный батч: <see cref="LlmTop5FilterOptions.MaxConcurrency"/> ограничивает одновременные вызовы.</summary>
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

        var results = new LlmTop5FilterResult[requests.Count];
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = _options.MaxConcurrency,
            CancellationToken = ct
        };

        await Parallel.ForEachAsync(
            Enumerable.Range(0, requests.Count),
            parallelOptions,
            async (index, token) =>
            {
                results[index] = await FilterOneAsync(requests[index], token).ConfigureAwait(false);
            }).ConfigureAwait(false);

        return results;
    }

    public string BuildUserPrompt(
        string inputText,
        IReadOnlyList<Top5Candidate> candidates,
        IReadOnlyList<string>? upMapTitles = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        var sb = new StringBuilder();
        sb.Append("Входная заметка: ");
        sb.Append(TruncateDeterministic(inputText, _options.MaxInputChars));
        sb.AppendLine();
        sb.AppendLine("Кандидаты:");

        foreach (string line in BuildCandidateLines(candidates))
        {
            sb.AppendLine(line);
        }

        if (upMapTitles is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("Контекст иерархии (up-карты; назначаются кодом, в выбор keep не входят):");
            foreach (string mapTitle in upMapTitles)
            {
                sb.AppendLine($"- [type:map] {TruncateDeterministic(mapTitle, 80)}");
            }
        }

        return sb.ToString();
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

    private async Task<LlmTop5FilterResult> FilterOneAsync(LlmTop5FilterRequest request, CancellationToken ct)
    {
        IReadOnlyList<Top5Candidate> candidates = request.Candidates ?? Array.Empty<Top5Candidate>();
        List<Top5Candidate> ordered = candidates.OrderBy(static c => c.Ordinal).ToList();

        List<string> fallbackLinks = ordered.Select(static c => c.Path).ToList();
        IReadOnlyList<string> candidateLines = BuildCandidateLines(ordered);
        string userPrompt = BuildUserPrompt(request.InputText, ordered, request.UpMapTitles);
        int promptTokens = EstimateTokens(SystemPrompt) + EstimateTokens(userPrompt) + EstimateTokens(JsonSchema);

        if (ordered.Count == 0)
        {
            LastRawResponse = null;
            LastParseError = null;
            return new LlmTop5FilterResult(
                ProposedLinks: Array.Empty<string>(),
                UsedFallback: false,
                RawResponse: null,
                ParseError: null,
                PromptTokens: promptTokens,
                RejectedOrdinals: Array.Empty<int>(),
                CandidateLines: candidateLines);
        }

        string? rawResponse = null;
        string? parseError = null;
        var rejected = new List<int>();
        List<string>? kept = null;
        bool timedOut = false;

        try
        {
            IChatClient client = _chatRouter.Resolve("extract");

            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var timer = CreateTimeoutTimer(attemptCts);

            LlmKeepSelection? selection;
            try
            {
                selection = await client
                    .ExtractAsync<LlmKeepSelection>(SystemPrompt, userPrompt, JsonSchema, attemptCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && attemptCts.IsCancellationRequested)
            {
                timedOut = true;
                selection = null;
            }

            if (!timedOut)
            {
                (rawResponse, parseError) = CaptureDiagnostics(client, selection, parseError);

                if (selection?.Keep is not null)
                {
                    kept = FilterOrdinals(selection.Keep, ordered, rejected);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            parseError ??= $"{ex.GetType().Name}: {ex.Message}";
        }

        if (timedOut)
        {
            parseError ??= $"LLM top-5 filter timed out after {_options.TimeoutSeconds}s.";
        }

        bool usedFallback = kept is null || kept.Count == 0;
        if (usedFallback && string.IsNullOrWhiteSpace(parseError))
        {
            parseError = "LLM top-5 filter produced no usable ordinals; falling back to deterministic H+G top-5.";
        }

        IReadOnlyList<string> proposedLinks = usedFallback ? fallbackLinks : kept!;

        LastRawResponse = rawResponse;
        LastParseError = parseError;

        return new LlmTop5FilterResult(
            ProposedLinks: proposedLinks,
            UsedFallback: usedFallback,
            RawResponse: rawResponse,
            ParseError: parseError,
            PromptTokens: promptTokens,
            RejectedOrdinals: rejected,
            CandidateLines: candidateLines);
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

    private static List<string> FilterOrdinals(
        IReadOnlyList<int> ordinals,
        IReadOnlyList<Top5Candidate> ordered,
        List<int> rejected)
    {
        var byOrdinal = new Dictionary<int, Top5Candidate>(ordered.Count);
        foreach (Top5Candidate candidate in ordered)
        {
            byOrdinal.TryAdd(candidate.Ordinal, candidate);
        }

        var kept = new List<string>(ordinals.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (int ordinal in ordinals)
        {
            if (byOrdinal.TryGetValue(ordinal, out Top5Candidate? candidate))
            {
                if (seen.Add(candidate.Path))
                {
                    kept.Add(candidate.Path);
                }
            }
            else
            {
                rejected.Add(ordinal);
            }
        }

        return kept;
    }

    private static (string? Raw, string? Error) CaptureDiagnostics(
        IChatClient client,
        LlmKeepSelection? selection,
        string? existingError)
    {
        if (client is ILlmDiagnostics diagnostics)
        {
            return (diagnostics.LastRawResponse, diagnostics.LastParseError ?? existingError);
        }

        if (selection is not null)
        {
            return (JsonSerializer.Serialize(selection, DiagnosticsJsonOptions), existingError);
        }

        return (null, existingError ?? "ExtractAsync returned null.");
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
}
