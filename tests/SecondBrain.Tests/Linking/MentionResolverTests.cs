using System;
using System.Collections.Generic;
using FluentAssertions;
using SecondBrain.Core.Model;
using SecondBrain.Infrastructure.Linking;
using Xunit;

namespace SecondBrain.Tests.Linking;

public sealed class MentionResolverTests
{
    private const string AnnaSokolovaPath = "50_People/anna-sokolova.md";
    private const string AnnaKuznetsovaPath = "50_People/anna-kuznetsova.md";
    private const string IvanPetrovPath = "50_People/ivan-petrov.md";
    private const string WittEarlyPath = "30_Resources/vitgenshteyn-ranniy.md";
    private const string WittLatePath = "30_Resources/vitgenshteyn-pozdniy.md";
    private const string BgePath = "80_Decisions/vybor-bge-m3.md";
    private const string QdrantPath = "80_Decisions/otkaz-ot-qdrant.md";
    private const string NdcgPath = "30_Resources/rag-evaluation-ndcg-recall.md";
    private const string MarkdownPath = "40_Insights/chunking-po-zagolovkam-markdown.md";
    private const string EnginePath = "10_Projects/second-brain-engine.md";
    private const string EngineMapPath = "90_Meta/Maps/arkhitektura-secondbrain.md";
    private const string WalSqlitePath = "40_Insights/sqlite-wal-lokalnyy-poisk.md";
    private const string KeshSqlitePath = "40_Insights/kesh-embeddingov-v-sqlite.md";

    private static readonly DateTimeOffset FixedNow = new(2026, 11, 27, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Resolve_RussianCaseParadigmOfFullName_MapsEveryFormToSinglePath_AndSuppressesParts()
    {
        Dictionary<string, NoteDocument> corpus = BuildCorpus();
        IReadOnlyList<string> retrieved = BuildTop10();

        string[] forms =
        [
            "Анна Соколова",
            "Анны Соколовой",
            "Анне Соколовой",
            "Анну Соколову",
            "Анной Соколовой"
        ];

        var resolver = new MentionResolver(corpus);

        foreach (string form in forms)
        {
            string input = $"Встретились с {form} и обсудили метрику nDCG.";

            IReadOnlyDictionary<string, string> resolved = resolver.Resolve(input, retrieved, corpus);

            resolved.Should().ContainKey(form);
            resolved[form].Should().Be(AnnaSokolovaPath);
            resolved.Keys.Should().NotContain("Анной");
            resolved.Keys.Should().NotContain("Соколовой");
            resolved.Values.Should().OnlyContain(path => corpus.ContainsKey(path));
        }
    }

    [Fact]
    public void Resolve_AdjectiveNameCollocations_ChooseDistinctNotes_AndInflectedFormsMatch()
    {
        Dictionary<string, NoteDocument> corpus = BuildCorpus();
        IReadOnlyList<string> retrieved = BuildTop10();
        var resolver = new MentionResolver(corpus);

        string input =
            "Сначала раннего Витгенштейна, затем позднему Витгенштейну и снова раннему Витгенштейну.";

        IReadOnlyDictionary<string, string> resolved = resolver.Resolve(input, retrieved, corpus);

        resolved.Should().ContainKey("раннего Витгенштейна");
        resolved["раннего Витгенштейна"].Should().Be(WittEarlyPath);
        resolved.Should().ContainKey("позднему Витгенштейну");
        resolved["позднему Витгенштейну"].Should().Be(WittLatePath);
        resolved.Should().ContainKey("раннему Витгенштейну");
        resolved["раннему Витгенштейну"].Should().Be(WittEarlyPath);
    }

    [Fact]
    public void Resolve_BareAmbiguousName_FollowsRetrievedRank()
    {
        Dictionary<string, NoteDocument> corpus = BuildCorpus();
        var resolver = new MentionResolver(corpus);

        IReadOnlyList<string> lateFirst = [WittLatePath, WittEarlyPath, AnnaSokolovaPath];
        IReadOnlyList<string> earlyFirst = [WittEarlyPath, WittLatePath, AnnaSokolovaPath];

        resolver.Resolve("Витгенштейн разбирал языковые игры.", lateFirst, corpus)["Витгенштейн"]
            .Should().Be(WittLatePath);
        resolver.Resolve("Витгенштейн разбирал языковые игры.", earlyFirst, corpus)["Витгенштейн"]
            .Should().Be(WittEarlyPath);
    }

    [Fact]
    public void Resolve_GoldSingleMentions_ResolveToCorpusNotes()
    {
        Dictionary<string, NoteDocument> corpus = BuildCorpus();
        IReadOnlyList<string> retrieved = BuildTop10();
        var resolver = new MentionResolver(corpus);

        string input = "Сравнили nDCG, Qdrant, bge-m3 и Markdown для отчёта.";

        IReadOnlyDictionary<string, string> resolved = resolver.Resolve(input, retrieved, corpus);

        resolved.Should().ContainKey("nDCG");
        resolved["nDCG"].Should().Be(NdcgPath);
        resolved.Should().ContainKey("Qdrant");
        resolved["Qdrant"].Should().Be(QdrantPath);
        resolved.Should().ContainKey("bge-m3");
        resolved["bge-m3"].Should().Be(BgePath);
        resolved.Should().ContainKey("Markdown");
        resolved["Markdown"].Should().Be(MarkdownPath);
    }

    [Fact]
    public void Resolve_AmbiguousSqlite_UsesRetrievedRank_AndStaysDeterministicWithoutTop10()
    {
        Dictionary<string, NoteDocument> corpus = BuildCorpus();
        var resolver = new MentionResolver(corpus);

        IReadOnlyDictionary<string, string> ranked = resolver.Resolve(
            "Проверили SQLite на ноутбуке.",
            [KeshSqlitePath, WalSqlitePath],
            corpus);

        ranked.Should().ContainKey("SQLite");
        ranked["SQLite"].Should().Be(KeshSqlitePath);

        IReadOnlyDictionary<string, string> first = resolver.Resolve(
            "Проверили SQLite на ноутбуке.",
            [],
            corpus);
        IReadOnlyDictionary<string, string> second = new MentionResolver(corpus).Resolve(
            "Проверили SQLite на ноутбуке.",
            [],
            corpus);

        first.Should().BeEquivalentTo(second);
        first.Values.Should().OnlyContain(path => corpus.ContainsKey(path));
    }

    [Fact]
    public void Resolve_AmbiguousBareFirstName_WithoutWinner_DoesNotGuess()
    {
        Dictionary<string, NoteDocument> corpus = BuildCorpus();
        var resolver = new MentionResolver(corpus);

        IReadOnlyDictionary<string, string> resolved = resolver.Resolve("Анна прислала отчёт.", [], corpus);

        resolved.Should().NotContainKey("Анна");
    }

    [Fact]
    public void Resolve_LinkEvalRegressions_InflectedPersonTechAndLateWittgenstein()
    {
        Dictionary<string, NoteDocument> corpus = BuildCorpus();
        IReadOnlyList<string> retrieved = BuildTop10();
        var resolver = new MentionResolver(corpus);

        IReadOnlyDictionary<string, string> personTech = resolver.Resolve(
            "Обсудили с Иваном переход SecondBrain на эмбеддер bge-m3 для русского поиска.",
            retrieved,
            corpus);

        personTech.Should().ContainKey("Иваном");
        personTech["Иваном"].Should().Be(IvanPetrovPath);
        personTech.Should().ContainKey("SecondBrain");
        personTech["SecondBrain"].Should().Be(EnginePath);
        personTech.Should().ContainKey("bge-m3");
        personTech["bge-m3"].Should().Be(BgePath);

        IReadOnlyDictionary<string, string> lateWitt = resolver.Resolve(
            "Разбирая поздний период Витгенштейна и языковые игры, фиксируем роль употребления.",
            retrieved,
            corpus);

        lateWitt.Should().ContainKey("Витгенштейна");
        lateWitt["Витгенштейна"].Should().Be(WittLatePath);
    }

    private static Dictionary<string, NoteDocument> BuildCorpus()
    {
        var notes = new[]
        {
            Note(AnnaSokolovaPath, "Анна Соколова", NoteType.Person),
            Note(AnnaKuznetsovaPath, "Анна Кузнецова", NoteType.Person),
            Note(IvanPetrovPath, "Иван Петров", NoteType.Person),
            Note(WittEarlyPath, "Ранний Витгенштейн и логико-философский трактат", NoteType.Resource),
            Note(WittLatePath, "Поздний Витгенштейн и языковые игры", NoteType.Resource),
            Note(BgePath, "Выбор bge-m3 как основного мультиязычного эмбеддера", NoteType.Decision),
            Note(QdrantPath, "Отказ от Qdrant в пользу встроенного векторного индекса SQLite", NoteType.Decision),
            Note(NdcgPath, "RAG evaluation metrics: nDCG, Recall@10 and MRR", NoteType.Resource),
            Note(MarkdownPath, "Нарезка заметок по заголовкам Markdown с сохранением иерархии", NoteType.Insight),
            Note(EnginePath, "Движок SecondBrain", NoteType.Project),
            Note(EngineMapPath, "Карта архитектуры SecondBrain", NoteType.Map),
            Note(WalSqlitePath, "Режим SQLite WAL для локального однопроцессного индекса", NoteType.Insight),
            Note(KeshSqlitePath, "Кэш эмбеддингов в SQLite по хэшу контента", NoteType.Insight)
        };

        var corpus = new Dictionary<string, NoteDocument>(StringComparer.Ordinal);
        foreach (NoteDocument note in notes)
        {
            corpus[note.Path] = note;
        }

        return corpus;
    }

    private static IReadOnlyList<string> BuildTop10() =>
    [
        AnnaSokolovaPath,
        IvanPetrovPath,
        EnginePath,
        BgePath,
        WittLatePath,
        WittEarlyPath,
        QdrantPath,
        NdcgPath,
        MarkdownPath,
        EngineMapPath
    ];

    private static NoteDocument Note(string path, string title, NoteType type)
    {
        var metadata = new NoteMetadata
        {
            Id = path,
            Title = title,
            Type = type,
            Status = NoteStatus.Active,
            Lang = "ru",
            Created = FixedNow,
            Updated = FixedNow
        };

        return new NoteDocument(path, metadata, title, string.Empty, FixedNow);
    }
}
