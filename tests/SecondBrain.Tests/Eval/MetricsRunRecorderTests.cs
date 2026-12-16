using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using SecondBrain.Core.Eval;
using SecondBrain.Infrastructure.Eval;
using Xunit;

namespace SecondBrain.Tests.Eval;

public sealed class MetricsRunRecorderTests
{
    private static readonly DateTimeOffset SampleAt = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Capture_MapsAllFieldsFromReport()
    {
        LinkEvalReport report = BuildSampleReport();
        GateResult gate = EvalRegressionGate.Evaluate(report);
        gate.Passed.Should().BeTrue();

        var runId = Guid.NewGuid();
        MetricsRunRecord record = MetricsRunRecorder.Capture(report, runId, MetricsRunRecorder.ModeOffline, gate);

        record.Schema.Should().Be("metrics-run/1");
        record.RunId.Should().Be(runId);
        record.At.Should().Be(SampleAt);
        record.Mode.Should().Be("offline");
        record.GitCommit.Should().Be("abcdef1234567890");
        record.CorpusManifestHash.Should().Be("manifest-hash");
        record.Profile.Should().Be("extract");
        record.PromptPack.Should().Be("link-eval-v2");
        record.EmbedModel.Should().Be("none");
        record.CaseCount.Should().Be(38);
        record.CorpusCount.Should().Be(34);
        record.GatePassed.Should().BeTrue();
        record.GateFailures.Should().BeEmpty();
        record.ReportJsonPath.Should().Be("a.json");
        record.ReportMarkdownPath.Should().Be("a.md");
        record.Configs.Should().HaveCount(2);

        MetricsConfigLine hg = record.Configs[0];
        hg.Name.Should().Be("H+G");
        hg.ChunkTextVariant.Should().Be("title_header");
        hg.Llm.Should().BeFalse();
        hg.RecallAt10.Should().Be(report.Results[0].Metrics.RecallAt10);
        hg.LinkPrecisionAt5Related.Should().Be(report.Results[0].LinkPrecisionAt5Related);
        hg.RejectedHallucinations.Should().Be(report.Results[0].RejectedHallucinations);
        hg.ArbitrationRate.Should().Be(report.Results[0].Metrics.ArbitrationRate);
        hg.P95Ms.Should().Be(report.Results[0].Metrics.P95Ms);
        hg.PromptTokens.Should().Be(report.Results[0].PromptTokens);
    }

    [Fact]
    public void Capture_RecordsGateFailures()
    {
        LinkEvalReport report = BuildSampleReport();
        LinkEvalConfigReport broken = report.Results[0] with
        {
            Metrics = report.Results[0].Metrics with { RecallAt10 = 0.80, UpMapAccuracy = 0.90 }
        };
        report = report with { Results = [broken, report.Results[1]] };

        GateResult gate = EvalRegressionGate.Evaluate(report);
        gate.Passed.Should().BeFalse();

        MetricsRunRecord record = MetricsRunRecorder.Capture(report, Guid.NewGuid(), MetricsRunRecorder.ModeLive, gate);
        record.GatePassed.Should().BeFalse();
        record.GateFailures.Should().ContainSingle(f => f.Contains("RecallAt10", StringComparison.Ordinal));
        record.GateFailures.Should().ContainSingle(f => f.Contains("UpMapAccuracy", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AppendAsync_Then_ReadAll_RoundTripsRecords()
    {
        using var temp = new TempDirectoryScope();
        string logPath = Path.Combine(temp.Path, "metrics", "runs.jsonl");

        LinkEvalReport report = BuildSampleReport();
        GateResult gate = EvalRegressionGate.Evaluate(report);
        MetricsRunRecord first = MetricsRunRecorder.Capture(report, Guid.NewGuid(), MetricsRunRecorder.ModeOffline, gate);
        MetricsRunRecord second = MetricsRunRecorder.Capture(
            report with { CaseCount = 37 },
            Guid.NewGuid(),
            MetricsRunRecorder.ModeLive,
            gate);

        await MetricsRunRecorder.AppendAsync(logPath, first, CancellationToken.None);
        await MetricsRunRecorder.AppendAsync(logPath, second, CancellationToken.None);

        File.Exists(logPath).Should().BeTrue();
        IReadOnlyList<MetricsRunRecord> records = MetricsRunRecorder.ReadAll(logPath);
        records.Should().HaveCount(2);

        records[0].RunId.Should().Be(first.RunId);
        records[0].Mode.Should().Be("offline");
        records[0].CaseCount.Should().Be(38);
        records[0].Configs.Should().HaveCount(2);
        records[0].Configs[0].Name.Should().Be("H+G");
        records[0].Configs[0].RecallAt10.Should().Be(0.92);
        records[0].Configs[1].Name.Should().Be("L");

        records[1].RunId.Should().Be(second.RunId);
        records[1].Mode.Should().Be("live");
        records[1].CaseCount.Should().Be(37);
        records[1].At.Should().Be(SampleAt);
    }

    [Fact]
    public void ReadAll_MissingFile_ReturnsEmpty()
    {
        using var temp = new TempDirectoryScope();
        string logPath = Path.Combine(temp.Path, "absent.jsonl");

        MetricsRunRecorder.ReadAll(logPath).Should().BeEmpty();
    }

    [Fact]
    public async Task TakeLast_ReturnsTailInOrder()
    {
        using var temp = new TempDirectoryScope();
        string logPath = Path.Combine(temp.Path, "runs.jsonl");

        LinkEvalReport report = BuildSampleReport();
        GateResult gate = EvalRegressionGate.Evaluate(report);
        string[] modes = [MetricsRunRecorder.ModeOffline, MetricsRunRecorder.ModeLive, MetricsRunRecorder.ModeLiveChunkVariants];
        foreach (string mode in modes)
        {
            MetricsRunRecord record = MetricsRunRecorder.Capture(report, Guid.NewGuid(), mode, gate);
            await MetricsRunRecorder.AppendAsync(logPath, record, CancellationToken.None);
        }

        IReadOnlyList<MetricsRunRecord> tail = MetricsRunRecorder.TakeLast(MetricsRunRecorder.ReadAll(logPath), 2);
        tail.Should().HaveCount(2);
        tail[0].Mode.Should().Be(MetricsRunRecorder.ModeLive);
        tail[1].Mode.Should().Be(MetricsRunRecorder.ModeLiveChunkVariants);

        IReadOnlyList<MetricsRunRecord> all = MetricsRunRecorder.TakeLast(MetricsRunRecorder.ReadAll(logPath), 10);
        all.Should().HaveCount(3);
    }

    [Fact]
    public void FormatRunsMarkdownTable_RendersRunsMdColumns()
    {
        LinkEvalReport report = BuildSampleReport();
        GateResult gate = EvalRegressionGate.Evaluate(report);
        MetricsRunRecord record = MetricsRunRecorder.Capture(report, Guid.NewGuid(), MetricsRunRecorder.ModeOffline, gate);

        string markdown = MetricsRunRecorder.FormatRunsMarkdownTable([record]);

        markdown.Should().Contain(
            "| Дата | Конфиг | Recall@10 | MRR | UpMap | Mention | LinkP@5 | HardNegTop5 | P95 | Коммит | Корпус | Отчёт | Статус |");
        markdown.Should().Contain(
            "| 2026-12-17 | H+G | 0.920 | 0.990 | 1.000 | 0.880 | 0.350 | 0.000 | 120 мс | abcdef1 | tests/gold | a.md |  |");
        markdown.Should().Contain(
            "| 2026-12-17 | L | 0.920 | 0.990 | 1.000 | 0.880 | 0.300 | 0.000 | 120 мс | abcdef1 | tests/gold | a.md |  |");
    }

    private static LinkEvalReport BuildSampleReport()
    {
        LinkMetrics metrics = new(0.92, 0.99, 0.40, 0.90, 0.85, 0.0, 1.0, 0.88, 0, 0, 0, 1.0, 0.0, 120.0);

        return new LinkEvalReport(
            At: SampleAt,
            GitCommit: "abcdef1234567890",
            PipelineVersion: "1.0",
            CorpusManifestHash: "manifest-hash",
            ModelFingerprint: "fp",
            Env: "env",
            Model: "test-model",
            Profile: "extract",
            PromptPack: "link-eval-v2",
            PromptHash: "phash",
            EmbedModel: "none",
            Live: false,
            CaseCount: 38,
            CorpusCount: 34,
            Results:
            [
                new LinkEvalConfigReport(new AblationConfig("H+G", true, true, true, false, "title_header", 0.92, 0.03), metrics, 0.35, 100, "phash", 2),
                new LinkEvalConfigReport(new AblationConfig("L", true, false, false, false, "title_header", 0.92, 0.03), metrics, 0.30, 50, "phash", 0)
            ],
            DedupSweep: [],
            DedupStats: null,
            LastReportJsonPath: "a.json",
            LastReportMarkdownPath: "a.md");
    }

    private sealed class TempDirectoryScope : IDisposable
    {
        public string Path { get; }

        public TempDirectoryScope()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"sb-metrics-tests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                try { Directory.Delete(Path, recursive: true); } catch { }
            }
        }
    }
}
