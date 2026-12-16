using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using SecondBrain.Core.Eval;

namespace SecondBrain.Infrastructure.Eval;

/// <summary>
/// Метрики одной абляционной конфигурации в журнале метрик: плоская копия значений
/// из <see cref="LinkEvalConfigReport"/> — без пересчёта, числа те же, что в отчёте.
/// </summary>
public sealed record MetricsConfigLine(
    string Name,
    string ChunkTextVariant,
    bool Llm,
    double RecallAt10,
    double Mrr,
    double LinkPrecisionAt5,
    double LinkPrecisionAt5Related,
    double LinkRecallAt10,
    double LinkF1,
    double HardNegativeInTop5,
    double UpMapAccuracy,
    double MentionAccuracy,
    int FalseMerges,
    int FalseSplits,
    int OutOfCandidateLinks,
    int RejectedHallucinations,
    double StabilityJaccard,
    double ArbitrationRate,
    double P95Ms,
    int PromptTokens);

/// <summary>
/// Одна строка журнала метрик (JSONL): полный снимок прогона LinkEval.
/// Время — из отчёта (TimeProvider раннера); git-коммит и манифест корпуса — поля отчёта,
/// вердикт гейта — результат <see cref="EvalRegressionGate"/>, константы порогов не дублируются.
/// </summary>
public sealed record MetricsRunRecord(
    string Schema,
    Guid RunId,
    DateTimeOffset At,
    string Mode,
    string GitCommit,
    string CorpusManifestHash,
    string Env,
    string Model,
    string Profile,
    string PromptPack,
    string PromptHash,
    string EmbedModel,
    int CaseCount,
    int CorpusCount,
    bool GatePassed,
    IReadOnlyList<string> GateFailures,
    IReadOnlyList<MetricsConfigLine> Configs,
    string ReportJsonPath,
    string ReportMarkdownPath);

/// <summary>
/// Журнал метрик: append-only JSONL-лог прогонов LinkEval + рендер строк в формате таблицы
/// RUNS.md. Запись строится из объекта <see cref="LinkEvalReport"/> — единственный источник чисел;
/// фиксация бейзлайна в RUNS.md остаётся осознанным действием человека (AGENTS.md §7).
/// </summary>
public static class MetricsRunRecorder
{
    public const string SchemaVersion = "metrics-run/1";
    public const string DefaultLogFileName = "runs.jsonl";
    public const string ModeOffline = "offline";
    public const string ModeLive = "live";
    public const string ModeLiveChunkVariants = "live-chunk-variants";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    /// <summary>
    /// Строит запись прогона из отчёта и вердикта гейта. Числа копируются из отчёта,
    /// ничего не пересчитывается и никакие пороги не дублируются.
    /// </summary>
    public static MetricsRunRecord Capture(LinkEvalReport report, Guid runId, string mode, GateResult gate)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(mode);
        ArgumentNullException.ThrowIfNull(gate);

        var configs = new List<MetricsConfigLine>(report.Results.Count);
        foreach (LinkEvalConfigReport configReport in report.Results)
        {
            configs.Add(new MetricsConfigLine(
                Name: configReport.Config.Name,
                ChunkTextVariant: configReport.Config.ChunkTextVariant,
                Llm: configReport.Config.Llm,
                RecallAt10: configReport.Metrics.RecallAt10,
                Mrr: configReport.Metrics.Mrr,
                LinkPrecisionAt5: configReport.Metrics.LinkPrecisionAt5,
                LinkPrecisionAt5Related: configReport.LinkPrecisionAt5Related,
                LinkRecallAt10: configReport.Metrics.LinkRecallAt10,
                LinkF1: configReport.Metrics.LinkF1,
                HardNegativeInTop5: configReport.Metrics.HardNegativeInTop5,
                UpMapAccuracy: configReport.Metrics.UpMapAccuracy,
                MentionAccuracy: configReport.Metrics.MentionAccuracy,
                FalseMerges: configReport.Metrics.FalseMerges,
                FalseSplits: configReport.Metrics.FalseSplits,
                OutOfCandidateLinks: configReport.Metrics.OutOfCandidateLinks,
                RejectedHallucinations: configReport.RejectedHallucinations,
                StabilityJaccard: configReport.Metrics.StabilityJaccard,
                ArbitrationRate: configReport.Metrics.ArbitrationRate,
                P95Ms: configReport.Metrics.P95Ms,
                PromptTokens: configReport.PromptTokens));
        }

        return new MetricsRunRecord(
            Schema: SchemaVersion,
            RunId: runId,
            At: report.At,
            Mode: mode,
            GitCommit: report.GitCommit,
            CorpusManifestHash: report.CorpusManifestHash,
            Env: report.Env,
            Model: report.Model,
            Profile: report.Profile,
            PromptPack: report.PromptPack,
            PromptHash: report.PromptHash,
            EmbedModel: report.EmbedModel,
            CaseCount: report.CaseCount,
            CorpusCount: report.CorpusCount,
            GatePassed: gate.Passed,
            GateFailures: gate.Failures,
            Configs: configs,
            ReportJsonPath: report.LastReportJsonPath,
            ReportMarkdownPath: report.LastReportMarkdownPath);
    }

    /// <summary>
    /// Дописывает запись одной JSON-строкой в конец журнала (паттерн JsonlWriteJournal:
    /// FileMode.Append + flush-to-disk, без File.AppendAllText).
    /// </summary>
    public static async Task AppendAsync(string logPath, MetricsRunRecord record, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logPath);
        ArgumentNullException.ThrowIfNull(record);
        ct.ThrowIfCancellationRequested();

        string fullPath = Path.GetFullPath(logPath);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string jsonLine = JsonSerializer.Serialize(record, JsonOptions) + "\n";
        byte[] bytes = Utf8NoBom.GetBytes(jsonLine);

        await using var stream = new FileStream(
            fullPath,
            FileMode.Append,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: 4096,
            useAsync: true);
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
        stream.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Читает журнал целиком; пустые строки пропускаются, битая строка — FormatException.
    /// Отсутствующий файл — пустой список.
    /// </summary>
    public static IReadOnlyList<MetricsRunRecord> ReadAll(string logPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logPath);
        if (!File.Exists(logPath))
        {
            return [];
        }

        var records = new List<MetricsRunRecord>();
        using var stream = new FileStream(
            logPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 4096,
            useAsync: false);
        using var reader = new StreamReader(stream, Utf8NoBom);

        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            MetricsRunRecord? record = JsonSerializer.Deserialize<MetricsRunRecord>(line, JsonOptions)
                ?? throw new FormatException($"Invalid metrics log line in '{logPath}'.");
            records.Add(record);
        }

        return records;
    }

    /// <summary>
    /// Последние <paramref name="count"/> записей журнала в исходном порядке (для --metrics-report).
    /// </summary>
    public static IReadOnlyList<MetricsRunRecord> TakeLast(IReadOnlyList<MetricsRunRecord> records, int count)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);

        if (records.Count == 0 || count >= records.Count)
        {
            return records;
        }

        var tail = new MetricsRunRecord[count];
        for (int i = 0; i < count; i++)
        {
            tail[i] = records[records.Count - count + i];
        }

        return tail;
    }

    /// <summary>
    /// Таблица в колонках RUNS.md (Дата/Конфиг/…/Статус), готовая к вставке человеком.
    /// Колонка «Статус» намеренно пустая — пометку «актуальный»/«история» ставит человек.
    /// </summary>
    public static string FormatRunsMarkdownTable(IReadOnlyList<MetricsRunRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);

        var sb = new StringBuilder();
        sb.Append("| Дата | Конфиг | Recall@10 | MRR | UpMap | Mention | LinkP@5 | HardNegTop5 | P95 | Коммит | Корпус | Отчёт | Статус |");
        sb.Append('\n');
        sb.Append("| :--- | :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | :--- | :--- | :--- | :--- |");
        sb.Append('\n');

        foreach (MetricsRunRecord record in records)
        {
            string date = record.At.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string report = FormatReportCell(record.ReportMarkdownPath);
            foreach (MetricsConfigLine config in record.Configs)
            {
                sb.Append(string.Create(
                    CultureInfo.InvariantCulture,
                    $"| {date} | {config.Name} | {config.RecallAt10:0.000} | {config.Mrr:0.000} | {config.UpMapAccuracy:0.000} | {config.MentionAccuracy:0.000} | {config.LinkPrecisionAt5Related:0.000} | {config.HardNegativeInTop5:0.000} | {config.P95Ms:0} мс | {ShortCommit(record.GitCommit)} | tests/gold | {report} |  |"));
                sb.Append('\n');
            }
        }

        return sb.ToString();
    }

    private static string FormatReportCell(string? reportMarkdownPath)
    {
        if (string.IsNullOrWhiteSpace(reportMarkdownPath))
        {
            return "-";
        }

        int brainIndex = reportMarkdownPath.IndexOf(".brain", StringComparison.Ordinal);
        return brainIndex >= 0
            ? reportMarkdownPath[brainIndex..]
            : Path.GetFileName(reportMarkdownPath);
    }

    private static string ShortCommit(string commit)
    {
        if (string.IsNullOrWhiteSpace(commit) || string.Equals(commit, "unknown", StringComparison.Ordinal))
        {
            return commit;
        }

        return commit.Length > 7 ? commit[..7] : commit;
    }
}
