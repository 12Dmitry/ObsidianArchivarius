using System.Text.Json;
using System.Text.Json.Serialization;
using SecondBrain.Infrastructure.Vault;

// AtomicWriter

namespace SecondBrain.Infrastructure.Linking;

/// <summary>Строка датасета пар для оффлайн-калибровки.</summary>
public sealed record DedupPairRecord(
    [property: JsonPropertyName("caseId")] string CaseId,
    [property: JsonPropertyName("target")] string? Target,
    [property: JsonPropertyName("cosine")] double Cosine,
    [property: JsonPropertyName("rrfRank")] int RrfRank,
    [property: JsonPropertyName("marginTop1Top2")] double MarginTop1Top2,
    [property: JsonPropertyName("titleOverlap")] double TitleOverlap,
    [property: JsonPropertyName("sameFolderCategory")] bool SameFolderCategory,
    [property: JsonPropertyName("goldAction")] string GoldAction,
    [property: JsonPropertyName("configName")] string ConfigName);

/// <summary>Выгрузка/чтение датасета пар через AtomicWriter.</summary>
public static class DedupPairDataset
{
    // Выносим дамп в корень .brain/, чтобы тесты в .brain/eval/ видели только отчёты (*.json)
    public const string DefaultRelativePath = ".brain/dedup_pairs.json";

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public static string Serialize(IReadOnlyList<DedupPairRecord> records)
        => JsonSerializer.Serialize(records, Options);

    public static IReadOnlyList<DedupPairRecord> Deserialize(string json)
        => JsonSerializer.Deserialize<List<DedupPairRecord>>(json, Options) ?? [];

    public static DedupPairRecord FromDecision(DedupCascadeInput input, DedupCascadeDecision decision, string configName = "default")
    {
        var f = decision.Features;
        return new DedupPairRecord(
            CaseId: input.CaseId,
            Target: decision.TargetPath ?? input.GoldTarget ?? input.Candidates.FirstOrDefault()?.Path,
            Cosine: f.Cosine,
            RrfRank: f.RrfRank,
            MarginTop1Top2: f.MarginTop1Top2,
            TitleOverlap: f.TitleOverlap,
            SameFolderCategory: f.SameFolderCategory,
            GoldAction: input.GoldAction ?? decision.Action,
            ConfigName: configName);
    }

    public static async Task WriteAsync(string path, IReadOnlyList<DedupPairRecord> records)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(records);

        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        // ⚠️ единственная точка, зависящая от API AtomicWriter.
        // Если в проекте сигнатура иная (async / instance) — поправьте здесь.
        await AtomicWriter.WriteAllTextAtomicAsync(path, Serialize(records));
    }
}