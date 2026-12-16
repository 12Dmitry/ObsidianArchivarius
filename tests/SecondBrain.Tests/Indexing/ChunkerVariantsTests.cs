using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using SecondBrain.Core.Eval;
using SecondBrain.Core.Model;
using SecondBrain.Core.Ports;
using SecondBrain.Core.Recipes;
using SecondBrain.Infrastructure.Eval;
using SecondBrain.Infrastructure.Indexing;
using Xunit;

namespace SecondBrain.Tests.Indexing;

public sealed class ChunkerVariantsTests
{
    private static readonly DateTimeOffset FixedTimestamp = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);

    private const string NotePath = "10_Projects/early-wittgenstein.md";
    private const string NoteTitle = "Ранний Витгенштейн";

    private const string MultiSectionBody =
        "## Логическая форма\n\n" +
        "Первая секция описывает структуру мира и логическую форму предложения.\n\n" +
        "### Атомарные факты\n\n" +
        "Вторая секция говорит об атомарных фактах и их комбинациях.\n\n" +
        "## Границы языка\n\n" +
        "Третья секция перечисляет границы выразимого в языке.\n";

    private static readonly string[] NoteTags = ["secret-tag-one", "sqlite-tag"];

    [Fact]
    public void TitleOnce_Puts_Note_Title_Only_In_First_Chunk_Across_MultiSection_Note()
    {
        NoteDocument doc = CreateDoc(NotePath, NoteTitle, NoteType.Project, MultiSectionBody, NoteTags);
        IReadOnlyList<NoteChunk> chunks = ChunkHeader(doc);

        chunks.Should().HaveCountGreaterThanOrEqualTo(3);
        chunks[0].HeaderBreadcrumb.Should().Be("Логическая форма");

        IReadOnlyList<string> titleOnce = MarkdownChunker.BuildEmbedTexts(
            NoteTitle, chunks, doc.Metadata.Tags, MarkdownChunker.VariantTitleOnce);

        titleOnce.Should().HaveCount(chunks.Count);
        titleOnce[0].Should().StartWith($"{NoteTitle}\n").And.Contain(chunks[0].HeaderBreadcrumb);
        for (var i = 1; i < titleOnce.Count; i++)
        {
            titleOnce[i].Should().NotContain(NoteTitle);
            titleOnce[i].Should().StartWith($"{chunks[i].HeaderBreadcrumb}\n");
            titleOnce[i].Should().Contain(chunks[i].Body);
        }

        IReadOnlyList<string> bodyOnly = MarkdownChunker.BuildEmbedTexts(
            NoteTitle, chunks, doc.Metadata.Tags, MarkdownChunker.VariantBodyOnly);

        foreach (var text in bodyOnly)
        {
            text.Should().NotContain(NoteTitle);
        }

        bodyOnly.Should().Equal(chunks.Select(static c => c.Body));

        IReadOnlyList<string> titleHeader = MarkdownChunker.BuildEmbedTexts(
            NoteTitle, chunks, doc.Metadata.Tags, MarkdownChunker.VariantTitleHeader);

        foreach (var text in titleHeader)
        {
            text.Should().StartWith($"{NoteTitle}\n").And.Contain("\n");
            text.Should().NotContain("Tags:");
        }

        IReadOnlyList<string> titleHeaderTags = MarkdownChunker.BuildEmbedTexts(
            NoteTitle, chunks, doc.Metadata.Tags, MarkdownChunker.VariantTitleHeaderTags);

        foreach (var text in titleHeaderTags)
        {
            text.Should().StartWith($"{NoteTitle}\n");
            text.Should().Contain("Tags: secret-tag-one, sqlite-tag");
        }

        // title_header_tags adds the Tags line only when the note has tags.
        IReadOnlyList<string> tagsWithoutNoteTags = MarkdownChunker.BuildEmbedTexts(
            NoteTitle, chunks, null, MarkdownChunker.VariantTitleHeaderTags);

        foreach (var text in tagsWithoutNoteTags)
        {
            text.Should().NotContain("Tags:");
        }
    }

    [Fact]
    public void TitleOnce_Is_Identical_To_TitleHeader_For_A_SingleChunk_Note()
    {
        NoteDocument doc = CreateDoc(
            "10_Projects/single.md",
            NoteTitle,
            NoteType.Project,
            "## Один раздел\n\nКороткий текст заметки без длинного тела.\n",
            NoteTags);

        IReadOnlyList<NoteChunk> chunks = ChunkHeader(doc);
        chunks.Should().ContainSingle();

        MarkdownChunker.BuildEmbedTexts(NoteTitle, chunks, doc.Metadata.Tags, MarkdownChunker.VariantTitleOnce)
            .Should().Equal(
                MarkdownChunker.BuildEmbedTexts(NoteTitle, chunks, doc.Metadata.Tags, MarkdownChunker.VariantTitleHeader));
    }

    [Fact]
    public void No_Variant_Leaks_Frontmatter_Fields_Or_Note_Tags_Except_TitleHeaderTags()
    {
        NoteDocument doc = CreateDoc(NotePath, NoteTitle, NoteType.Project, MultiSectionBody, NoteTags);
        IReadOnlyList<NoteChunk> chunks = ChunkHeader(doc);

        string[] variantsWithoutTags =
        [
            MarkdownChunker.VariantBodyOnly,
            MarkdownChunker.VariantTitleOnce,
            MarkdownChunker.VariantTitleHeader
        ];

        foreach (var variant in variantsWithoutTags)
        {
            IReadOnlyList<string> embedTexts = MarkdownChunker.BuildEmbedTexts(
                NoteTitle, chunks, doc.Metadata.Tags, variant);

            foreach (var text in embedTexts)
            {
                text.Should().NotContain("secret-tag-one", $"variant '{variant}' must not leak tags");
                text.Should().NotContain("sqlite-tag", $"variant '{variant}' must not leak tags");
                text.Should().NotContain("Tags:");
                text.Should().NotContain(doc.Metadata.Id);
                text.Should().NotContain("schema_version");
                text.Should().NotContain("created:");
                text.Should().NotContain("updated:");
                text.Should().NotContain("content_hash");
                text.Should().NotContain("---");
            }
        }

        // The explicit tags variant adds the tags on purpose, but still must not carry other front-matter fields.
        IReadOnlyList<string> withTags = MarkdownChunker.BuildEmbedTexts(
            NoteTitle, chunks, doc.Metadata.Tags, MarkdownChunker.VariantTitleHeaderTags);

        foreach (var text in withTags)
        {
            text.Should().Contain("secret-tag-one");
            text.Should().NotContain(doc.Metadata.Id);
            text.Should().NotContain("created:");
            text.Should().NotContain("updated:");
            text.Should().NotContain("---");
        }
    }

    [Fact]
    public void ChunkId_Is_Sha256_Of_Path_And_Anchor_For_Every_Variant()
    {
        NoteDocument doc = CreateDoc(NotePath, NoteTitle, NoteType.Project, MultiSectionBody, NoteTags);
        IReadOnlyList<NoteChunk> chunks = ChunkHeader(doc);

        var expectedIds = chunks
            .Select(static c => Convert.ToHexStringLower(
                SHA256.HashData(Encoding.UTF8.GetBytes($"{NotePath}#{c.Anchor}"))))
            .ToList();

        foreach (var variant in AllVariants())
        {
            var variantIds = new List<string>();
            for (var i = 0; i < chunks.Count; i++)
            {
                // The variant only changes the embed text, never the chunk identity.
                _ = MarkdownChunker.BuildEmbedText(
                    NoteTitle,
                    chunks[i].HeaderBreadcrumb,
                    chunks[i].Body,
                    doc.Metadata.Tags,
                    variant,
                    isFirstChunkOfNote: i == 0);

                variantIds.Add(chunks[i].ChunkId);
            }

            variantIds.Should().Equal(expectedIds, $"variant '{variant}' must not change chunk identity");
        }

        chunks.Select(static c => c.ChunkId).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void ChunkerAblationConfigs_Contain_Four_Hybrid_Variants_Without_Llm()
    {
        IReadOnlyList<SecondBrain.Core.Eval.AblationConfig> configs = LinkEvalRunner.ChunkerAblationConfigs;

        configs.Should().HaveCount(4);
        configs.Select(static c => c.Name).Should().Equal(
            "H+G:body_only",
            "H+G:title_once",
            "H+G:title_header",
            "H+G:title_header_tags");

        configs.Select(static c => c.ChunkTextVariant).Should().Equal(
            MarkdownChunker.VariantBodyOnly,
            MarkdownChunker.VariantTitleOnce,
            MarkdownChunker.VariantTitleHeader,
            MarkdownChunker.VariantTitleHeaderTags);

        configs.Select(static c => c.ChunkTextVariant).Should().OnlyHaveUniqueItems();

        foreach (var config in configs)
        {
            config.Lexical.Should().BeTrue();
            config.Vector.Should().BeTrue();
            config.Graph.Should().BeTrue();
            config.Llm.Should().BeFalse();
            config.CosineThreshold.Should().Be(0.92);
            config.MarginDelta.Should().Be(0.03);
        }

        // The standard set stays unchanged: one baseline entry per chunk variant.
        LinkEvalRunner.StandardAblationConfigs.Should().HaveCount(5);
        LinkEvalRunner.StandardAblationConfigs.Should().OnlyContain(
            static c => c.ChunkTextVariant == MarkdownChunker.VariantTitleHeader);
    }

    private static IEnumerable<string> AllVariants()
    {
        yield return MarkdownChunker.VariantBodyOnly;
        yield return MarkdownChunker.VariantTitleOnce;
        yield return MarkdownChunker.VariantTitleHeader;
        yield return MarkdownChunker.VariantTitleHeaderTags;
    }

    private static IReadOnlyList<NoteChunk> ChunkHeader(NoteDocument doc)
        => MarkdownChunker.Chunk(doc, new ChunkPolicy("by_header", Size: 1100, Overlap: 150));

    [Theory]
    [InlineData(MarkdownChunker.VariantBodyOnly, 0)]
    [InlineData(MarkdownChunker.VariantTitleOnce, 1)]
    [InlineData(MarkdownChunker.VariantTitleHeader, 3)]
    [InlineData(MarkdownChunker.VariantTitleHeaderTags, 3)]
    public async Task LinkEvalRunner_Sends_Variant_EmbedText_To_Embedding_Client(
        string variant,
        int expectedTextsStartingWithTitle)
    {
        using var tempVault = new TempDirectoryScope();
        NoteDocument doc = CreateDoc(NotePath, NoteTitle, NoteType.Project, MultiSectionBody, NoteTags);
        IReadOnlyList<NoteChunk> chunks = ChunkHeader(doc);
        chunks.Should().HaveCount(3);

        var embeddedTexts = new List<string>();
        var embeddingClient = new CapturingEmbeddingClient(embeddedTexts);
        var runner = new LinkEvalRunner(
            tempVault.Path,
            [doc],
            embeddingClient,
            chatRouter: null,
            timeProvider: new FixedTimeProvider(FixedTimestamp));

        AblationConfig config = LinkEvalRunner.ChunkerAblationConfigs
            .Single(c => string.Equals(c.ChunkTextVariant, variant, StringComparison.Ordinal));

        IReadOnlyList<AblationResult> results = await runner.RunAsync(
            Array.Empty<LinkEvalCase>(),
            [config],
            live: false,
            ct: CancellationToken.None);

        results.Should().ContainSingle();
        embeddedTexts.Should().HaveCount(chunks.Count, "each chunk must be embedded once per variant");

        embeddedTexts
            .Where(text => text.StartsWith($"{NoteTitle}\n", StringComparison.Ordinal))
            .Should().HaveCount(expectedTextsStartingWithTitle);

        NoteChunk second = chunks[1];
        switch (variant)
        {
            case MarkdownChunker.VariantBodyOnly:
                embeddedTexts.Should().Contain(second.Body);
                break;
            case MarkdownChunker.VariantTitleOnce:
                embeddedTexts.Should().Contain($"{second.HeaderBreadcrumb}\n{second.Body}");
                embeddedTexts.Should().NotContain($"{NoteTitle}\n{second.HeaderBreadcrumb}\n{second.Body}");
                break;
            default:
                // title_header puts the title and the breadcrumb in front of every chunk;
                // title_header_tags appends the Tags line after the body.
                embeddedTexts.Should().Contain(text => text.StartsWith(
                    $"{NoteTitle}\n{second.HeaderBreadcrumb}\n{second.Body}",
                    StringComparison.Ordinal));
                break;
        }
    }

    private static NoteDocument CreateDoc(
        string path,
        string title,
        NoteType type,
        string body,
        IReadOnlyList<string> tags)
    {
        return new NoteDocument(
            path,
            new NoteMetadata
            {
                Id = "id-early-wittgenstein",
                Title = title,
                Type = type,
                Tags = tags,
                Created = FixedTimestamp,
                Updated = FixedTimestamp
            },
            body,
            "hash",
            FixedTimestamp);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class CapturingEmbeddingClient(List<string> documentTexts) : IEmbeddingClient
    {
        public string ModelId => "fake-bge-m3";

        public int Dimensions => 6;

        public string QueryPrefix => "query: ";

        public Task<IReadOnlyList<float[]>> EmbedDocumentsAsync(
            IReadOnlyList<string> texts,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();

            var vectors = new List<float[]>(texts.Count);
            foreach (var text in texts)
            {
                documentTexts.Add(text);
                vectors.Add(Embed(text));
            }

            return Task.FromResult<IReadOnlyList<float[]>>(vectors);
        }

        public Task<float[]> EmbedQueryAsync(string text, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(Embed(text));
        }

        private static float[] Embed(string text)
        {
            var vector = new float[] { 1.0f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f };

            var checksum = 0;
            foreach (var c in text)
            {
                checksum = (checksum + c) % (vector.Length - 1);
            }

            vector[checksum + 1] = 0.25f;
            return vector;
        }
    }

    private sealed class TempDirectoryScope : IDisposable
    {
        public TempDirectoryScope()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"sb-chunker-variants-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                try
                {
                    Directory.Delete(Path, recursive: true);
                }
                catch (IOException)
                {
                    // Best-effort cleanup.
                }
            }
        }
    }
}
