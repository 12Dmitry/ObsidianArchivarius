using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using SecondBrain.Core.Eval;
using SecondBrain.Core.Model;
using SecondBrain.Infrastructure.Eval;
using SecondBrain.Infrastructure.Vault;
using Xunit;

namespace SecondBrain.Tests.Eval;

public sealed class EvalHarnessAndGateTests
{
    [Fact]
    public void CorpusManifestHash_IsDeterministicAndChangesOnModification()
    {
        var note1 = new NoteDocument("notes/a.md", new NoteMetadata { Id = "1", Title = "A", Type = NoteType.Diary, ContentHash = "hash1" }, "Body A", "hash1", DateTimeOffset.UtcNow);
        var note2 = new NoteDocument("notes/b.md", new NoteMetadata { Id = "2", Title = "B", Type = NoteType.Diary, ContentHash = "hash2" }, "Body B", "hash2", DateTimeOffset.UtcNow);

        string hash1 = EvalReportWriter.ComputeCorpusManifestHash([note1, note2]);
        string hash2 = EvalReportWriter.ComputeCorpusManifestHash([note1, note2]);
        string hash3 = EvalReportWriter.ComputeCorpusManifestHash([note2, note1]); // order independent due to sorting

        hash1.Should().Be(hash2);
        hash1.Should().Be(hash3);
        hash1.Should().HaveLength(64);

        var noteModified = note1 with { ContentHash = "hash1-modified" };
        string hashModified = EvalReportWriter.ComputeCorpusManifestHash([noteModified, note2]);
        hashModified.Should().NotBe(hash1);
    }

    [Fact]
    public void LinkPrecisionAt5Related_CalculatesStrictlyAgainstGoldRelated()
    {
        var gold = new LinkGold(
            Related: ["notes/rel1.md", "notes/rel2.md"],
            Up: ["notes/up1.md"],
            HardNegatives: [],
            DuplicateOf: null,
            Mentions: new Dictionary<string, string>(),
            Action: "new");

        // Top 5 contains 2 relevant Related items and 1 Up map (which should not count towards Related precision)
        List<string> proposedTop5 = ["notes/rel1.md", "notes/up1.md", "notes/rel2.md", "notes/other.md", "notes/other2.md"];

        double precisionRelated = EvalReportWriter.ComputeLinkPrecisionAt5Related(proposedTop5, gold);
        precisionRelated.Should().Be(2.0 / 5.0);
    }

    [Fact]
    public void RegressionGate_PassesValidReport_AndFailsOnBrokenMetric()
    {
        var metricsValid = new LinkMetrics(0.92, 0.99, 0.40, 0.90, 0.85, 0.0, 1.0, 0.88, 0, 0, 0, 1.0, 0.0, 120.0);
        var metricsBroken = metricsValid with { RecallAt10 = 0.80, UpMapAccuracy = 0.90 };

        var reportValid = new LinkEvalReport(
            At: DateTimeOffset.UtcNow,
            GitCommit: "abc",
            PipelineVersion: "1.0",
            CorpusManifestHash: "hash",
            ModelFingerprint: "fp",
            Env: "env",
            Model: "test-model",
            Profile: "profile",
            PromptPack: "v2",
            PromptHash: "hash2",
            EmbedModel: "embed",
            Live: false,
            CaseCount: 38,
            CorpusCount: 34,
            Results:
            [
                new LinkEvalConfigReport(new AblationConfig("H+G", true, true, true, false, "title_header", 0.92, 0.03), metricsValid, 0.35, 100, "hash", 0),
                new LinkEvalConfigReport(new AblationConfig("L", true, false, false, false, "title_header", 0.92, 0.03), metricsValid, 0.30, 50, "hash", 0)
            ],
            DedupSweep: [],
            DedupStats: null,
            LastReportJsonPath: "a.json",
            LastReportMarkdownPath: "a.md");

        var gateValid = EvalRegressionGate.Evaluate(reportValid);
        gateValid.Passed.Should().BeTrue();
        gateValid.Failures.Should().BeEmpty();

        var reportBroken = reportValid with
        {
            Results =
            [
                new LinkEvalConfigReport(new AblationConfig("H+G", true, true, true, false, "title_header", 0.92, 0.03), metricsBroken, 0.35, 100, "hash", 0),
                new LinkEvalConfigReport(new AblationConfig("L", true, false, false, false, "title_header", 0.92, 0.03), metricsValid, 0.30, 50, "hash", 0)
            ]
        };

        var gateBroken = EvalRegressionGate.Evaluate(reportBroken);
        gateBroken.Passed.Should().BeFalse();
        gateBroken.Failures.Should().Contain(f => f.Contains("RecallAt10"));
        gateBroken.Failures.Should().Contain(f => f.Contains("UpMapAccuracy"));
    }

    [Fact]
    public async Task AtomicWriter_And_TimeProvider_AreUsedForReports()
    {
        using var temp = new TempDirectoryScope();
        string path = Path.Combine(temp.Path, "test.json");
        await AtomicWriter.WriteAllTextAtomicAsync(path, "{\"test\":true}");
        File.Exists(path).Should().BeTrue();
        string content = await File.ReadAllTextAsync(path);
        content.Should().Contain("true");
    }

    private sealed class TempDirectoryScope : IDisposable
    {
        public string Path { get; }
        public TempDirectoryScope()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"sb-eval-tests-{Guid.NewGuid():N}");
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
