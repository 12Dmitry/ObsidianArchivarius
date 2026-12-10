using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using SecondBrain.Core.Eval;
using SecondBrain.Core.Model;
using SecondBrain.Core.Ports;
using SecondBrain.Infrastructure.Indexing;
using SecondBrain.Infrastructure.Linking;
using SecondBrain.Infrastructure.Vault;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("SecondBrain.Tests")]
namespace SecondBrain.Infrastructure.Eval;

public sealed record EvalLlmSelection(
[property: JsonPropertyName("related")] string[]? Related,
[property: JsonPropertyName("up")] string[]? Up,
[property: JsonPropertyName("duplicate_of")] string? DuplicateOf,
[property: JsonPropertyName("action")] string? Action);

/// <summary>Отчёт по одной конфигурации абляции LinkEval.</summary>
/// <param name="Config">Конфигурация абляции (L / V / H / H+G / H+G+LLM).</param>
/// <param name="Metrics">Legacy-метрики прогона: <see cref="LinkMetrics.LinkPrecisionAt5"/> здесь считается по общему знаменателю (gold Related + Up) и потому завышена относительно честной.</param>
/// <param name="LinkPrecisionAt5Related">Честная метрика precision@5 только по gold Related (без up-карт): среднее по кейсам от <see cref="EvalReportWriter.ComputeLinkPrecisionAt5Related(IReadOnlyList{string}, LinkGold)"/>; знаменатель — кейсы с gold Related или непустым top-5, зеркально legacy-знаменателю LinkMetricsCalculator.</param>
/// <param name="PromptTokens">Суммарная оценка токенов промптов конфигурации (0 без LLM).</param>
/// <param name="PromptHash">SHA-256 промпт-пака (системный промпт + JSON-схема LLM-фильтра top-5); пустая строка без LLM.</param>
/// <param name="RejectedHallucinations">Сколько порядковых номеров LLM вышло за пределы шортлиста 1..N (галлюцинации, отсечённые closed-world валидатором).</param>
public sealed record LinkEvalConfigReport(
    AblationConfig Config,
    LinkMetrics Metrics,
    double LinkPrecisionAt5Related,
    int PromptTokens,
    string PromptHash,
    int RejectedHallucinations);

public sealed record DedupScoreSummary(
int MergeCount,
int NewCount,
double? MinMergeCosine,
double? MaxMergeCosine,
double? MaxNewCosine);

public sealed record LinkEvalReport(
    DateTimeOffset At,
    string GitCommit,
    string PipelineVersion,
    string CorpusManifestHash,
    string ModelFingerprint,
    string Env,
    string Model,
    string Profile,
    string PromptPack,
    string PromptHash,
    string EmbedModel,
    bool Live,
    int CaseCount,
    int CorpusCount,
    IReadOnlyList<LinkEvalConfigReport> Results,
    IReadOnlyList<ThresholdSweepPoint> DedupSweep,
    DedupScoreSummary? DedupStats,
    string LastReportJsonPath,
    string LastReportMarkdownPath,
    string? LastTraceLogPath = null,
    string? LastTraceNdjsonPath = null);

public sealed record LinkCaseTraceEntry(
string ConfigName,
string CaseId,
string Input,
LinkGold Gold,
IReadOnlyList<string> RetrievedTop10,
IReadOnlyList<DedupCandidate> DedupTop5,
DedupDecision? DedupDecision,
IReadOnlyList<string> ProposedLinks,
IReadOnlyList<string> ProposedUpMaps,
IReadOnlyDictionary<string, string> ResolvedMentions,
IReadOnlyList<string> MissedMentions,
string PredictedAction,
string? PredictedDuplicateTarget,
bool Arbitrated,
IReadOnlyList<string>? ShortlistLines,
string? LlmRawResponse,
string? LlmParseError,
EvalLlmSelection? LlmParsedSelection,
IReadOnlyList<string> LlmRejectedTokens,
IReadOnlyList<string>? LlmSecondRunLinks,
double ElapsedMs);

public sealed class LinkEvalRunner : ILinkEvalRunner
{
    private const string PromptPackName = "link-eval-v2";
    private const int EmbedBatchSize = 128;

        private static readonly JsonSerializerOptions ReportJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions TraceNdjsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly HashSet<string> RussianCaseEndings = new(StringComparer.Ordinal)
    {
        "", "а", "я", "у", "ю", "ом", "ем", "ём", "ой", "ей", "ою", "ею",
        "е", "и", "ы", "ь", "ов", "ев", "ам", "ям", "ами", "ями", "ах", "ях"
    };

    public static IReadOnlyList<AblationConfig> StandardAblationConfigs { get; } =
    [
        new AblationConfig("L", Lexical: true, Vector: false, Graph: false, Llm: false, ChunkTextVariant: "title_header", CosineThreshold: 0.92, MarginDelta: 0.03),
        new AblationConfig("V", Lexical: false, Vector: true, Graph: false, Llm: false, ChunkTextVariant: "title_header", CosineThreshold: 0.92, MarginDelta: 0.03),
        new AblationConfig("H", Lexical: true, Vector: true, Graph: false, Llm: false, ChunkTextVariant: "title_header", CosineThreshold: 0.92, MarginDelta: 0.03),
        new AblationConfig("H+G", Lexical: true, Vector: true, Graph: true, Llm: false, ChunkTextVariant: "title_header", CosineThreshold: 0.92, MarginDelta: 0.03),
        new AblationConfig("H+G+LLM", Lexical: true, Vector: true, Graph: true, Llm: true, ChunkTextVariant: "title_header", CosineThreshold: 0.92, MarginDelta: 0.03)
    ];

    /// <summary>
    /// Ablation set for the chunker track (TD): hybrid search with graph boost and no LLM.
    /// All four configurations differ only by <see cref="AblationConfig.ChunkTextVariant"/>, so one run
    /// compares how the embed text of a chunk changes recall and hard negatives.
    /// </summary>
    /// <remarks>
    /// The index and the vectors are cached per variant inside <see cref="RunAsync"/>, so a single run
    /// builds four indexes and pays the embedding cost for the variants of the corpus once.
    /// </remarks>
    public static IReadOnlyList<AblationConfig> ChunkerAblationConfigs { get; } =
    [
        new AblationConfig($"H+G:{MarkdownChunker.VariantBodyOnly}", Lexical: true, Vector: true, Graph: true, Llm: false, ChunkTextVariant: MarkdownChunker.VariantBodyOnly, CosineThreshold: 0.92, MarginDelta: 0.03),
        new AblationConfig($"H+G:{MarkdownChunker.VariantTitleOnce}", Lexical: true, Vector: true, Graph: true, Llm: false, ChunkTextVariant: MarkdownChunker.VariantTitleOnce, CosineThreshold: 0.92, MarginDelta: 0.03),
        new AblationConfig($"H+G:{MarkdownChunker.VariantTitleHeader}", Lexical: true, Vector: true, Graph: true, Llm: false, ChunkTextVariant: MarkdownChunker.VariantTitleHeader, CosineThreshold: 0.92, MarginDelta: 0.03),
        new AblationConfig($"H+G:{MarkdownChunker.VariantTitleHeaderTags}", Lexical: true, Vector: true, Graph: true, Llm: false, ChunkTextVariant: MarkdownChunker.VariantTitleHeaderTags, CosineThreshold: 0.92, MarginDelta: 0.03)
    ];

    private readonly string _vaultRoot;
    private readonly IReadOnlyList<NoteDocument> _corpus;
    private readonly IEmbeddingClient? _embeddingClient;
    private readonly IChatRouter? _chatRouter;
    private readonly TimeProvider _timeProvider;
    private readonly DedupCascade _dedupCascade;
    private readonly LlmTop5Filter? _llmTop5Filter;
    private readonly List<DedupPairRecord> _dedupPairs = new();

    public LinkEvalRunner(
            string vaultRoot,
            IReadOnlyList<NoteDocument> corpus,
            IEmbeddingClient? embeddingClient = null,
            IChatRouter? chatRouter = null,
            TimeProvider? timeProvider = null,
            LlmTop5FilterOptions? llmTop5Options = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(vaultRoot);
            ArgumentNullException.ThrowIfNull(corpus);

            _vaultRoot = Path.GetFullPath(vaultRoot);
            _corpus = corpus;
            _embeddingClient = embeddingClient;
            _chatRouter = chatRouter;
            _timeProvider = timeProvider ?? TimeProvider.System;
            _dedupCascade = new DedupCascade(_chatRouter, null, _timeProvider);

            if (chatRouter is not null)
            {
                LlmTop5FilterOptions filterOptions = llmTop5Options ?? new LlmTop5FilterOptions();
                if (string.IsNullOrWhiteSpace(filterOptions.SystemPromptOverride))
                {
                    filterOptions = filterOptions with
                    {
                        SystemPromptOverride = LlmTop5Filter.LoadSystemPrompt(_vaultRoot)
                    };
                }

                _llmTop5Filter = new LlmTop5Filter(chatRouter, _timeProvider, filterOptions);
            }
        }

    public string? LastReportJsonPath { get; private set; }
    public string? LastReportMarkdownPath { get; private set; }
    public string? LastTraceLogPath { get; private set; }
    public string? LastTraceNdjsonPath { get; private set; }
    public LinkEvalReport? LastReport { get; private set; }

    public async Task<IReadOnlyList<AblationResult>> RunAsync(
        IReadOnlyList<LinkEvalCase> cases,
        IReadOnlyList<AblationConfig> configs,
        bool live,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cases);
        ArgumentNullException.ThrowIfNull(configs);

        if (configs.Count == 0)
        {
            throw new ArgumentException("At least one ablation configuration must be provided.", nameof(configs));
        }

        ct.ThrowIfCancellationRequested();

        string gitCommit = EvalReportWriter.GetGitCommit();
        string pipelineVersion = typeof(LinkEvalRunner).Assembly.GetName().Version?.ToString() ?? "unknown";
        string corpusManifestHash = EvalReportWriter.ComputeCorpusManifestHash(_corpus);
        string envFingerprint = EvalReportWriter.GetEnvironmentFingerprint();

        string promptHash = ComputePromptHash();
        Dictionary<string, NoteDocument> corpusByPath = BuildCorpusLookup(_corpus);
        List<CorpusAliasEntry> corpusAliases = BuildCorpusAliases(_corpus);

        string tempRoot = Path.Combine(Path.GetTempPath(), $"secondbrain-linkeval-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        var variantCache = new Dictionary<string, VariantIndexContext>(StringComparer.Ordinal);
        var queryVectorCache = new Dictionary<string, float[]>(StringComparer.Ordinal);
        var dedupCache = new Dictionary<(string Variant, string CaseId), IReadOnlyList<DedupCandidate>>();
        var dedupPairKeys = new HashSet<(string CaseId, int VariantIndex)>();
        var configReports = new List<LinkEvalConfigReport>(configs.Count);
        var ablationResults = new List<AblationResult>(configs.Count);
        var traceEntries = new List<LinkCaseTraceEntry>(cases.Count * configs.Count);
        string? sweepVariant = null;
        double sweepMarginDelta = 0.03;

        try
        {
            for (int c = 0; c < configs.Count; c++)
            {
                ct.ThrowIfCancellationRequested();

                AblationConfig cfg = configs[c];
                int variantOrdinal = c;
                string configName = cfg.Name;
                string variant = NormalizeVariant(cfg.ChunkTextVariant);

                if (!variantCache.TryGetValue(variant, out VariantIndexContext? variantCtx))
                {
                    variantCtx = await CreateAndIndexVariantAsync(tempRoot, variantCache.Count, variant, ct)
                        .ConfigureAwait(false);
                    variantCache[variant] = variantCtx;
                }

                if (cfg.Vector && _embeddingClient is not null && !variantCtx.VectorsComputed)
                {
                    await PopulateVariantVectorsAsync(variantCtx, corpusByPath, ct).ConfigureAwait(false);
                    if (sweepVariant is null || string.Equals(variant, "title_header", StringComparison.Ordinal))
                    {
                        sweepVariant = variant;
                        sweepMarginDelta = cfg.MarginDelta;
                    }
                }

                bool canUseVector = cfg.Vector && _embeddingClient is not null && variantCtx.VectorsComputed;
                bool canUseLlm = cfg.Llm && _chatRouter is not null;
                int stabilitySampleLimit = live ? Math.Min(5, cases.Count) : cases.Count;

                int totalPromptTokens = 0;
                int totalRejectedHallucinations = 0;
                var caseEvaluations = new List<LinkCaseEvaluation>(cases.Count);

                for (int i = 0; i < cases.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();

                    LinkEvalCase evalCase = cases[i];
                    var sw = Stopwatch.StartNew();

                    (SearchResult searchResult, _) = await variantCtx.Index.SearchDetailedAsync(
                        new SearchQuery(evalCase.Input, Limit: 10),
                        filters: null,
                        useLexical: cfg.Lexical,
                        useVector: canUseVector,
                        useGraph: cfg.Graph,
                        ct: ct).ConfigureAwait(false);

                    List<string> retrievedTop10 = searchResult.Hits
                        .Select(static h => NormalizePath(h.Path))
                        .Distinct(StringComparer.Ordinal)
                        .Take(10)
                        .ToList();

                    IReadOnlyList<DedupCandidateFeatures> dedupCandidates = Array.Empty<DedupCandidateFeatures>();

                    if (canUseVector)
                    {
                        dedupCandidates = await GetOrComputeDedupCandidatesAsync(
                            variantCtx,
                            evalCase,
                            queryVectorCache,
                            dedupCache,
                            retrievedTop10,
                            corpusByPath,
                            ct).ConfigureAwait(false);
                    }

                    string predictedAction = "new";
                    string? predictedDuplicateTarget = null;
                    DedupDecision? dedupDecision = null;
                    bool arbitrated = false;

                    if (dedupCandidates.Count > 0)
                    {
                        var cascadeDecision = await _dedupCascade.DecideAsync(
                            new DedupCascadeInput(
                                CaseId: evalCase.Id,
                                NewText: evalCase.Input,
                                NewTitle: BuildPseudoTitle(evalCase.Input),
                                NewFolder: null,
                                NewNoteType: null,
                                Candidates: dedupCandidates,
                                GoldAction: evalCase.Gold.Action,
                                GoldTarget: evalCase.Gold.DuplicateOf),
                            allowArbitration: canUseLlm,
                            ct: ct).ConfigureAwait(false);

                        arbitrated = cascadeDecision.Arbitrated;

                        dedupDecision = new DedupDecision(
                            Kind: cascadeDecision.Action == "merge" ? DedupDecisionKind.Merge : DedupDecisionKind.New,
                            TargetPath: cascadeDecision.TargetPath,
                            TopScore: cascadeDecision.Features.Cosine,
                            Margin: cascadeDecision.Features.MarginTop1Top2);

                        if (dedupPairKeys.Add((evalCase.Id, variantOrdinal)))
                        {
                            _dedupPairs.Add(DedupPairDataset.FromDecision(
                                new DedupCascadeInput(
                                    evalCase.Id,
                                    evalCase.Input,
                                    BuildPseudoTitle(evalCase.Input),
                                    null,
                                    null,
                                    dedupCandidates,
                                    evalCase.Gold.Action,
                                    evalCase.Gold.DuplicateOf),
                                cascadeDecision,
                                configName));
                        }
                    }

                    if (dedupDecision is not null)
                    {
                        if (dedupDecision.Kind == DedupDecisionKind.Merge)
                        {
                            predictedAction = "merge";
                            predictedDuplicateTarget = dedupDecision.TargetPath;
                        }
                        else if (dedupDecision.Kind == DedupDecisionKind.Arbitrate && !canUseLlm)
                        {
                            predictedAction = "new";
                            predictedDuplicateTarget = null;
                        }
                    }

                    IReadOnlyList<string> proposedLinks;
                    IReadOnlyList<string> proposedUpMaps;
                    IReadOnlyList<string>? secondRunProposedLinks = null;
                    IReadOnlyList<string>? shortlistLines = null;
                    string? llmRawResponse = null;
                    string? llmParseError = null;
                    EvalLlmSelection? llmParsedSelection = null;
                    IReadOnlyList<string> llmRejectedTokens = Array.Empty<string>();

                    if (canUseLlm)
                    {
                        // Up-карты в LLM не передаются и всегда остаются детерминированными.
                        proposedUpMaps = SelectProposedUpMapsDeterministic(
                            retrievedTop10,
                            corpusByPath,
                            cfg.Graph);

                        // Заголовки up-карт идут в промпт только как контекст ([type:map]),
                        // в выбор keep они не входят и не меняются моделью.
                        List<string> upMapTitles = SelectUpMapTitles(proposedUpMaps, corpusByPath);

                        IReadOnlyList<string> deterministicTop5 = SelectProposedLinksDeterministic(
                            retrievedTop10,
                            corpusByPath,
                            predictedDuplicateTarget);

                        List<Top5Candidate> top5Candidates = BuildTop5Candidates(deterministicTop5, corpusByPath);

                        LlmTop5FilterResult primary = await _llmTop5Filter!
                            .FilterAsync(evalCase.Input, top5Candidates, upMapTitles, ct)
                            .ConfigureAwait(false);

                        proposedLinks = primary.ProposedLinks;
                        shortlistLines = primary.CandidateLines;
                        llmRawResponse = primary.RawResponse;
                        llmParseError = primary.ParseError;
                        llmRejectedTokens = primary.RejectedOrdinals
                            .Select(static n => n.ToString(CultureInfo.InvariantCulture))
                            .ToList();
                        totalPromptTokens += primary.PromptTokens;
                        totalRejectedHallucinations += primary.RejectedOrdinals.Count;

                        if (i < stabilitySampleLimit)
                        {
                            LlmTop5FilterResult secondary = await _llmTop5Filter!
                                .FilterAsync(evalCase.Input, top5Candidates, upMapTitles, ct)
                                .ConfigureAwait(false);

                            secondRunProposedLinks = secondary.ProposedLinks;
                        }
                    }
                    else
                    {
                        proposedLinks = SelectProposedLinksDeterministic(
                            retrievedTop10,
                            corpusByPath,
                            predictedDuplicateTarget);

                        proposedUpMaps = SelectProposedUpMapsDeterministic(
                            retrievedTop10,
                            corpusByPath,
                            cfg.Graph);
                    }

                    Dictionary<string, string> resolvedMentions = ResolveMentionsDeterministic(
                        evalCase.Input,
                        retrievedTop10,
                        corpusByPath,
                        corpusAliases);

                    sw.Stop();

                    List<string> missedMentions = FindMissedMentions(evalCase.Gold.Mentions, resolvedMentions);

                    caseEvaluations.Add(new LinkCaseEvaluation(
                        CaseId: evalCase.Id,
                        Gold: evalCase.Gold,
                        RetrievedTop10: retrievedTop10,
                        ProposedLinks: proposedLinks,
                        ProposedUpMaps: proposedUpMaps,
                        ResolvedMentions: resolvedMentions,
                        PredictedAction: predictedAction,
                        PredictedDuplicateTarget: predictedDuplicateTarget,
                        OutOfCandidateCount: 0,
                        SecondRunProposedLinks: secondRunProposedLinks,
                        Arbitrated: arbitrated,
                        ElapsedMs: sw.Elapsed.TotalMilliseconds));

                    traceEntries.Add(new LinkCaseTraceEntry(
                        ConfigName: cfg.Name,
                        CaseId: evalCase.Id,
                        Input: evalCase.Input,
                        Gold: evalCase.Gold,
                        RetrievedTop10: retrievedTop10,
                        DedupTop5: dedupCandidates.Take(5).Select(c => new DedupCandidate(c.Path, c.Cosine)).ToList(),
                        DedupDecision: dedupDecision,
                        ProposedLinks: proposedLinks,
                        ProposedUpMaps: proposedUpMaps,
                        ResolvedMentions: resolvedMentions,
                        MissedMentions: missedMentions,
                        PredictedAction: predictedAction,
                        PredictedDuplicateTarget: predictedDuplicateTarget,
                        Arbitrated: arbitrated,
                        ShortlistLines: shortlistLines,
                        LlmRawResponse: llmRawResponse,
                        LlmParseError: llmParseError,
                        LlmParsedSelection: llmParsedSelection,
                        LlmRejectedTokens: llmRejectedTokens,
                        LlmSecondRunLinks: secondRunProposedLinks,
                        ElapsedMs: sw.Elapsed.TotalMilliseconds));
                }

                LinkMetrics metrics = LinkMetricsCalculator.Compute(caseEvaluations);
                double linkPrecisionAt5Related = ComputeLinkPrecisionAt5RelatedAverage(caseEvaluations);
                string cfgPromptHash = canUseLlm ? promptHash : string.Empty;

                ablationResults.Add(new AblationResult(cfg, metrics, totalPromptTokens, cfgPromptHash));
                configReports.Add(new LinkEvalConfigReport(cfg, metrics, linkPrecisionAt5Related, totalPromptTokens, cfgPromptHash, totalRejectedHallucinations));
            }

            IReadOnlyList<ThresholdSweepPoint> dedupSweep = Array.Empty<ThresholdSweepPoint>();
            DedupScoreSummary? dedupStats = null;

            if (_embeddingClient is not null && cases.Count > 0)
            {
                VariantIndexContext? sweepCtx = null;
                if (sweepVariant is not null && variantCache.TryGetValue(sweepVariant, out VariantIndexContext? foundSweepCtx))
                {
                    sweepCtx = foundSweepCtx;
                }
                else if (variantCache.Count > 0)
                {
                    sweepCtx = variantCache.Values.First();
                    if (!sweepCtx.VectorsComputed)
                    {
                        await PopulateVariantVectorsAsync(sweepCtx, corpusByPath, ct).ConfigureAwait(false);
                    }
                }

                if (sweepCtx is not null && sweepCtx.VectorsComputed)
                {
                    var sweepCases = new List<DedupSweepCase>(cases.Count);
                    var mergeTopScores = new List<double>();
                    var newTopScores = new List<double>();

                    for (int i = 0; i < cases.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        LinkEvalCase evalCase = cases[i];
                        IReadOnlyList<DedupCandidateFeatures> featuresList = await GetOrComputeDedupCandidatesAsync(
                            sweepCtx,
                            evalCase,
                            queryVectorCache,
                            dedupCache,
                            Array.Empty<string>(),
                            corpusByPath,
                            ct).ConfigureAwait(false);

                        var candidates = featuresList.Select(f => new DedupCandidate(f.Path, f.Cosine)).ToList();

                        string? goldDuplicate = string.IsNullOrWhiteSpace(evalCase.Gold.DuplicateOf)
                            ? null
                            : NormalizePath(evalCase.Gold.DuplicateOf);

                        double top1Score = candidates.Count > 0 ? candidates[0].CosineScore : 0.0;
                        if (goldDuplicate is not null)
                        {
                            DedupCandidate? targetCand = candidates.FirstOrDefault(
                                c => string.Equals(c.Path, goldDuplicate, StringComparison.Ordinal));
                            mergeTopScores.Add(targetCand?.CosineScore ?? 0.0);
                        }
                        else
                        {
                            newTopScores.Add(top1Score);
                        }

                        sweepCases.Add(new DedupSweepCase(evalCase.Id, goldDuplicate, candidates));
                    }

                    dedupSweep = LinkMetricsCalculator.SweepDedupThresholds(
                        sweepCases,
                        minThreshold: 0.62,
                        maxThreshold: 0.96,
                        step: 0.02,
                        marginDelta: sweepMarginDelta);

                    dedupStats = new DedupScoreSummary(
                        MergeCount: mergeTopScores.Count,
                        NewCount: newTopScores.Count,
                        MinMergeCosine: mergeTopScores.Count > 0 ? mergeTopScores.Min() : null,
                        MaxMergeCosine: mergeTopScores.Count > 0 ? mergeTopScores.Max() : null,
                        MaxNewCosine: newTopScores.Count > 0 ? newTopScores.Max() : null);
                }
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            (string jsonPath, string mdPath, string traceLogPath, string traceNdjsonPath) = ResolveUniqueReportPaths(now);

            string chatModel = ResolveChatModelName(_chatRouter);
            string chatProfile = _chatRouter is null ? "offline" : "extract";
            string embedModel = _embeddingClient?.ModelId ?? "none";

            var report = new LinkEvalReport(
                At: now,
                GitCommit: gitCommit,
                PipelineVersion: pipelineVersion,
                CorpusManifestHash: corpusManifestHash,
                ModelFingerprint: EvalReportWriter.GetModelFingerprint(chatModel, embedModel),
                Env: envFingerprint,
                Model: chatModel,
                Profile: chatProfile,
                PromptPack: PromptPackName,
                PromptHash: promptHash,
                EmbedModel: embedModel,
                Live: live,
                CaseCount: cases.Count,
                CorpusCount: _corpus.Count,
                Results: configReports,
                DedupSweep: dedupSweep,
                DedupStats: dedupStats,
                LastReportJsonPath: jsonPath,
                LastReportMarkdownPath: mdPath,
                LastTraceLogPath: traceLogPath,
                LastTraceNdjsonPath: traceNdjsonPath);

            string jsonContent = JsonSerializer.Serialize(report, ReportJsonOptions);
            string mdContent = FormatReportMarkdown(report);
            string traceLogContent = FormatTraceLog(report, traceEntries);
            string traceNdjsonContent = FormatTraceNdjson(traceEntries);

            await AtomicWriter.WriteAllTextAtomicAsync(jsonPath, jsonContent, ct).ConfigureAwait(false);
            await AtomicWriter.WriteAllTextAtomicAsync(mdPath, mdContent, ct).ConfigureAwait(false);
            await AtomicWriter.WriteAllTextAtomicAsync(traceLogPath, traceLogContent, ct).ConfigureAwait(false);
            await AtomicWriter.WriteAllTextAtomicAsync(traceNdjsonPath, traceNdjsonContent, ct).ConfigureAwait(false);

        // Дамп пар для оффлайн-калибровки (трек B).
        await DedupPairDataset.WriteAsync(
            Path.Combine(_vaultRoot, DedupPairDataset.DefaultRelativePath.Replace('/', Path.DirectorySeparatorChar)),
            _dedupPairs);

            LastReportJsonPath = jsonPath;
            LastReportMarkdownPath = mdPath;
            LastTraceLogPath = traceLogPath;
            LastTraceNdjsonPath = traceNdjsonPath;
            LastReport = report;

            return ablationResults;
        }
        finally
        {
            foreach (VariantIndexContext ctx in variantCache.Values)
            {
                ctx.Index.Dispose();
            }

            SqliteConnection.ClearAllPools();

            if (Directory.Exists(tempRoot))
            {
                try
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
                catch (IOException)
                {
                    // Best-effort cleanup if OS holds a transient handle during cancellation.
                }
                catch (UnauthorizedAccessException)
                {
                    // Best-effort cleanup.
                }
            }
        }
    }

    public async Task<string> CompareAsync(string reportA, string reportB, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reportA);
        ArgumentException.ThrowIfNullOrWhiteSpace(reportB);
        ct.ThrowIfCancellationRequested();

        string fullPathA = Path.GetFullPath(reportA);
        string fullPathB = Path.GetFullPath(reportB);

        if (!File.Exists(fullPathA))
        {
            throw new FileNotFoundException($"Eval report A not found: '{fullPathA}'.", fullPathA);
        }

        if (!File.Exists(fullPathB))
        {
            throw new FileNotFoundException($"Eval report B not found: '{fullPathB}'.", fullPathB);
        }

        string jsonA = await File.ReadAllTextAsync(fullPathA, Encoding.UTF8, ct).ConfigureAwait(false);
        string jsonB = await File.ReadAllTextAsync(fullPathB, Encoding.UTF8, ct).ConfigureAwait(false);

        LinkEvalReport parsedA = JsonSerializer.Deserialize<LinkEvalReport>(jsonA, ReportJsonOptions)
            ?? throw new InvalidDataException($"Eval report '{fullPathA}' deserialized to null.");
        LinkEvalReport parsedB = JsonSerializer.Deserialize<LinkEvalReport>(jsonB, ReportJsonOptions)
            ?? throw new InvalidDataException($"Eval report '{fullPathB}' deserialized to null.");

        var mapA = new Dictionary<string, LinkEvalConfigReport>(StringComparer.OrdinalIgnoreCase);
        foreach (LinkEvalConfigReport row in parsedA.Results)
        {
            mapA.TryAdd(row.Config.Name, row);
        }

        var commonPairs = new List<(LinkEvalConfigReport A, LinkEvalConfigReport B)>();
        foreach (LinkEvalConfigReport rowB in parsedB.Results)
        {
            if (mapA.TryGetValue(rowB.Config.Name, out LinkEvalConfigReport? rowA))
            {
                commonPairs.Add((rowA, rowB));
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine("# LinkEval Comparison");
        sb.AppendLine();
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"- Report A: `{fullPathA}` ({parsedA.At:O}, Model={parsedA.Model}, EmbedModel={parsedA.EmbedModel}, PromptHash={parsedA.PromptHash})"));
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"- Report B: `{fullPathB}` ({parsedB.At:O}, Model={parsedB.Model}, EmbedModel={parsedB.EmbedModel}, PromptHash={parsedB.PromptHash})"));
        sb.AppendLine();

        if (commonPairs.Count == 0)
        {
            sb.AppendLine("No common ablation configurations found between the two reports.");
            return sb.ToString();
        }

        sb.AppendLine("| Config | Metric | Report A | Report B | Delta (B - A) |");
        sb.AppendLine("| :--- | :--- | ---: | ---: | ---: |");

        foreach ((LinkEvalConfigReport a, LinkEvalConfigReport b) in commonPairs)
        {
            LinkMetrics ma = a.Metrics;
            LinkMetrics mb = b.Metrics;

            AppendDoubleDeltaRow(sb, b.Config.Name, "RecallAt10", ma.RecallAt10, mb.RecallAt10);
            AppendDoubleDeltaRow(sb, b.Config.Name, "Mrr", ma.Mrr, mb.Mrr);
            AppendDoubleDeltaRow(sb, b.Config.Name, "LinkPrecisionAt5", ma.LinkPrecisionAt5, mb.LinkPrecisionAt5);
            AppendDoubleDeltaRow(sb, b.Config.Name, "HardNegativeInTop5", ma.HardNegativeInTop5, mb.HardNegativeInTop5);
            AppendIntDeltaRow(sb, b.Config.Name, "OutOfCandidateLinks", ma.OutOfCandidateLinks, mb.OutOfCandidateLinks);
            AppendIntDeltaRow(sb, b.Config.Name, "FalseMerges", ma.FalseMerges, mb.FalseMerges);
            AppendDoubleDeltaRow(sb, b.Config.Name, "StabilityJaccard", ma.StabilityJaccard, mb.StabilityJaccard);
            AppendDoubleDeltaRow(sb, b.Config.Name, "P95Ms", ma.P95Ms, mb.P95Ms, format: "0.00");
        }

        return sb.ToString();
    }

    public static string FormatReportMarkdown(LinkEvalReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var sb = new StringBuilder();
        sb.AppendLine("# SecondBrain LinkEval Report");
        sb.AppendLine();
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"- At: {report.At:O}"));
        sb.AppendLine($"- Model: {report.Model}");
        sb.AppendLine($"- Profile: {report.Profile}");
        sb.AppendLine($"- PromptPack: {report.PromptPack}");
        sb.AppendLine($"- PromptHash: {report.PromptHash}");
        sb.AppendLine($"- EmbedModel: {report.EmbedModel}");
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"- Live: {(report.Live ? "true" : "false")}"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"- Cases: {report.CaseCount}, Corpus: {report.CorpusCount}"));
        sb.AppendLine($"- LastReportJsonPath: {report.LastReportJsonPath}");
        sb.AppendLine($"- LastReportMarkdownPath: {report.LastReportMarkdownPath}");
        if (!string.IsNullOrWhiteSpace(report.LastTraceLogPath))
        {
            sb.AppendLine($"- LastTraceLogPath: {report.LastTraceLogPath}");
        }

        if (!string.IsNullOrWhiteSpace(report.LastTraceNdjsonPath))
        {
            sb.AppendLine($"- LastTraceNdjsonPath: {report.LastTraceNdjsonPath}");
        }

        sb.AppendLine();
        sb.AppendLine("## Results");
        sb.AppendLine();
        sb.AppendLine("| Config | Variant | RecallAt10 | Mrr | LinkPrecisionAt5 | LinkRecallAt10 | LinkF1 | HardNegativeInTop5 | UpMapAccuracy | MentionAccuracy | FalseMerges | FalseSplits | OutOfCandidateLinks | RejectedHallucinations | StabilityJaccard | ArbitrationRate | P95Ms | PromptTokens |");
        sb.AppendLine("| :--- | :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");

        foreach (LinkEvalConfigReport row in report.Results)
        {
            LinkMetrics m = row.Metrics;
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| {row.Config.Name} | {row.Config.ChunkTextVariant} | {m.RecallAt10:0.000} | {m.Mrr:0.000} | {m.LinkPrecisionAt5:0.000} | {m.LinkRecallAt10:0.000} | {m.LinkF1:0.000} | {m.HardNegativeInTop5:0.000} | {m.UpMapAccuracy:0.000} | {m.MentionAccuracy:0.000} | {m.FalseMerges} | {m.FalseSplits} | {m.OutOfCandidateLinks} | {row.RejectedHallucinations} | {m.StabilityJaccard:0.000} | {m.ArbitrationRate:0.000} | {m.P95Ms:0.00} | {row.PromptTokens} |"));
        }

        sb.AppendLine();
        sb.AppendLine("## DedupSweep");
        sb.AppendLine();

        if (report.DedupStats is { } stats)
        {
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"_Cosine range — merge ({stats.MergeCount}): [{stats.MinMergeCosine:0.000} .. {stats.MaxMergeCosine:0.000}], max new ({stats.NewCount}): {stats.MaxNewCosine:0.000}_"));
            sb.AppendLine();
        }

        if (report.DedupSweep.Count == 0)
        {
            sb.AppendLine("_No DedupSweep points (embedding client unavailable or empty cases)._");
        }
        else
        {
            sb.AppendLine("| Threshold | FalseMerges | FalseSplits | F1 |");
            sb.AppendLine("| ---: | ---: | ---: | ---: |");

            foreach (ThresholdSweepPoint point in report.DedupSweep)
            {
                sb.AppendLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"| {point.Threshold:0.00} | {point.FalseMerges} | {point.FalseSplits} | {point.F1:0.000} |"));
            }
        }

        return sb.ToString();
    }

    public static string ComputePromptHash()
    {
        string combined = $"{LlmTop5Filter.DefaultSystemPrompt}\n{LlmTop5Filter.JsonSchema}";
        byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes(combined));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>
    /// Честная метрика LinkPrecisionAt5Related для одной конфигурации: среднее по кейсам
    /// от <see cref="EvalReportWriter.ComputeLinkPrecisionAt5Related(IReadOnlyList{string}, LinkGold)"/>
    /// (precision@5 строго по gold Related, без up-карт). Кейс участвует в знаменателе, если
    /// у него есть gold Related или непустой предложенный top-5 — зеркально знаменателю
    /// legacy-метрики LinkPrecisionAt5 в LinkMetricsCalculator.
    /// </summary>
    public static double ComputeLinkPrecisionAt5RelatedAverage(IReadOnlyList<LinkCaseEvaluation> cases)
    {
        ArgumentNullException.ThrowIfNull(cases);

        double sum = 0.0;
        int caseCount = 0;

        foreach (LinkCaseEvaluation evaluation in cases)
        {
            List<string> proposedTop5 = evaluation.ProposedLinks.Take(5).ToList();
            if (evaluation.Gold.Related.Length == 0 && proposedTop5.Count == 0)
            {
                continue;
            }

            caseCount++;
            sum += EvalReportWriter.ComputeLinkPrecisionAt5Related(proposedTop5, evaluation.Gold);
        }

        return caseCount == 0 ? 0.0 : sum / caseCount;
    }

    private static string FormatTraceLog(LinkEvalReport report, IReadOnlyList<LinkCaseTraceEntry> entries)
    {
        var sb = new StringBuilder();
        sb.AppendLine("========================================================================");
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"LinkEval Trace Log @ {report.At:O}"));
        sb.AppendLine($"Model={report.Model} | EmbedModel={report.EmbedModel} | PromptPack={report.PromptPack} | Live={report.Live}");
        sb.AppendLine("========================================================================");
        sb.AppendLine();

        string? currentConfig = null;
        foreach (LinkCaseTraceEntry entry in entries)
        {
            if (!string.Equals(currentConfig, entry.ConfigName, StringComparison.Ordinal))
            {
                currentConfig = entry.ConfigName;
                sb.AppendLine($"#################### CONFIG: {currentConfig} ####################");
                sb.AppendLine();
            }

            bool isFalseMerge = string.Equals(entry.PredictedAction, "merge", StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrEmpty(entry.Gold.DuplicateOf) ||
                 !string.Equals(entry.PredictedDuplicateTarget, entry.Gold.DuplicateOf, StringComparison.Ordinal));
            bool isFalseSplit = !string.IsNullOrEmpty(entry.Gold.DuplicateOf) &&
                string.Equals(entry.PredictedAction, "new", StringComparison.OrdinalIgnoreCase);

            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"[{entry.ConfigName}] Case: {entry.CaseId} | ElapsedMs={entry.ElapsedMs:0.00} | GoldAction={entry.Gold.Action} | PredAction={entry.PredictedAction} | PredDup={entry.PredictedDuplicateTarget ?? "null"} | Arbitrated={entry.Arbitrated} | FalseMerge={isFalseMerge} | FalseSplit={isFalseSplit}"));
            sb.AppendLine($"  Input: {entry.Input}");
            sb.AppendLine($"  Gold.Related: [{string.Join(", ", entry.Gold.Related)}]");
            sb.AppendLine($"  Gold.Up: [{string.Join(", ", entry.Gold.Up)}]");
            sb.AppendLine($"  Gold.HardNegatives: [{string.Join(", ", entry.Gold.HardNegatives)}]");
            sb.AppendLine($"  Gold.DuplicateOf: {entry.Gold.DuplicateOf ?? "null"}");

            var relSet = new HashSet<string>(entry.Gold.Related, StringComparer.Ordinal);
            var upSet = new HashSet<string>(entry.Gold.Up, StringComparer.Ordinal);
            var hnSet = new HashSet<string>(entry.Gold.HardNegatives, StringComparer.Ordinal);

            sb.AppendLine("  RetrievedTop10:");
            for (int i = 0; i < entry.RetrievedTop10.Count; i++)
            {
                string path = entry.RetrievedTop10[i];
                var markers = new List<string>(4);
                if (relSet.Contains(path))
                {
                    markers.Add("GOLD_REL");
                }

                if (upSet.Contains(path))
                {
                    markers.Add("GOLD_UP");
                }

                if (hnSet.Contains(path))
                {
                    markers.Add("HARD_NEG");
                }

                if (string.Equals(entry.Gold.DuplicateOf, path, StringComparison.Ordinal))
                {
                    markers.Add("GOLD_DUP");
                }

                string tag = markers.Count > 0 ? $" [{string.Join(",", markers)}]" : string.Empty;
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"    {i + 1}. {path}{tag}"));
            }

            if (entry.DedupTop5.Count > 0)
            {
                string dedupStr = string.Join(
                    ", ",
                    entry.DedupTop5.Select(static d => string.Create(CultureInfo.InvariantCulture, $"{d.Path}={d.CosineScore:0.000}")));
                sb.AppendLine($"  DedupTop5: {dedupStr}");
                if (entry.DedupDecision is { } dd)
                {
                    sb.AppendLine(string.Create(
                        CultureInfo.InvariantCulture,
                        $"  DedupDecision: {dd.Kind} | TopScore={dd.TopScore:0.000} | Margin={dd.Margin:0.000} | Target={dd.TargetPath ?? "null"}"));
                }
            }

            sb.AppendLine($"  ProposedLinks: [{string.Join(", ", entry.ProposedLinks)}]");
            sb.AppendLine($"  ProposedUpMaps: [{string.Join(", ", entry.ProposedUpMaps)}]");

            if (entry.Gold.Mentions.Count > 0)
            {
                string resolvedStr = string.Join(", ", entry.ResolvedMentions.Select(kvp => $"{kvp.Key}=>{kvp.Value}"));
                sb.AppendLine($"  ResolvedMentions: {{{resolvedStr}}}");
                if (entry.MissedMentions.Count > 0)
                {
                    sb.AppendLine($"  MISSED_MENTIONS: [{string.Join(", ", entry.MissedMentions)}]");
                }
            }

            if (entry.ShortlistLines is not null)
            {
                sb.AppendLine("  LLM Shortlist:");
                foreach (string line in entry.ShortlistLines)
                {
                    sb.AppendLine($"    {line}");
                }

                sb.AppendLine($"  LLM RawResponse: {entry.LlmRawResponse ?? "<null>"}");
                if (!string.IsNullOrWhiteSpace(entry.LlmParseError))
                {
                    sb.AppendLine($"  LLM ParseError: {entry.LlmParseError}");
                }

                sb.AppendLine(entry.LlmParsedSelection is not null
                    ? $"  LLM ParsedSelection: {JsonSerializer.Serialize(entry.LlmParsedSelection, TraceNdjsonOptions)}"
                    : "  LLM ParsedSelection: <null>");

                if (entry.LlmRejectedTokens.Count > 0)
                {
                    sb.AppendLine($"  LLM RejectedOutOfCandidateTokens: [{string.Join(", ", entry.LlmRejectedTokens)}]");
                }

                if (entry.LlmSecondRunLinks is not null)
                {
                    sb.AppendLine($"  LLM SecondRunProposedLinks: [{string.Join(", ", entry.LlmSecondRunLinks)}]");
                }
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static string FormatTraceNdjson(IReadOnlyList<LinkCaseTraceEntry> entries)
    {
        var sb = new StringBuilder();
        foreach (LinkCaseTraceEntry entry in entries)
        {
            sb.AppendLine(JsonSerializer.Serialize(entry, TraceNdjsonOptions));
        }

        return sb.ToString();
    }

    private static List<string> FindMissedMentions(
        IReadOnlyDictionary<string, string> goldMentions,
        IReadOnlyDictionary<string, string> resolvedMentions)
    {
        var missed = new List<string>();
        foreach (KeyValuePair<string, string> kvp in goldMentions)
        {
            bool matched = resolvedMentions.TryGetValue(kvp.Key, out string? exactPath) &&
                string.Equals(exactPath, kvp.Value, StringComparison.Ordinal);

            if (!matched)
            {
                foreach (KeyValuePair<string, string> resolved in resolvedMentions)
                {
                    if (string.Equals(resolved.Key, kvp.Key, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(resolved.Value, kvp.Value, StringComparison.Ordinal))
                    {
                        matched = true;
                        break;
                    }
                }
            }

            if (!matched)
            {
                missed.Add($"{kvp.Key}=>{kvp.Value}");
            }
        }

        return missed;
    }

    private (string JsonPath, string MdPath, string TraceLogPath, string TraceNdjsonPath) ResolveUniqueReportPaths(DateTimeOffset now)
    {
        string evalDir = Path.Combine(_vaultRoot, ".brain", "eval");
        Directory.CreateDirectory(evalDir);

        string stamp = now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string jsonPath = Path.Combine(evalDir, $"{stamp}.json");
        string mdPath = Path.Combine(evalDir, $"{stamp}.md");
        string traceLogPath = Path.Combine(evalDir, $"{stamp}.trace.log");
        string traceNdjsonPath = Path.Combine(evalDir, $"{stamp}.trace.ndjson");

        int suffix = 1;
        while (File.Exists(jsonPath) || File.Exists(mdPath) || File.Exists(traceLogPath) || File.Exists(traceNdjsonPath))
        {
            jsonPath = Path.Combine(evalDir, $"{stamp}-{suffix}.json");
            mdPath = Path.Combine(evalDir, $"{stamp}-{suffix}.md");
            traceLogPath = Path.Combine(evalDir, $"{stamp}-{suffix}.trace.log");
            traceNdjsonPath = Path.Combine(evalDir, $"{stamp}-{suffix}.trace.ndjson");
            suffix++;
        }

        return (jsonPath, mdPath, traceLogPath, traceNdjsonPath);
    }

    private async Task<VariantIndexContext> CreateAndIndexVariantAsync(
        string tempRoot,
        int variantOrdinal,
        string variant,
        CancellationToken ct)
    {
        string variantRoot = Path.Combine(tempRoot, $"variant_{variantOrdinal}");
        Directory.CreateDirectory(variantRoot);

        string dbPath = Path.Combine(variantRoot, ".brain", "index.db");
        var vaultStore = new FileSystemVaultStore(variantRoot);
        var index = new SqliteVaultIndex(
            variantRoot,
            vaultStore,
            _timeProvider,
            dbPath: dbPath,
            embeddingClient: _embeddingClient);

        try
        {
            await index.EnsureInitializedAsync(ct).ConfigureAwait(false);

            foreach (NoteDocument doc in _corpus)
            {
                ct.ThrowIfCancellationRequested();
                await index.UpsertAsync(doc, ct).ConfigureAwait(false);
            }

            return new VariantIndexContext(variant, dbPath, index);
        }
        catch
        {
            index.Dispose();
            throw;
        }
    }

    private async Task PopulateVariantVectorsAsync(
        VariantIndexContext variantCtx,
        IReadOnlyDictionary<string, NoteDocument> corpusByPath,
        CancellationToken ct)
    {
        if (_embeddingClient is null || variantCtx.VectorsComputed)
        {
            return;
        }

        string connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = variantCtx.DbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString();

        var chunkEntries = new List<StoredChunkRow>();
        var embedTexts = new List<string>();

        await using (var connection = new SqliteConnection(connectionString))
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);

            await using SqliteCommand selectCmd = connection.CreateCommand();
            selectCmd.CommandText = """
                SELECT chunk_id, path, header_breadcrumb, body
                FROM chunks
                ORDER BY path, chunk_index;
                """;

            // Rows come ordered by path and chunk_index, so the first row of a new path is the first
            // emitted chunk of that note. Variant 'title_once' depends on this flag.
            string? previousPath = null;

            await using SqliteDataReader reader = await selectCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                string chunkId = reader.GetString(0);
                string path = NormalizePath(reader.GetString(1));
                string breadcrumb = reader.GetString(2);
                string body = reader.GetString(3);

                if (!corpusByPath.TryGetValue(path, out NoteDocument? doc))
                {
                    throw new InvalidOperationException($"Indexed chunk '{chunkId}' refers to missing corpus path '{path}'.");
                }

                bool isFirstChunkOfNote = !string.Equals(path, previousPath, StringComparison.Ordinal);
                previousPath = path;

                string embedText = BuildChunkEmbedText(doc, breadcrumb, body, variantCtx.Variant, isFirstChunkOfNote);
                chunkEntries.Add(new StoredChunkRow(chunkId, path, embedText));
                embedTexts.Add(embedText);
            }
        }

        if (chunkEntries.Count == 0)
        {
            variantCtx.VectorsComputed = true;
            return;
        }

        var allVectors = new List<float[]>(chunkEntries.Count);
        for (int offset = 0; offset < embedTexts.Count; offset += EmbedBatchSize)
        {
            ct.ThrowIfCancellationRequested();
            int count = Math.Min(EmbedBatchSize, embedTexts.Count - offset);
            IReadOnlyList<string> batch = embedTexts.GetRange(offset, count);
            IReadOnlyList<float[]> batchVectors = await _embeddingClient.EmbedDocumentsAsync(batch, ct)
                .ConfigureAwait(false);

            if (batchVectors.Count != count)
            {
                throw new InvalidOperationException(
                    $"Embedding client returned {batchVectors.Count} vectors for {count} chunks.");
            }

            for (int j = 0; j < batchVectors.Count; j++)
            {
                allVectors.Add(NormalizeL2(batchVectors[j]));
            }
        }

        string nowIso = _timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        int dimensions = allVectors[0].Length;

        await using (var connection = new SqliteConnection(connectionString))
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await using var pragmaCmd = connection.CreateCommand();
            pragmaCmd.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA foreign_keys = ON;";
            await pragmaCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using var updateChunkCmd = connection.CreateCommand();
            updateChunkCmd.Transaction = transaction;
            updateChunkCmd.CommandText = "UPDATE chunks SET embed_text = @embed_text WHERE chunk_id = @chunk_id;";
            SqliteParameter pChunkEmbed = updateChunkCmd.Parameters.Add("@embed_text", SqliteType.Text);
            SqliteParameter pChunkId = updateChunkCmd.Parameters.Add("@chunk_id", SqliteType.Text);

            await using var insertVecCmd = connection.CreateCommand();
            insertVecCmd.Transaction = transaction;
            insertVecCmd.CommandText = """
                INSERT OR REPLACE INTO chunk_vectors (chunk_id, embedding, model, updated_at)
                VALUES (@chunk_id, @embedding, @model, @updated_at);
                """;
            SqliteParameter pVecChunkId = insertVecCmd.Parameters.Add("@chunk_id", SqliteType.Text);
            SqliteParameter pVecBlob = insertVecCmd.Parameters.Add("@embedding", SqliteType.Blob);
            SqliteParameter pVecModel = insertVecCmd.Parameters.Add("@model", SqliteType.Text);
            SqliteParameter pVecUpdated = insertVecCmd.Parameters.Add("@updated_at", SqliteType.Text);

            await using var updateQueueCmd = connection.CreateCommand();
            updateQueueCmd.Transaction = transaction;
            updateQueueCmd.CommandText = """
                UPDATE embedding_queue
                SET status = 'done', updated_at = @updated_at
                WHERE chunk_id = @chunk_id;
                """;
            SqliteParameter pQueueUpdated = updateQueueCmd.Parameters.Add("@updated_at", SqliteType.Text);
            SqliteParameter pQueueChunkId = updateQueueCmd.Parameters.Add("@chunk_id", SqliteType.Text);

            pVecModel.Value = _embeddingClient.ModelId;
            pVecUpdated.Value = nowIso;
            pQueueUpdated.Value = nowIso;

            for (int i = 0; i < chunkEntries.Count; i++)
            {
                StoredChunkRow row = chunkEntries[i];
                float[] normalizedVector = allVectors[i];
                byte[] bytes = MemoryMarshal.AsBytes(normalizedVector.AsSpan()).ToArray();

                pChunkEmbed.Value = row.EmbedText;
                pChunkId.Value = row.ChunkId;
                await updateChunkCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                pVecChunkId.Value = row.ChunkId;
                pVecBlob.Value = bytes;
                await insertVecCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                pQueueChunkId.Value = row.ChunkId;
                await updateQueueCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                variantCtx.ChunkVectors.Add((row.Path, normalizedVector));
            }

            await using var metaCmd = connection.CreateCommand();
            metaCmd.Transaction = transaction;
            metaCmd.CommandText = """
                INSERT OR REPLACE INTO index_meta (key, value)
                VALUES ('embedding_model', @model), ('dimensions', @dims);
                """;
            metaCmd.Parameters.AddWithValue("@model", _embeddingClient.ModelId);
            metaCmd.Parameters.AddWithValue("@dims", dimensions.ToString(CultureInfo.InvariantCulture));
            await metaCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        variantCtx.VectorsComputed = true;
    }

    private async Task<IReadOnlyList<DedupCandidateFeatures>> GetOrComputeDedupCandidatesAsync(
        VariantIndexContext variantCtx,
        LinkEvalCase evalCase,
        Dictionary<string, float[]> queryVectorCache,
        Dictionary<(string Variant, string CaseId), IReadOnlyList<DedupCandidate>> dedupCache,
        IReadOnlyList<string> retrievedTop10,
        IReadOnlyDictionary<string, NoteDocument> corpusByPath,
        CancellationToken ct)
    {
        var cacheKey = (variantCtx.Variant, evalCase.Id);
        if (!dedupCache.TryGetValue(cacheKey, out IReadOnlyList<DedupCandidate>? cached))
        {
            if (_embeddingClient is null || variantCtx.ChunkVectors.Count == 0)
            {
                dedupCache[cacheKey] = Array.Empty<DedupCandidate>();
                cached = Array.Empty<DedupCandidate>();
            }
            else
            {
                if (!queryVectorCache.TryGetValue(evalCase.Input, out float[]? queryVector))
                {
                    float[] rawQuery = await _embeddingClient.EmbedQueryAsync(evalCase.Input, ct).ConfigureAwait(false);
                    queryVector = NormalizeL2(rawQuery);
                    queryVectorCache[evalCase.Input] = queryVector;
                }

                if (queryVector.Length == 0)
                {
                    dedupCache[cacheKey] = Array.Empty<DedupCandidate>();
                    cached = Array.Empty<DedupCandidate>();
                }
                else
                {
                    var bestByPath = new Dictionary<string, double>(StringComparer.Ordinal);
                    foreach ((string path, float[] chunkVec) in variantCtx.ChunkVectors)
                    {
                        if (chunkVec.Length != queryVector.Length)
                        {
                            continue;
                        }

                        double cos = DotProduct(queryVector, chunkVec);
                        if (!bestByPath.TryGetValue(path, out double existing) || cos > existing)
                        {
                            bestByPath[path] = cos;
                        }
                    }

                    IReadOnlyList<DedupCandidate> sorted = bestByPath
                        .OrderByDescending(static kvp => kvp.Value)
                        .ThenBy(static kvp => kvp.Key, StringComparer.Ordinal)
                        .Select(static kvp => new DedupCandidate(kvp.Key, kvp.Value))
                        .ToList();

                    dedupCache[cacheKey] = sorted;
                    cached = sorted;
                }
            }
        }

        var result = new List<DedupCandidateFeatures>(cached.Count);
        for (int cp = 0; cp < cached.Count; cp++)
        {
            var cand = cached[cp];
            int cosinePosition = cp + 1;
            string normPath = NormalizePath(cand.Path);
            int rrfIndex = ((IList<string>)retrievedTop10).IndexOf(normPath);
            int rrfRank = rrfIndex >= 0 ? rrfIndex + 1 : retrievedTop10.Count + cosinePosition;

            corpusByPath.TryGetValue(normPath, out NoteDocument? doc);
            string title = doc?.Metadata.Title ?? Path.GetFileNameWithoutExtension(cand.Path);
            string? folder = doc != null ? Path.GetDirectoryName(cand.Path)?.Replace('\\', '/') : null;
            string? noteType = doc?.Metadata.Type.ToString();
            string? snippet = doc != null ? TruncateText(doc.Body ?? string.Empty, 180) : null;

            result.Add(new DedupCandidateFeatures(
                Path: cand.Path,
                Title: title,
                Cosine: cand.CosineScore,
                RrfRank: rrfRank,
                Folder: folder,
                NoteType: noteType,
                Snippet: snippet));
        }

        return result;
    }

    private static List<string> SelectProposedLinksDeterministic(
        IReadOnlyList<string> retrievedTop10,
        IReadOnlyDictionary<string, NoteDocument> corpusByPath,
        string? duplicateTarget)
    {
        var links = new List<string>(5);
        for (int i = 0; i < retrievedTop10.Count && links.Count < 5; i++)
        {
            string path = retrievedTop10[i];
            if (duplicateTarget is not null && string.Equals(path, duplicateTarget, StringComparison.Ordinal))
            {
                continue;
            }

            if (corpusByPath.TryGetValue(path, out NoteDocument? doc) && IsMapNote(doc))
            {
                continue;
            }

            links.Add(path);
        }

        return links;
    }

        private static List<Top5Candidate> BuildTop5Candidates(
            IReadOnlyList<string> links,
            IReadOnlyDictionary<string, NoteDocument> corpusByPath)
        {
            var candidates = new List<Top5Candidate>(links.Count);
            for (int i = 0; i < links.Count && i < 5; i++)
            {
                string path = links[i];
                corpusByPath.TryGetValue(path, out NoteDocument? doc);
                string title = doc?.Metadata.Title ?? Path.GetFileNameWithoutExtension(path);
                string text = doc is not null && !string.IsNullOrWhiteSpace(doc.Body) ? doc.Body : string.Empty;

                candidates.Add(new Top5Candidate(
                    Ordinal: i + 1,
                    Path: path,
                    Title: title,
                    Text: text));
            }

            return candidates;
        }

    private static List<string> SelectProposedUpMapsDeterministic(
        IReadOnlyList<string> retrievedTop10,
        IReadOnlyDictionary<string, NoteDocument> corpusByPath,
        bool useGraph)
    {
        var upMaps = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < retrievedTop10.Count; i++)
        {
            string path = retrievedTop10[i];
            if (corpusByPath.TryGetValue(path, out NoteDocument? doc) && IsMapNote(doc))
            {
                if (seen.Add(path))
                {
                    upMaps.Add(path);
                }
            }
        }

        if (useGraph)
        {
            int seedsInspected = 0;
            for (int i = 0; i < retrievedTop10.Count && seedsInspected < 3; i++)
            {
                string path = retrievedTop10[i];
                if (!corpusByPath.TryGetValue(path, out NoteDocument? doc) || IsMapNote(doc))
                {
                    continue;
                }

                seedsInspected++;
                foreach (string rawUp in doc.Metadata.Up)
                {
                    if (string.IsNullOrWhiteSpace(rawUp))
                    {
                        continue;
                    }

                    string upPath = NormalizePath(rawUp);
                    if (corpusByPath.ContainsKey(upPath) && seen.Add(upPath))
                    {
                        upMaps.Add(upPath);
                    }
                }
            }
        }

        return upMaps;
    }

    /// <summary>
    /// Заголовки up-карт для контекста промпта LLM-фильтра top-5: в выбор keep они не входят
    /// и подсвечиваются маркером <c>[type:map]</c> (см. <see cref="LlmTop5Filter.BuildUserPrompt"/>).
    /// </summary>
    private static List<string> SelectUpMapTitles(
        IReadOnlyList<string> upMaps,
        IReadOnlyDictionary<string, NoteDocument> corpusByPath)
    {
        var titles = new List<string>(upMaps.Count);
        foreach (string path in upMaps)
        {
            corpusByPath.TryGetValue(path, out NoteDocument? doc);
            titles.Add(doc?.Metadata.Title ?? Path.GetFileNameWithoutExtension(path));
        }

        return titles;
    }

    private static Dictionary<string, string> ResolveMentionsDeterministic(
        string inputText,
        IReadOnlyList<string> retrievedTop10,
        IReadOnlyDictionary<string, NoteDocument> corpusByPath,
        IReadOnlyList<CorpusAliasEntry> corpusAliases)
    {
        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(inputText) || corpusAliases.Count == 0)
        {
            return resolved;
        }

        var topRank = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < retrievedTop10.Count; i++)
        {
            topRank.TryAdd(retrievedTop10[i], i);
        }

        List<InputTokenSpan> inputTokens = TokenizeWithSpans(inputText);

        // Pass 1: exact boundary-safe surface substring matches (full titles first, then sub-aliases).
        foreach (CorpusAliasEntry entry in corpusAliases)
        {
            if (entry.Alias.Length < 2)
            {
                continue;
            }

            int idx = FindExactBoundaryMatch(inputText, entry.Alias);
            if (idx >= 0)
            {
                string surface = inputText.Substring(idx, entry.Alias.Length);
                string bestPath = ChooseBestTargetPath(entry, topRank);
                resolved.TryAdd(surface, bestPath);
                resolved.TryAdd(entry.Alias, bestPath);
                if (!entry.IsSubAlias &&
                    corpusByPath.TryGetValue(bestPath, out NoteDocument? doc) &&
                    !string.IsNullOrWhiteSpace(doc.Metadata.Title))
                {
                    resolved.TryAdd(doc.Metadata.Title, bestPath);
                }
            }
        }

        // Pass 2: normalized token-sequence matches (captures Russian inflection via RuNormalizer).
        if (inputTokens.Count > 0)
        {
            foreach (CorpusAliasEntry entry in corpusAliases)
            {
                IReadOnlyList<string> aliasTokens = entry.NormalizedTokens;
                if (aliasTokens.Count == 0)
                {
                    continue;
                }

                if (aliasTokens.Count == 1 && aliasTokens[0].Length < 3)
                {
                    continue;
                }

                for (int i = 0; i <= inputTokens.Count - aliasTokens.Count; i++)
                {
                    bool matched = true;
                    for (int j = 0; j < aliasTokens.Count; j++)
                    {
                        if (!string.Equals(inputTokens[i + j].Normalized, aliasTokens[j], StringComparison.Ordinal))
                        {
                            matched = false;
                            break;
                        }
                    }

                    if (!matched)
                    {
                        continue;
                    }

                    int start = inputTokens[i].Start;
                    int end = inputTokens[i + aliasTokens.Count - 1].End;
                    string surface = inputText[start..end];
                    string bestPath = ChooseBestTargetPath(entry, topRank);

                    resolved.TryAdd(surface, bestPath);
                    resolved.TryAdd(entry.Alias, bestPath);
                    if (!entry.IsSubAlias &&
                        corpusByPath.TryGetValue(bestPath, out NoteDocument? doc) &&
                        !string.IsNullOrWhiteSpace(doc.Metadata.Title))
                    {
                        resolved.TryAdd(doc.Metadata.Title, bestPath);
                    }

                    break;
                }
            }

            // Pass 3: exact Russian noun/case-ending fallback for single-word aliases (handles short proper names).
            foreach (CorpusAliasEntry entry in corpusAliases)
            {
                if (entry.NormalizedTokens.Count != 1 || entry.Alias.Length < 4 || entry.Alias.Contains(' '))
                {
                    continue;
                }

                string aliasLower = entry.Alias.ToLowerInvariant().Replace('ё', 'е');
                for (int i = 0; i < inputTokens.Count; i++)
                {
                    InputTokenSpan tok = inputTokens[i];
                    if (IsRussianCaseInflection(aliasLower, tok.RawLower))
                    {
                        string surface = inputText[tok.Start..tok.End];
                        string bestPath = ChooseBestTargetPath(entry, topRank);
                        resolved.TryAdd(surface, bestPath);
                        resolved.TryAdd(entry.Alias, bestPath);
                        break;
                    }
                }
            }
        }

        return resolved;
    }

    private static bool IsRussianCaseInflection(string aliasLower, string wordLower)
    {
        if (aliasLower.Length < 4 || wordLower.Length < 3)
        {
            return false;
        }

        char last = aliasLower[^1];
        string stemBase = last is 'а' or 'я' or 'о' or 'е' or 'ь' or 'й' or 'ы' or 'и'
            ? aliasLower[..^1]
            : aliasLower;

        if (stemBase.Length < 3 || !wordLower.StartsWith(stemBase, StringComparison.Ordinal))
        {
            return false;
        }

        string suffix = wordLower[stemBase.Length..];
        return RussianCaseEndings.Contains(suffix);
    }

    private static string ChooseBestTargetPath(
        CorpusAliasEntry entry,
        IReadOnlyDictionary<string, int> topRank)
    {
        IReadOnlyList<AliasTargetInfo> targets = entry.Targets;
        if (targets.Count == 1)
        {
            return targets[0].Path;
        }

        AliasTargetInfo best = targets[0];
        int bestRank = topRank.TryGetValue(best.Path, out int r0) ? r0 : int.MaxValue;
        bool bestInTop = bestRank != int.MaxValue;

        for (int i = 1; i < targets.Count; i++)
        {
            AliasTargetInfo candidate = targets[i];
            int candRank = topRank.TryGetValue(candidate.Path, out int rc) ? rc : int.MaxValue;
            bool candInTop = candRank != int.MaxValue;

            if (candInTop != bestInTop)
            {
                if (candInTop)
                {
                    best = candidate;
                    bestRank = candRank;
                    bestInTop = true;
                }

                continue;
            }

            if (entry.IsSubAlias && candidate.IsMap != best.IsMap)
            {
                if (!candidate.IsMap)
                {
                    best = candidate;
                    bestRank = candRank;
                }

                continue;
            }

            if (candRank != bestRank)
            {
                if (candRank < bestRank)
                {
                    best = candidate;
                    bestRank = candRank;
                }

                continue;
            }

            if (candidate.TitleTokenCount != best.TitleTokenCount)
            {
                if (candidate.TitleTokenCount < best.TitleTokenCount)
                {
                    best = candidate;
                }

                continue;
            }

            if (string.CompareOrdinal(candidate.Path, best.Path) < 0)
            {
                best = candidate;
            }
        }

        return best.Path;
    }

    private static int FindExactBoundaryMatch(string text, string pattern)
    {
        int startIndex = 0;
        while (startIndex <= text.Length - pattern.Length)
        {
            int found = text.IndexOf(pattern, startIndex, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                return -1;
            }

            bool leftOk = found == 0 || !char.IsLetterOrDigit(text[found - 1]);
            int after = found + pattern.Length;
            bool rightOk = after >= text.Length || !char.IsLetterOrDigit(text[after]);

            if (leftOk && rightOk)
            {
                return found;
            }

            startIndex = found + 1;
        }

        return -1;
    }

    private static List<InputTokenSpan> TokenizeWithSpans(string text)
    {
        var tokens = new List<InputTokenSpan>();
        int i = 0;

        while (i < text.Length)
        {
            while (i < text.Length && !char.IsLetterOrDigit(text[i]))
            {
                i++;
            }

            if (i >= text.Length)
            {
                break;
            }

            int start = i;
            while (i < text.Length && char.IsLetterOrDigit(text[i]))
            {
                i++;
            }

            string raw = text[start..i];
            string rawLower = raw.ToLowerInvariant().Replace('ё', 'е');
            IReadOnlyList<string> normalizedParts = RuNormalizer.TokenizeNormalized(raw);
            if (normalizedParts.Count == 1 && normalizedParts[0].Length > 0)
            {
                tokens.Add(new InputTokenSpan(start, i, rawLower, normalizedParts[0]));
            }
            else if (normalizedParts.Count == 0)
            {
                string fallback = RuNormalizer.NormalizeForSearch(raw);
                if (fallback.Length > 0)
                {
                    tokens.Add(new InputTokenSpan(start, i, rawLower, fallback));
                }
            }
            else
            {
                foreach (string part in normalizedParts)
                {
                    if (part.Length > 0)
                    {
                        tokens.Add(new InputTokenSpan(start, i, rawLower, part));
                    }
                }
            }
        }

        return tokens;
    }

    private static Dictionary<string, NoteDocument> BuildCorpusLookup(IReadOnlyList<NoteDocument> corpus)
    {
        var map = new Dictionary<string, NoteDocument>(corpus.Count, StringComparer.Ordinal);
        foreach (NoteDocument doc in corpus)
        {
            string normalizedPath = NormalizePath(doc.Path);
            map[normalizedPath] = string.Equals(doc.Path, normalizedPath, StringComparison.Ordinal)
                ? doc
                : doc with { Path = normalizedPath };
        }

        return map;
    }

    private static List<CorpusAliasEntry> BuildCorpusAliases(IReadOnlyList<NoteDocument> corpus)
    {
        var grouped = new Dictionary<(string Alias, bool IsSubAlias), Dictionary<string, AliasTargetInfo>>(AliasKeyComparer.Instance);

        foreach (NoteDocument doc in corpus)
        {
            string path = NormalizePath(doc.Path);
            bool isMap = IsMapNote(doc);
            string title = doc.Metadata.Title.Trim();
            int titleTokenCount = string.IsNullOrWhiteSpace(title)
                ? int.MaxValue
                : RuNormalizer.TokenizeNormalized(title).Count;

            var targetInfo = new AliasTargetInfo(path, isMap, titleTokenCount);

            if (!string.IsNullOrWhiteSpace(title))
            {
                AddAliasTarget(grouped, title, isSubAlias: false, targetInfo);
                foreach (string subAlias in ExtractTitleSubAliases(title, doc.Metadata.Type))
                {
                    AddAliasTarget(grouped, subAlias, isSubAlias: true, targetInfo);
                }
            }

            string stem = Path.GetFileNameWithoutExtension(path).Trim();
            if (stem.Length >= 2)
            {
                AddAliasTarget(grouped, stem, isSubAlias: false, targetInfo);
            }
        }

        return grouped
            .Select(static kvp => new CorpusAliasEntry(
                Alias: kvp.Key.Alias,
                IsSubAlias: kvp.Key.IsSubAlias,
                NormalizedTokens: RuNormalizer.TokenizeNormalized(kvp.Key.Alias),
                Targets: kvp.Value.Values.OrderBy(static t => t.Path, StringComparer.Ordinal).ToArray()))
            .OrderBy(static entry => entry.IsSubAlias)
            .ThenByDescending(static entry => entry.NormalizedTokens.Count)
            .ThenByDescending(static entry => entry.Alias.Length)
            .ThenBy(static entry => entry.Alias, StringComparer.Ordinal)
            .ToList();
    }

    private static IReadOnlyList<string> ExtractTitleSubAliases(string title, NoteType noteType)
    {
        List<string> words = SplitPreservingHyphens(title);
        if (words.Count == 0)
        {
            return Array.Empty<string>();
        }

        bool isPerson = string.Equals(noteType.ToString(), "person", StringComparison.OrdinalIgnoreCase);
        var result = new List<string>();

        for (int i = 0; i < words.Count; i++)
        {
            string word = words[i];
            if (word.Length < 3)
            {
                continue;
            }

            if (isPerson)
            {
                result.Add(word);
                continue;
            }

            if (ContainsAsciiLetter(word))
            {
                result.Add(word);
                continue;
            }

            if (i > 0 && word.Length >= 4 && char.IsUpper(word[0]))
            {
                result.Add(word);
            }
        }

        return result;
    }

    private static List<string> SplitPreservingHyphens(string text)
    {
        var words = new List<string>();
        int i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && !char.IsLetterOrDigit(text[i]))
            {
                i++;
            }

            if (i >= text.Length)
            {
                break;
            }

            int start = i;
            while (i < text.Length &&
                   (char.IsLetterOrDigit(text[i]) ||
                    (text[i] == '-' && i + 1 < text.Length && char.IsLetterOrDigit(text[i + 1]))))
            {
                i++;
            }

            string token = text[start..i].Trim('-');
            if (token.Length > 0)
            {
                words.Add(token);
            }
        }

        return words;
    }

    private static bool ContainsAsciiLetter(string token)
    {
        for (int i = 0; i < token.Length; i++)
        {
            if (char.IsAsciiLetter(token[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static void AddAliasTarget(
        Dictionary<(string Alias, bool IsSubAlias), Dictionary<string, AliasTargetInfo>> grouped,
        string alias,
        bool isSubAlias,
        AliasTargetInfo target)
    {
        var key = (alias, isSubAlias);
        if (!grouped.TryGetValue(key, out Dictionary<string, AliasTargetInfo>? targets))
        {
            targets = new Dictionary<string, AliasTargetInfo>(StringComparer.Ordinal);
            grouped[key] = targets;
        }

        targets.TryAdd(target.Path, target);
    }

    private static string BuildChunkEmbedText(
        NoteDocument doc,
        string headerBreadcrumb,
        string body,
        string variant,
        bool isFirstChunkOfNote)
        => MarkdownChunker.BuildEmbedText(
            doc.Metadata.Title,
            headerBreadcrumb,
            body,
            doc.Metadata.Tags,
            variant,
            isFirstChunkOfNote);

    private static string NormalizeVariant(string? variant)
        => string.IsNullOrWhiteSpace(variant) ? "title_header" : variant.Trim();

    private static bool IsMapNote(NoteDocument doc)
        => string.Equals(doc.Metadata.Type.ToString(), "map", StringComparison.OrdinalIgnoreCase);

    private static string ResolveChatModelName(IChatRouter? chatRouter)
    {
        if (chatRouter is null)
        {
            return "none";
        }

        try
        {
            LlmProfile? profile = chatRouter.Describe("extract");
            return profile is not null && !string.IsNullOrWhiteSpace(profile.Model)
                ? profile.Model
                : "extract";
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException)
        {
            return "extract";
        }
    }

    private static float[] NormalizeL2(float[] vector)
    {
        if (vector.Length == 0)
        {
            return Array.Empty<float>();
        }

        double sumSq = 0.0;
        for (int i = 0; i < vector.Length; i++)
        {
            sumSq += (double)vector[i] * vector[i];
        }

        if (sumSq <= 0.0)
        {
            return (float[])vector.Clone();
        }

        double norm = Math.Sqrt(sumSq);
        var result = new float[vector.Length];
        for (int i = 0; i < vector.Length; i++)
        {
            result[i] = (float)(vector[i] / norm);
        }

        return result;
    }

    private static double DotProduct(float[] a, float[] b)
    {
        double sum = 0.0;
        int len = Math.Min(a.Length, b.Length);
        for (int i = 0; i < len; i++)
        {
            sum += (double)a[i] * b[i];
        }

        return sum;
    }

    private static int EstimateTokens(string text)
        => string.IsNullOrEmpty(text) ? 0 : (text.Length + 3) / 4;

    private static string TruncateText(string text, int maxLength)
    {
        string collapsed = CollapseSpaces(text);
        if (collapsed.Length <= maxLength)
        {
            return collapsed;
        }

        return collapsed[..maxLength].TrimEnd() + "...";
    }

    internal static string BuildPseudoTitle(string inputText)
    {
        if (string.IsNullOrWhiteSpace(inputText))
        {
            return string.Empty;
        }

        string text = inputText.Trim();
        int dotIndex = text.IndexOf('.');
        if (dotIndex >= 0)
        {
            if (dotIndex == text.Length - 1 || char.IsWhiteSpace(text[dotIndex + 1]))
            {
                text = text[..dotIndex];
            }
        }

        string collapsed = CollapseSpaces(text).Trim();
        return collapsed.Length <= 80 ? collapsed : collapsed[..80].TrimEnd();
    }

    private static string CollapseSpaces(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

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

    private static string NormalizePath(string path)
    {
        string unified = path.Replace('\\', '/').Trim();
        while (unified.StartsWith("./", StringComparison.Ordinal))
        {
            unified = unified[2..];
        }

        return unified.TrimStart('/');
    }

    private static void AppendDoubleDeltaRow(
        StringBuilder sb,
        string configName,
        string metricName,
        double a,
        double b,
        string format = "0.000")
    {
        double delta = b - a;
        string sign = delta > 0.0 ? "+" : string.Empty;
        string aStr = a.ToString(format, CultureInfo.InvariantCulture);
        string bStr = b.ToString(format, CultureInfo.InvariantCulture);
        string dStr = string.Concat(sign, delta.ToString(format, CultureInfo.InvariantCulture));
        sb.AppendLine($"| {configName} | {metricName} | {aStr} | {bStr} | {dStr} |");
    }

    private static void AppendIntDeltaRow(
        StringBuilder sb,
        string configName,
        string metricName,
        int a,
        int b)
    {
        int delta = b - a;
        string sign = delta > 0 ? "+" : string.Empty;
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"| {configName} | {metricName} | {a} | {b} | {sign}{delta} |"));
    }

    private sealed class AliasKeyComparer : IEqualityComparer<(string Alias, bool IsSubAlias)>
    {
        public static AliasKeyComparer Instance { get; } = new();

        public bool Equals((string Alias, bool IsSubAlias) x, (string Alias, bool IsSubAlias) y)
            => x.IsSubAlias == y.IsSubAlias &&
               string.Equals(x.Alias, y.Alias, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Alias, bool IsSubAlias) obj)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Alias), obj.IsSubAlias);
    }

    private sealed class VariantIndexContext(string variant, string dbPath, SqliteVaultIndex index)
    {
        public string Variant { get; } = variant;
        public string DbPath { get; } = dbPath;
        public SqliteVaultIndex Index { get; } = index;
        public bool VectorsComputed { get; set; }
        public List<(string Path, float[] NormalizedVector)> ChunkVectors { get; } = [];
    }

    private sealed record StoredChunkRow(string ChunkId, string Path, string EmbedText);

    private sealed record AliasTargetInfo(string Path, bool IsMap, int TitleTokenCount);

    private sealed record CorpusAliasEntry(
        string Alias,
        bool IsSubAlias,
        IReadOnlyList<string> NormalizedTokens,
        IReadOnlyList<AliasTargetInfo> Targets);

    private sealed record InputTokenSpan(int Start, int End, string RawLower, string Normalized);
}