using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using SecondBrain.Core.Eval;
using SecondBrain.Core.Model;

namespace SecondBrain.Infrastructure.Eval;

public static class EvalReportWriter
{
    public static string ComputeCorpusManifestHash(IReadOnlyList<NoteDocument> corpus)
    {
        ArgumentNullException.ThrowIfNull(corpus);
        var sorted = corpus
            .OrderBy(static c => c.Path, StringComparer.Ordinal)
            .ToList();

        using var sha = SHA256.Create();
        var sb = new StringBuilder();
        foreach (var note in sorted)
        {
            sb.Append(note.Path);
            sb.Append(':');
            sb.Append(note.ContentHash);
            sb.Append('\n');
        }

        byte[] hashBytes = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    public static string GetGitCommit()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                Arguments = "rev-parse HEAD",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc is not null)
            {
                string commit = proc.StandardOutput.ReadToEnd().Trim();
                proc.WaitForExit(1000);
                if (!string.IsNullOrEmpty(commit))
                {
                    return commit;
                }
            }
        }
        catch
        {
            // Fallback if git is missing or failed
        }
        return "unknown";
    }

    public static double ComputeLinkPrecisionAt5Related(IReadOnlyList<string> proposedTop5, LinkGold gold)
    {
        if (proposedTop5.Count == 0)
        {
            return 0.0;
        }

        var goldRelated = new HashSet<string>(gold.Related, StringComparer.Ordinal);
        if (goldRelated.Count == 0)
        {
            return 0.0;
        }

        int hits = 0;
        int evaluated = Math.Min(5, proposedTop5.Count);
        for (int i = 0; i < evaluated; i++)
        {
            if (goldRelated.Contains(proposedTop5[i]))
            {
                hits++;
            }
        }

        return hits / (double)evaluated;
    }

    public static string GetEnvironmentFingerprint()
    {
        return string.Create(CultureInfo.InvariantCulture, $".NET: {Environment.Version}, OS: {RuntimeInformation.OSDescription}, CPU Cores: {Environment.ProcessorCount}, RAM: ~{GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024)}MB");
    }

    public static string GetModelFingerprint(string chatModel, string embedModel)
    {
        return $"ChatModel: {chatModel}, EmbedModel: {embedModel}";
    }
}