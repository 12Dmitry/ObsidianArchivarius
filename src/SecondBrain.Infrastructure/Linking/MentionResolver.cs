using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SecondBrain.Core.Model;
using SecondBrain.Infrastructure.Indexing;

namespace SecondBrain.Infrastructure.Linking;

/// <summary>
/// Детерминированный резолвер упоминаний: отображает поверхности упоминаний во входном
/// тексте на реальные пути корпуса. Алиасы строятся по заголовкам и именам файлов,
/// падежные формы сводятся стеммером; LLM и индекс не используются.
/// </summary>
public sealed class MentionResolver
{
    private const int MaxAliasTokenCount = 3;
    private const int MinSingleTokenAliasLength = 3;

    private static readonly string[] AdjectiveEndings =
    [
        "ими", "ыми", "его", "ого", "ему", "ому", "ее", "ие", "ые", "ое",
        "ей", "ий", "ый", "ой", "ем", "им", "ым", "ом", "их", "ых",
        "ую", "юю", "ая", "яя", "ою", "ею"
    ];

    private static readonly string[] CaseEndings =
    [
        "иями", "ями", "ами", "ией", "иям", "ием", "иях",
        "ов", "ев", "ом", "ем", "ой", "ей", "ам", "ям", "ах", "ях",
        "а", "е", "и", "й", "о", "у", "ы", "ь", "ю", "я"
    ];

    private static readonly HashSet<string> BigramStopWords = new(StringComparer.Ordinal)
    {
        "и", "в", "во", "на", "с", "со", "по", "к", "ко", "о", "об", "от", "до",
        "для", "из", "за", "при", "без", "через", "а", "но", "или", "не", "как",
        "что", "это", "его", "ее", "их"
    };

    private readonly AliasIndex? _prebuiltIndex;

    /// <summary>Создаёт резолвер, который строит индекс алиасов при каждом вызове.</summary>
    public MentionResolver()
    {
    }

    /// <summary>Создаёт резолвер с заранее построенным индексом алиасов корпуса.</summary>
    public MentionResolver(IReadOnlyDictionary<string, NoteDocument> corpusByPath)
    {
        ArgumentNullException.ThrowIfNull(corpusByPath);
        _prebuiltIndex = BuildIndex(corpusByPath);
    }

    /// <summary>
    /// Возвращает отображение «поверхность упоминания → путь заметки корпуса». Резолвятся
    /// только пути, присутствующие в <paramref name="corpusByPath"/>.
    /// </summary>
    public IReadOnlyDictionary<string, string> Resolve(
        string inputText,
        IReadOnlyList<string> retrievedTop10,
        IReadOnlyDictionary<string, NoteDocument> corpusByPath)
    {
        ArgumentNullException.ThrowIfNull(retrievedTop10);
        ArgumentNullException.ThrowIfNull(corpusByPath);

        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(inputText))
        {
            return resolved;
        }

        AliasIndex index = _prebuiltIndex ?? BuildIndex(corpusByPath);
        if (index.Entries.Count == 0)
        {
            return resolved;
        }

        var topRank = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < retrievedTop10.Count; i++)
        {
            topRank.TryAdd(retrievedTop10[i], i);
        }

        List<InputToken> inputTokens = TokenizeWithSpans(inputText);
        if (inputTokens.Count == 0)
        {
            return resolved;
        }

        List<MentionCandidate> candidates = CollectCandidates(inputText, inputTokens, index, topRank);
        if (candidates.Count == 0)
        {
            return resolved;
        }

        candidates.Sort(static (a, b) =>
        {
            int result = b.Entry.TokenCount.CompareTo(a.Entry.TokenCount);
            if (result != 0)
            {
                return result;
            }

            result = (a.Entry.IsSubAlias ? 1 : 0).CompareTo(b.Entry.IsSubAlias ? 1 : 0);
            if (result != 0)
            {
                return result;
            }

            result = b.Entry.Alias.Length.CompareTo(a.Entry.Alias.Length);
            if (result != 0)
            {
                return result;
            }

            result = string.CompareOrdinal(a.Entry.Alias, b.Entry.Alias);
            return result != 0 ? result : a.StartToken.CompareTo(b.StartToken);
        });

        var accepted = new List<MentionCandidate>();
        var suppressed = new List<MentionCandidate>();
        var acceptedSpans = new List<(int Start, int End)>();

        foreach (MentionCandidate candidate in candidates)
        {
            bool overlaps = false;
            foreach (var (start, end) in acceptedSpans)
            {
                if (candidate.StartToken <= end && start <= candidate.EndToken)
                {
                    overlaps = true;
                    break;
                }
            }

            if (overlaps)
            {
                suppressed.Add(candidate);
                continue;
            }

            acceptedSpans.Add((candidate.StartToken, candidate.EndToken));
            accepted.Add(candidate);
        }

        foreach (MentionCandidate candidate in accepted)
        {
            PublishAccepted(candidate, inputText, resolved);
        }

        // Перекрытые части не резолвятся отдельно: для них публикуется только каноническая
        // форма алиаса и только если она ведёт в ту же заметку, что и победившая фраза.
        foreach (MentionCandidate candidate in suppressed)
        {
            string containerTarget = string.Empty;
            foreach (MentionCandidate winner in accepted)
            {
                if (candidate.StartToken >= winner.StartToken &&
                    candidate.EndToken <= winner.EndToken &&
                    string.Equals(candidate.TargetPath, winner.TargetPath, StringComparison.Ordinal))
                {
                    containerTarget = winner.TargetPath;
                    break;
                }
            }

            if (containerTarget.Length > 0)
            {
                resolved.TryAdd(candidate.Entry.Alias, containerTarget);
            }
        }

        return resolved;
    }

    private static void PublishAccepted(
        MentionCandidate candidate,
        string inputText,
        Dictionary<string, string> resolved)
    {
        string surface = inputText[candidate.StartChar..candidate.EndChar];
        resolved.TryAdd(surface, candidate.TargetPath);
        resolved.TryAdd(candidate.Entry.Alias, candidate.TargetPath);

        if (candidate.Entry.IsSubAlias)
        {
            return;
        }

        foreach (AliasTargetInfo target in candidate.Entry.Targets)
        {
            if (!string.Equals(target.Path, candidate.TargetPath, StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(target.Title))
            {
                resolved.TryAdd(target.Title, candidate.TargetPath);
            }

            break;
        }
    }

    private static List<MentionCandidate> CollectCandidates(
        string inputText,
        List<InputToken> tokens,
        AliasIndex index,
        IReadOnlyDictionary<string, int> topRank)
    {
        var candidates = new List<MentionCandidate>();
        var seen = new HashSet<(int StartToken, int EndToken, string Alias, string Path, bool IsSubAlias)>();

        void AddCandidate(int startToken, int endToken, AliasEntry entry)
        {
            if (!TryChooseTarget(entry, topRank, out string path))
            {
                return;
            }

            var key = (startToken, endToken, entry.Alias, path, entry.IsSubAlias);
            if (!seen.Add(key))
            {
                return;
            }

            candidates.Add(new MentionCandidate(
                StartToken: startToken,
                EndToken: endToken,
                StartChar: tokens[startToken].Start,
                EndChar: tokens[endToken].End,
                Entry: entry,
                TargetPath: path));
        }

        // Точные совпадения поверхностей (латиница, термины, полные заголовки).
        foreach (AliasEntry entry in index.Entries)
        {
            if (entry.Alias.Length < 2)
            {
                continue;
            }

            int matchIndex = FindExactBoundaryMatch(inputText, entry.Alias);
            if (matchIndex < 0)
            {
                continue;
            }

            int matchEnd = matchIndex + entry.Alias.Length;
            int firstToken = -1;
            int lastToken = -1;
            for (int t = 0; t < tokens.Count; t++)
            {
                if (tokens[t].Start >= matchIndex && tokens[t].End <= matchEnd)
                {
                    if (firstToken < 0)
                    {
                        firstToken = t;
                    }

                    lastToken = t;
                }
            }

            if (firstToken >= 0)
            {
                AddCandidate(firstToken, lastToken, entry);
            }
        }

        // Совпадение n-грамм (1..3 токена) по основам: закрывает русские падежные формы.
        for (int i = 0; i < tokens.Count; i++)
        {
            int maxCount = Math.Min(MaxAliasTokenCount, tokens.Count - i);
            for (int count = 1; count <= maxCount; count++)
            {
                if (!index.Buckets.TryGetValue(count, out List<AliasEntry>? bucket))
                {
                    continue;
                }

                foreach (AliasEntry entry in bucket)
                {
                    if (count == 1 && entry.Tokens[0].Text.Length < MinSingleTokenAliasLength)
                    {
                        continue;
                    }

                    if (!MatchesStems(tokens, i, entry))
                    {
                        continue;
                    }

                    AddCandidate(i, i + count - 1, entry);
                }
            }
        }

        return candidates;
    }

    private static bool MatchesStems(List<InputToken> tokens, int start, AliasEntry entry)
    {
        IReadOnlyList<AliasToken> aliasTokens = entry.Tokens;
        for (int j = 0; j < aliasTokens.Count; j++)
        {
            InputToken inputToken = tokens[start + j];
            AliasToken aliasToken = aliasTokens[j];
            bool matches = string.Equals(inputToken.Stem, aliasToken.Stem, StringComparison.Ordinal) ||
                           string.Equals(inputToken.CaseBase, aliasToken.CaseBase, StringComparison.Ordinal);
            if (!matches)
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryChooseTarget(
        AliasEntry entry,
        IReadOnlyDictionary<string, int> topRank,
        out string path)
    {
        if (entry.Targets.Count == 1)
        {
            path = entry.Targets[0].Path;
            return true;
        }

        AliasTargetInfo? best = null;
        int bestRank = int.MaxValue;
        foreach (AliasTargetInfo target in entry.Targets)
        {
            if (!topRank.TryGetValue(target.Path, out int rank) || rank >= bestRank)
            {
                continue;
            }

            best = target;
            bestRank = rank;
        }

        if (best is not null)
        {
            path = best.Path;
            return true;
        }

        // Ни одна цель не попала в топ выдачи: предпочитаем не-карту для под-алиаса.
        if (entry.IsSubAlias)
        {
            AliasTargetInfo[] nonMap = entry.Targets.Where(static t => !t.IsMap).ToArray();
            AliasTargetInfo[] narrowed = nonMap.Length > 0 ? nonMap : entry.Targets.ToArray();
            if (narrowed.Length == 1)
            {
                path = narrowed[0].Path;
                return true;
            }
        }

        AliasTargetInfo? shortest = null;
        bool shortestTie = false;
        foreach (AliasTargetInfo target in entry.Targets)
        {
            if (shortest is null || target.TitleTokenCount < shortest.TitleTokenCount)
            {
                shortest = target;
                shortestTie = false;
            }
            else if (target.TitleTokenCount == shortest.TitleTokenCount)
            {
                shortestTie = true;
            }
        }

        if (shortest is not null && !shortestTie)
        {
            path = shortest.Path;
            return true;
        }

        // Победителя нет: не угадываем.
        path = string.Empty;
        return false;
    }

    private static AliasIndex BuildIndex(IReadOnlyDictionary<string, NoteDocument> corpusByPath)
    {
        var grouped = new Dictionary<(string Alias, bool IsSubAlias), Dictionary<string, AliasTargetInfo>>(
            AliasKeyComparer.Instance);

        foreach (KeyValuePair<string, NoteDocument> pair in corpusByPath)
        {
            string path = pair.Key;
            NoteDocument doc = pair.Value;
            bool isMap = doc.Metadata.Type == NoteType.Map;
            string title = doc.Metadata.Title.Trim();
            int titleTokenCount = title.Length == 0 ? int.MaxValue : TokenizeSurface(title).Count;
            var target = new AliasTargetInfo(path, isMap, titleTokenCount, title);

            if (title.Length > 0)
            {
                AddAliasTarget(grouped, title, isSubAlias: false, target);
                foreach (string subAlias in ExtractTitleSubAliases(title, doc.Metadata.Type))
                {
                    AddAliasTarget(grouped, subAlias, isSubAlias: true, target);
                }

                foreach (string bigram in ExtractTitleBigrams(title))
                {
                    AddAliasTarget(grouped, bigram, isSubAlias: false, target);
                }
            }

            string fileStem = Path.GetFileNameWithoutExtension(path).Trim();
            if (fileStem.Length >= 2)
            {
                AddAliasTarget(grouped, fileStem, isSubAlias: false, target);
            }
        }

        var entries = new List<AliasEntry>(grouped.Count);
        foreach (KeyValuePair<(string Alias, bool IsSubAlias), Dictionary<string, AliasTargetInfo>> pair in grouped)
        {
            entries.Add(new AliasEntry(
                Alias: pair.Key.Alias,
                IsSubAlias: pair.Key.IsSubAlias,
                Tokens: TokenizeSurface(pair.Key.Alias),
                Targets: pair.Value.Values.OrderBy(static t => t.Path, StringComparer.Ordinal).ToArray()));
        }

        entries.Sort(static (a, b) =>
        {
            int result = (a.IsSubAlias ? 1 : 0).CompareTo(b.IsSubAlias ? 1 : 0);
            if (result != 0)
            {
                return result;
            }

            result = b.TokenCount.CompareTo(a.TokenCount);
            if (result != 0)
            {
                return result;
            }

            result = b.Alias.Length.CompareTo(a.Alias.Length);
            return result != 0 ? result : string.CompareOrdinal(a.Alias, b.Alias);
        });

        return new AliasIndex(entries);
    }

    private static IReadOnlyList<string> ExtractTitleSubAliases(string title, NoteType noteType)
    {
        List<string> words = SplitPreservingHyphens(title);
        if (words.Count == 0)
        {
            return [];
        }

        bool isPerson = noteType == NoteType.Person;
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

    /// <summary>
    /// Биграммы «прилагательное + существительное» из заголовка: они дискриминируют
    /// заметки с общим именем («ранний Витгенштейн» против «поздний Витгенштейн»).
    /// </summary>
    private static IReadOnlyList<string> ExtractTitleBigrams(string title)
    {
        List<string> words = SplitPreservingHyphens(title);
        var result = new List<string>();
        for (int i = 0; i + 1 < words.Count; i++)
        {
            string first = words[i];
            string second = words[i + 1];
            if (!IsCyrillicAdjective(first) || !IsCyrillicNoun(second))
            {
                continue;
            }

            result.Add(string.Concat(first, " ", second));
        }

        return result;
    }

    private static bool IsCyrillicAdjective(string word)
    {
        if (word.Length < 4)
        {
            return false;
        }

        string lower = word.ToLowerInvariant().Replace('ё', 'е');
        if (!IsCyrillicWord(lower))
        {
            return false;
        }

        foreach (string ending in AdjectiveEndings)
        {
            if (lower.EndsWith(ending, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCyrillicNoun(string word)
    {
        if (word.Length < 3)
        {
            return false;
        }

        string lower = word.ToLowerInvariant().Replace('ё', 'е');
        return IsCyrillicWord(lower) &&
               !BigramStopWords.Contains(lower) &&
               !IsCyrillicAdjective(lower);
    }

    private static bool IsCyrillicWord(string lower)
    {
        bool hasCyrillic = false;
        foreach (char c in lower)
        {
            if (c is >= 'а' and <= 'я')
            {
                hasCyrillic = true;
                continue;
            }

            if (c != '-')
            {
                return false;
            }
        }

        return hasCyrillic;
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

    private static IReadOnlyList<AliasToken> TokenizeSurface(string text)
    {
        var tokens = new List<AliasToken>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return tokens;
        }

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
            string lower = raw.ToLowerInvariant().Replace('ё', 'е');
            tokens.Add(new AliasToken(raw, RuStemmer.Stem(lower), ComputeCaseBase(lower)));
        }

        return tokens;
    }

    private static List<InputToken> TokenizeWithSpans(string text)
    {
        var tokens = new List<InputToken>();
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
            string lower = raw.ToLowerInvariant().Replace('ё', 'е');
            tokens.Add(new InputToken(start, i, RuStemmer.Stem(lower), ComputeCaseBase(lower)));
        }

        return tokens;
    }

    /// <summary>
    /// Ручная основа по падежному окончанию. Дополняет <see cref="RuStemmer"/> для коротких
    /// имён собственных: стеммер усекает «Иван» до «ива» и откатывает «Анна» к целому слову.
    /// Основа короче 3 символов не строится.
    /// </summary>
    private static string ComputeCaseBase(string lower)
    {
        foreach (string ending in CaseEndings)
        {
            if (!lower.EndsWith(ending, StringComparison.Ordinal))
            {
                continue;
            }

            string stemBase = lower[..^ending.Length];
            if (stemBase.Length >= 3)
            {
                return stemBase;
            }
        }

        return lower;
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

    private sealed class AliasIndex
    {
        public AliasIndex(IReadOnlyList<AliasEntry> entries)
        {
            Entries = entries;

            var buckets = new Dictionary<int, List<AliasEntry>>();
            foreach (AliasEntry entry in entries)
            {
                if (entry.TokenCount > MaxAliasTokenCount)
                {
                    continue;
                }

                if (!buckets.TryGetValue(entry.TokenCount, out List<AliasEntry>? bucket))
                {
                    bucket = new List<AliasEntry>();
                    buckets[entry.TokenCount] = bucket;
                }

                bucket.Add(entry);
            }

            Buckets = buckets;
        }

        public IReadOnlyList<AliasEntry> Entries { get; }

        public IReadOnlyDictionary<int, List<AliasEntry>> Buckets { get; }
    }

    private sealed record AliasEntry(
        string Alias,
        bool IsSubAlias,
        IReadOnlyList<AliasToken> Tokens,
        IReadOnlyList<AliasTargetInfo> Targets)
    {
        public int TokenCount => Tokens.Count;
    }

    private sealed record AliasToken(string Text, string Stem, string CaseBase);

    private sealed record AliasTargetInfo(string Path, bool IsMap, int TitleTokenCount, string Title);

    private sealed record InputToken(int Start, int End, string Stem, string CaseBase);

    private sealed record MentionCandidate(
        int StartToken,
        int EndToken,
        int StartChar,
        int EndChar,
        AliasEntry Entry,
        string TargetPath);

    private sealed class AliasKeyComparer : IEqualityComparer<(string Alias, bool IsSubAlias)>
    {
        public static AliasKeyComparer Instance { get; } = new();

        public bool Equals((string Alias, bool IsSubAlias) x, (string Alias, bool IsSubAlias) y)
            => x.IsSubAlias == y.IsSubAlias &&
               string.Equals(x.Alias, y.Alias, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Alias, bool IsSubAlias) obj)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Alias), obj.IsSubAlias);
    }
}
