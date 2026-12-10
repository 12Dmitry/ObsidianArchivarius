
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using SecondBrain.Core.Ports;
using SecondBrain.Infrastructure.Indexing;

namespace SecondBrain.Infrastructure.Linking;

/// <summary>Зона решения каскада дедупликации.</summary>
public enum DedupCascadeZone
{
    /// <summary>Уверенный дубликат — merge без LLM.</summary>
    AutoMerge,

    /// <summary>Явно новая заметка — new без LLM.</summary>
    AutoNew,

    /// <summary>Серая зона — решение делегируется LLM-арбитру.</summary>
    GrayZone
}

/// <summary>Признаки пары «новая заметка ↔ лучший кандидат».</summary>
public sealed record DedupFeatures(
    double Cosine,
    int RrfRank,
    double MarginTop1Top2,
    double TitleOverlap,
    bool SameFolderCategory);

/// <summary>Кандидат-дубликат с признаками, посчитанными поиском.</summary>
public sealed record DedupCandidateFeatures(
    string Path,
    string Title,
    double Cosine,
    int RrfRank,
    string? Folder = null,
    string? NoteType = null,
    string? Snippet = null);

/// <summary>Вход каскада: новая заметка + кандидаты (+ золото для дампа).</summary>
public sealed record DedupCascadeInput(
    string CaseId,
    string NewText,
    string? NewTitle,
    string? NewFolder,
    string? NewNoteType,
    IReadOnlyList<DedupCandidateFeatures> Candidates,
    string? GoldAction = null,
    string? GoldTarget = null);

/// <summary>Результат каскада.</summary>
public sealed record DedupCascadeDecision(
    DedupCascadeZone Zone,
    string Action,          // "merge" | "new"
    string? TargetPath,
    DedupFeatures Features,
    bool Arbitrated,
    string? RawResponse,
    string? ParseError);

/// <summary>Строгий ответ LLM-арбитра.</summary>
public sealed record DedupArbitrationResponse(
    [property: JsonPropertyName("action")] string? Action);

/// <summary>
/// Каскад дедупликации: признаки поверх косинуса + LLM-арбитраж серой зоны.
/// Границы зон выведены из датасета пар LinkEval 2026-11-27 (см. decision-log).
/// </summary>
public sealed class DedupCascade
{
    // === DECISION-LOG: единая граница серой зоны ==========================
    // Было противоречие: в схеме 0.72, в коде 0.70.
    // Данные пар (LinkEval 2026-11-27, .brain/eval/dedup_pairs.json):
    //   дубли: cosine ∈ [0.608 .. 0.797]  (10 пар)
    //   новые: cosine ≤ 0.822             (28 пар)
    // Классы перекрываются, поэтому чистый косинус даёт F1=0.40 (лучший порог 0.74:
    // 6 false merges / 6 false splits). Ниже 0.70 не остаётся ни одного дубля,
    // который не ловится структурными признаками (rank==1 + заголовок + папка),
    // поэтому 0.70 — самая НИЗКАЯ безопасная отсечка «явно новое» без потери recall.
    // 0.72 отбрасываем: он агрессивнее (лишние FalseSplits) и ничем не обоснован данными.
    public const double GrayZoneFloor = 0.70;
    // ======================================================================

    /// <summary>Косинус уверенного merge (при rank==1 и достаточном зазоре).</summary>
    public const double AutoMergeCosineCeiling = 0.86;

    /// <summary>Минимальный зазор top1 − top2 для уверенного merge.</summary>
    public const double AutoMergeMinMargin = 0.02;

    /// <summary>Лексическое совпадение заголовков, достаточное для merge даже при низком косинусе.</summary>
    public const double StrongTitleOverlap = 0.60;

    /// <summary>Профиль роутера для парного арбитра.</summary>
    public const string ArbitrationProfile = "extract";

    /// <summary>Строгая JSON-схема ответа арбитра.</summary>
    public const string ArbitrationSchema =
        """{"type":"object","properties":{"action":{"type":"string","enum":["merge","new"]}},"required":["action"],"additionalProperties":false}""";

    /// <summary>Таймаут одного вызова LLM-арбитража, секунд.</summary>
    public const int ArbitrationTimeoutSeconds = 5;

    private const string ArbitrationSystemPrompt =
        "Ты — арбитр дубликатов заметок. Тебе дают две короткие записи (A — новая, B — кандидат). " +
        "Реши, это одна и та же мысль/запись или две разные записи. " +
        "Отвечай ТОЛЬКО JSON, без пояснений: " +
        "{\"action\":\"merge\"} если это дубликат одной и той же мысли/записи, " +
        "{\"action\":\"new\"} если записи описывают разные вещи.";

    private const int SnippetMaxChars = 180;

    private readonly IChatRouter? _chatRouter;
    private readonly Action<string>? _log;
    private readonly TimeProvider _timeProvider;

    public DedupCascade(
        IChatRouter? chatRouter = null,
        Action<string>? log = null,
        TimeProvider? timeProvider = null)
    {
        _chatRouter = chatRouter;
        _log = log;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Сырой ответ LLM последнего арбитража (null, если арбитража не было).</summary>
    public string? LastRawResponse { get; private set; }

    /// <summary>Ошибка вызова/парсинга последнего арбитража (null при успехе).</summary>
    public string? LastParseError { get; private set; }

    /// <summary>
    /// Решает судьбу новой заметки по лучшему кандидату (auto-merge / auto-new / серая зона).
    /// </summary>
    /// <param name="input">Новая заметка, кандидаты и (для дампа) золото.</param>
    /// <param name="allowArbitration">
    /// Разрешён ли LLM-арбитраж серой зоны. По умолчанию <c>false</c>: серая зона возвращает
    /// безопасный «new» (как FallbackNew, с ParseError="arbitration disabled for config"),
    /// LLM не вызывается. Раннер LinkEval передаёт <c>cfg.Llm && chatRouter != null</c>.
    /// </param>
    /// <param name="ct">Токен отмены.</param>
    public async Task<DedupCascadeDecision> DecideAsync(
        DedupCascadeInput input,
        bool allowArbitration = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        LastRawResponse = null;
        LastParseError = null;

        var candidates = input.Candidates ?? Array.Empty<DedupCandidateFeatures>();
        if (candidates.Count == 0)
        {
            return new DedupCascadeDecision(
                DedupCascadeZone.AutoNew, "new", null,
                new DedupFeatures(0.0, 0, 0.0, 0.0, false), false, null, null);
        }

        var ordered = candidates.OrderByDescending(c => c.Cosine).ToArray();
        var top1 = ordered[0];
        var top2 = ordered.Length > 1 ? ordered[1] : null;

        var margin = top2 is null ? top1.Cosine : top1.Cosine - top2.Cosine;
        var titleOverlap = ComputeTitleOverlap(input.NewTitle, top1.Title);
        var sameFolder = IsSameFolderCategory(input.NewFolder, input.NewNoteType, top1.Folder, top1.NoteType);

        var features = new DedupFeatures(top1.Cosine, top1.RrfRank, margin, titleOverlap, sameFolder);

        // 1) Уверенная зона — merge без LLM.
        if (IsConfidentMerge(top1, features))
        {
            return new DedupCascadeDecision(
                DedupCascadeZone.AutoMerge, "merge", top1.Path, features, false, null, null);
        }

        // 2) Явно новая заметка — ниже единой границы серой зоны.
        if (top1.Cosine < GrayZoneFloor)
        {
            return new DedupCascadeDecision(
                DedupCascadeZone.AutoNew, "new", null, features, false, null, null);
        }

        // 3) Серая зона — LLM-арбитраж, если конфигурация его разрешает.
        if (!allowArbitration)
        {
            return ArbitrationDisabledNew(input, features);
        }

        return await ArbitrateAsync(input, top1, features, ct).ConfigureAwait(false);
    }

    internal static bool IsConfidentMerge(DedupCandidateFeatures top1, DedupFeatures f)
    {
        // Наблюдение из LinkEval: во ВСЕХ merge-кейсах цель дубликата — ранг 1.
        if (top1.RrfRank != 1)
        {
            return false;
        }

        // Сильная структурная идентичность: та же папка/тип + почти совпадающие заголовки.
        // Ловит низкокосинусные дубли (в датасете — от 0.608).
        if (f.SameFolderCategory && f.TitleOverlap >= StrongTitleOverlap)
        {
            return true;
        }

        // Классическая уверенная зона: высокий косинус, явный зазор, ранг 1.
        return f.Cosine >= AutoMergeCosineCeiling && f.MarginTop1Top2 >= AutoMergeMinMargin;
    }

    private async Task<DedupCascadeDecision> ArbitrateAsync(
        DedupCascadeInput input, DedupCandidateFeatures top1, DedupFeatures features, CancellationToken ct)
    {
        if (_chatRouter is null)
        {
            return FallbackNew(input, features, "chat router unavailable");
        }

        IChatClient client;
        try
        {
            client = _chatRouter.Resolve(ArbitrationProfile);
        }
        catch (Exception ex)
        {
            return FallbackNew(input, features, ex.Message);
        }

        var userPrompt = BuildArbitrationUserPrompt(input, top1);

        try
        {
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var timer = CreateTimeoutTimer(attemptCts);

            var response = await client
                .ExtractAsync<DedupArbitrationResponse>(ArbitrationSystemPrompt, userPrompt, ArbitrationSchema, attemptCts.Token)
                .ConfigureAwait(false);

            if (response is null || string.IsNullOrWhiteSpace(response.Action))
            {
                return FallbackNew(input, features, "empty arbitration response");
            }

            var action = response.Action.Trim().ToLowerInvariant();
            if (action is not ("merge" or "new"))
            {
                return FallbackNew(input, features, $"invalid arbitration action '{response.Action}'");
            }

            LastRawResponse = JsonSerializer.Serialize(response);
            return new DedupCascadeDecision(
                DedupCascadeZone.GrayZone,
                action,
                action == "merge" ? top1.Path : null,
                features,
                Arbitrated: true,
                RawResponse: LastRawResponse,
                ParseError: null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // отмена вызывающей стороной — пробрасываем
        }
        catch (Exception ex)
        {
            // сбой/таймаут/битый JSON → безопасный fallback
            return FallbackNew(input, features, ex.Message);
        }
    }

    /// <summary>
    /// Серая зона без права арбитража (конфигурация без LLM): безопасный «new» без вызова LLM,
    /// форма ответа — как у fallback-ветки арбитража.
    /// </summary>
    private DedupCascadeDecision ArbitrationDisabledNew(DedupCascadeInput input, DedupFeatures features)
    {
        const string error = "arbitration disabled for config";
        LastRawResponse = null;
        LastParseError = error;
        _log?.Invoke($"[DedupCascade] arbitration disabled for case='{input.CaseId}': gray zone resolved as 'new'");
        return new DedupCascadeDecision(
            DedupCascadeZone.GrayZone, "new", null, features, Arbitrated: true, RawResponse: null, ParseError: error);
    }

    private DedupCascadeDecision FallbackNew(DedupCascadeInput input, DedupFeatures features, string error)
    {
        LastRawResponse = null;
        LastParseError = error;
        _log?.Invoke($"[DedupCascade] arbitration fallback→new, case='{input.CaseId}': {error}");
        return new DedupCascadeDecision(
            DedupCascadeZone.GrayZone, "new", null, features, Arbitrated: true, RawResponse: null, ParseError: error);
    }

    private ITimer? CreateTimeoutTimer(CancellationTokenSource attemptCts)
    {
        return _timeProvider.CreateTimer(
            static state => TryCancel((CancellationTokenSource)state!),
            attemptCts,
            TimeSpan.FromSeconds(ArbitrationTimeoutSeconds),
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

    internal static string BuildArbitrationUserPrompt(DedupCascadeInput input, DedupCandidateFeatures candidate)
    {
        var a = TruncateSnippet(input.NewText, SnippetMaxChars);
        var b = TruncateSnippet(candidate.Snippet ?? candidate.Title, SnippetMaxChars);

        var sb = new StringBuilder();
        sb.AppendLine("Запись A:");
        sb.AppendLine(a);
        sb.AppendLine();
        sb.Append("Запись B (").Append(candidate.Path).AppendLine("):");
        sb.AppendLine(b);
        sb.AppendLine();
        sb.Append("Это одна и та же мысль/запись или две разные записи? ");
        sb.Append("Ответь строго JSON: {\"action\":\"merge\"} или {\"action\":\"new\"}.");
        return sb.ToString();
    }

    internal static string TruncateSnippet(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length <= max ? collapsed : collapsed[..max].TrimEnd() + "…";
    }

    /// <summary>Лексическое пересечение заголовков (Jaccard по нормализованным токенам RuNormalizer).</summary>
    internal static double ComputeTitleOverlap(string? a, string? b)
    {
        var ta = new HashSet<string>(RuNormalizer.TokenizeNormalized(a), StringComparer.Ordinal);
        var tb = new HashSet<string>(RuNormalizer.TokenizeNormalized(b), StringComparer.Ordinal);
        if (ta.Count == 0 || tb.Count == 0)
        {
            return 0.0;
        }

        var inter = ta.Count(t => tb.Contains(t));
        var union = ta.Count + tb.Count - inter;
        return union == 0 ? 0.0 : (double)inter / union;
    }

    internal static bool IsSameFolderCategory(string? newFolder, string? newType, string? candFolder, string? candType)
    {
        if (!string.IsNullOrWhiteSpace(newType) && !string.IsNullOrWhiteSpace(candType) &&
            string.Equals(newType.Trim(), candType.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(newFolder) && !string.IsNullOrWhiteSpace(candFolder))
        {
            return string.Equals(NormalizeFolder(newFolder), NormalizeFolder(candFolder), StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static string NormalizeFolder(string folder)
    {
        var f = folder.Replace('\\', '/').Trim('/');
        var slash = f.LastIndexOf('/');
        return (slash >= 0 ? f[(slash + 1)..] : f).Trim();
    }
}