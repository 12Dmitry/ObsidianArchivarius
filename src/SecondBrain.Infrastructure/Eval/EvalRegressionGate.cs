using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SecondBrain.Infrastructure.Eval;

public sealed record GateResult(bool Passed, IReadOnlyList<string> Failures);

public static class EvalRegressionGate
{
    public static GateResult Evaluate(LinkEvalReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var failures = new List<string>();

        LinkEvalConfigReport? hgResult = report.Results.FirstOrDefault(r => string.Equals(r.Config.Name, "H+G", StringComparison.Ordinal));
        if (hgResult is not null)
        {
            if (hgResult.Metrics.RecallAt10 < 0.89 - 1e-5)
                failures.Add($"H+G RecallAt10 {hgResult.Metrics.RecallAt10:0.000} < 0.89 threshold");
            if (hgResult.Metrics.Mrr < 0.98 - 1e-5)
                failures.Add($"H+G Mrr {hgResult.Metrics.Mrr:0.000} < 0.98 threshold");
            if (hgResult.Metrics.UpMapAccuracy < 0.99 - 1e-5)
                failures.Add($"H+G UpMapAccuracy {hgResult.Metrics.UpMapAccuracy:0.000} < 0.99 threshold");
            if (hgResult.Metrics.MentionAccuracy < 0.84 - 1e-5)
                failures.Add($"H+G MentionAccuracy {hgResult.Metrics.MentionAccuracy:0.000} < 0.84 threshold");
            if (hgResult.Metrics.P95Ms > 300.0 + 1e-5)
                failures.Add($"H+G P95Ms {hgResult.Metrics.P95Ms:0.00} > 300ms threshold");
            if (hgResult.LinkPrecisionAt5Related < 0.30 - 1e-5)
                failures.Add($"H+G LinkPrecisionAt5Related {hgResult.LinkPrecisionAt5Related:0.000} < 0.30 threshold");
        }

        LinkEvalConfigReport? fallback = report.Results.FirstOrDefault(r => !r.Config.Llm);
        foreach (var llmReport in report.Results.Where(r => r.Config.Llm))
        {
            if (fallback is not null)
            {
                if (llmReport.Metrics.RecallAt10 < fallback.Metrics.RecallAt10 - 0.02)
                    failures.Add($"LLM config '{llmReport.Config.Name}' RecallAt10 ({llmReport.Metrics.RecallAt10:0.000}) regressed below non-LLM fallback ({fallback.Metrics.RecallAt10:0.000})");
                if (llmReport.Metrics.Mrr < fallback.Metrics.Mrr - 0.02)
                    failures.Add($"LLM config '{llmReport.Config.Name}' Mrr ({llmReport.Metrics.Mrr:0.000}) regressed below non-LLM fallback ({fallback.Metrics.Mrr:0.000})");
            }
        }

        return new GateResult(failures.Count == 0, failures);
    }

    public static GateResult EvaluateReportFile(string jsonPath)
    {
        string json = File.ReadAllText(jsonPath);
        var report = JsonSerializer.Deserialize<LinkEvalReport>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Failed to deserialize LinkEvalReport.");
        return Evaluate(report);
    }
}
