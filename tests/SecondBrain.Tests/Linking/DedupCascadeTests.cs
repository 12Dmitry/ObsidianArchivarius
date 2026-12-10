using FluentAssertions;
using NSubstitute;
using SecondBrain.Core.Ports;
using SecondBrain.Infrastructure.Linking;
using Xunit;

namespace SecondBrain.Tests.Linking;

public sealed class DedupCascadeTests
{
    // ---- helpers -------------------------------------------------------

    private static IChatClient StubClient(string? action = null, Exception? error = null)
    {
        var client = Substitute.For<IChatClient>();

        if (error is not null)
        {
            client.ExtractAsync<DedupArbitrationResponse>(
                    Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<DedupArbitrationResponse?>(error));
        }
        else
        {
            client.ExtractAsync<DedupArbitrationResponse>(
                    Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<DedupArbitrationResponse?>(
                    action is null ? null : new DedupArbitrationResponse(action)));
        }

        return client;
    }

    private static IChatRouter StubRouter(IChatClient client)
    {
        var router = Substitute.For<IChatRouter>();
        router.Resolve(Arg.Any<string>()).Returns(client);
        return router;
    }

    private static DedupCascadeInput MergeInput() => new(
        "case-merge",
        "Кэширование запросов и TTL.",
        "Кэширование запросов",
        "engineering",
        "Note",
        new[]
        {
            new DedupCandidateFeatures("eng/cache.md", "Кэш запросов", 0.95, 1, "eng", "Note"),
            new DedupCandidateFeatures("eng/other.md", "Отпуск", 0.70, 2, "eng", "Note")
        });

    private static DedupCascadeInput FarInput() => new(
        "case-new",
        "Планирую отпуск.",
        "Планирую отпуск",
        "life",
        "Note",
        new[] { new DedupCandidateFeatures("eng/cache.md", "Кэширование запросов", 0.31, 5, "engineering", "Note") });

    private static DedupCascadeInput GrayInput(double cosine) => new(
        "case-gray",
        "Разбираю кэширование запросов и TTL.",
        "Кэширование запросов",
        "engineering",
        "Note",
        new[] { new DedupCandidateFeatures("trips/paris.md", "Поездка в Париж", cosine, 1, "trips", "Note") });

    // ---- tests ---------------------------------------------------------

    [Fact]
    public void GrayZoneFloor_Is_Single_Unified_Constant()
    {
        DedupCascade.GrayZoneFloor.Should().Be(0.70);
    }

    [Fact]
    public async Task ConfidentZone_Returns_AutoMerge_Without_Llm()
    {
        var router = StubRouter(StubClient("new"));
        var cascade = new DedupCascade(router);

        var decision = await cascade.DecideAsync(MergeInput());

        decision.Zone.Should().Be(DedupCascadeZone.AutoMerge);
        decision.Action.Should().Be("merge");
        decision.TargetPath.Should().Be("eng/cache.md");
        decision.Arbitrated.Should().BeFalse();
        router.DidNotReceive().Resolve(Arg.Any<string>());
    }

    [Fact]
    public async Task StrongTitleAndFolder_AtLowCosine_Returns_AutoMerge_Without_Llm()
    {
        var router = StubRouter(StubClient("new"));
        var input = new DedupCascadeInput(
            "case-title",
            "Кэширование запросов в сервисе.",
            "Кэширование запросов",
            "engineering/cache",
            "Note",
            new[] { new DedupCandidateFeatures("engineering/cache/note.md", "Кэширование запросов", 0.61, 1, "engineering/cache", "Note") });

        var decision = await new DedupCascade(router).DecideAsync(input);

        decision.Zone.Should().Be(DedupCascadeZone.AutoMerge);
        decision.Arbitrated.Should().BeFalse();
        router.DidNotReceive().Resolve(Arg.Any<string>());
    }

    [Fact]
    public async Task FarCandidates_Return_AutoNew_Without_Llm()
    {
        var router = StubRouter(StubClient("merge"));
        var cascade = new DedupCascade(router);

        var decision = await cascade.DecideAsync(FarInput());

        decision.Zone.Should().Be(DedupCascadeZone.AutoNew);
        decision.Action.Should().Be("new");
        decision.Arbitrated.Should().BeFalse();
        router.DidNotReceive().Resolve(Arg.Any<string>());
    }

    [Fact]
    public async Task EmptyCandidates_Return_AutoNew_Without_Llm()
    {
        var router = StubRouter(StubClient("merge"));
        var input = new DedupCascadeInput("c", "text", "t", null, null, Array.Empty<DedupCandidateFeatures>());

        var decision = await new DedupCascade(router).DecideAsync(input);

        decision.Zone.Should().Be(DedupCascadeZone.AutoNew);
        decision.Arbitrated.Should().BeFalse();
        router.DidNotReceive().Resolve(Arg.Any<string>());
    }

    [Fact]
    public async Task GrayZone_Merge_Arbitrates_Exactly_Once()
    {
        var client = StubClient("merge");
        var router = StubRouter(client);
        var cascade = new DedupCascade(router);

        var decision = await cascade.DecideAsync(GrayInput(0.75), allowArbitration: true);

        decision.Zone.Should().Be(DedupCascadeZone.GrayZone);
        decision.Action.Should().Be("merge");
        decision.Arbitrated.Should().BeTrue();
        decision.TargetPath.Should().Be("trips/paris.md");
        decision.RawResponse.Should().NotBeNullOrWhiteSpace();
        decision.ParseError.Should().BeNull();
        cascade.LastRawResponse.Should().NotBeNullOrWhiteSpace();

        router.Received(1).Resolve("extract");
        await client.Received(1).ExtractAsync<DedupArbitrationResponse>(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GrayZone_New_Arbitrates_Exactly_Once()
    {
        var client = StubClient("new");
        var router = StubRouter(client);

        var decision = await new DedupCascade(router).DecideAsync(GrayInput(0.78), allowArbitration: true);

        decision.Zone.Should().Be(DedupCascadeZone.GrayZone);
        decision.Action.Should().Be("new");
        decision.Arbitrated.Should().BeTrue();
        decision.TargetPath.Should().BeNull();

        await client.Received(1).ExtractAsync<DedupArbitrationResponse>(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GrayZone_LlmTimeout_FallsBack_To_New_And_Logs()
    {
        var client = StubClient(error: new TimeoutException("arbiter timeout"));
        var router = StubRouter(client);
        var logs = new List<string>();
        var cascade = new DedupCascade(router, logs.Add);

        var decision = await cascade.DecideAsync(GrayInput(0.75), allowArbitration: true);

        decision.Zone.Should().Be(DedupCascadeZone.GrayZone);
        decision.Action.Should().Be("new");
        decision.Arbitrated.Should().BeTrue();
        decision.ParseError.Should().NotBeNullOrWhiteSpace();
        cascade.LastParseError.Should().NotBeNullOrWhiteSpace();
        logs.Should().NotBeEmpty();
    }

    [Fact]
    public async Task GrayZone_EmptyResponse_FallsBack_To_New()
    {
        var client = StubClient(action: null);
        var router = StubRouter(client);

        var decision = await new DedupCascade(router).DecideAsync(GrayInput(0.75), allowArbitration: true);

        decision.Action.Should().Be("new");
        decision.ParseError.Should().Contain("empty");
    }

    [Fact]
    public async Task GrayZone_InvalidAction_FallsBack_To_New()
    {
        var client = StubClient("maybe");
        var router = StubRouter(client);

        var decision = await new DedupCascade(router).DecideAsync(GrayInput(0.75), allowArbitration: true);

        decision.Action.Should().Be("new");
        decision.ParseError.Should().Contain("invalid");
    }

    [Fact]
    public async Task GrayZone_WithoutAllowArbitration_ReturnsNew_WithoutLlm()
    {
        var client = StubClient("merge");
        var router = StubRouter(client);

        var decision = await new DedupCascade(router).DecideAsync(GrayInput(0.75), allowArbitration: false);

        decision.Zone.Should().Be(DedupCascadeZone.GrayZone);
        decision.Action.Should().Be("new");
        decision.TargetPath.Should().BeNull();
        decision.Arbitrated.Should().BeTrue();
        decision.ParseError.Should().Be("arbitration disabled for config");
        decision.RawResponse.Should().BeNull();
        router.DidNotReceive().Resolve(Arg.Any<string>());
        await client.DidNotReceive().ExtractAsync<DedupArbitrationResponse>(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Cosine_At_GrayZoneFloor_Is_Gray_And_Below_Is_AutoNew()
    {
        var router = StubRouter(StubClient("new"));

        var atFloor = await new DedupCascade(router).DecideAsync(GrayInput(DedupCascade.GrayZoneFloor), allowArbitration: true);
        atFloor.Zone.Should().Be(DedupCascadeZone.GrayZone);
        atFloor.Arbitrated.Should().BeTrue();

        var below = await new DedupCascade(router).DecideAsync(GrayInput(DedupCascade.GrayZoneFloor - 0.001));
        below.Zone.Should().Be(DedupCascadeZone.AutoNew);
        below.Arbitrated.Should().BeFalse();
    }

    [Fact]
    public async Task Dataset_Write_And_Read_RoundTrips_With_Boundary_Values()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sb-dedup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "dedup_pairs.json");

        try
        {
            var records = new[]
            {
                new DedupPairRecord("c-below", "a.md", DedupCascade.GrayZoneFloor - 0.05, 3, 0.01, 0.0, false, "new", "test"),
                new DedupPairRecord("c-boundary", "b.md", DedupCascade.GrayZoneFloor, 1, 0.04, 0.75, true, "merge", "test"),
                new DedupPairRecord("c-above", "c.md", DedupCascade.AutoMergeCosineCeiling, 1, 0.10, 0.90, true, "merge", "test")
            };

            await DedupPairDataset.WriteAsync(path, records);

            File.Exists(path).Should().BeTrue();
            var json = await File.ReadAllTextAsync(path);
            json.Should().Contain("caseId");
            json.Should().Contain("goldAction");

            var round = DedupPairDataset.Deserialize(json);
            round.Should().HaveCount(3);
            round.Single(r => r.CaseId == "c-boundary").Cosine.Should().Be(DedupCascade.GrayZoneFloor);
            round.Single(r => r.CaseId == "c-below").Cosine.Should().BeLessThan(DedupCascade.GrayZoneFloor);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}