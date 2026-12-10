using FluentAssertions;
using NSubstitute;
using SecondBrain.Core.Ports;
using SecondBrain.Infrastructure.Linking;
using SecondBrain.Infrastructure.Ollama;
using Xunit;
using IChatRouter = SecondBrain.Core.Ports.IChatRouter;

namespace SecondBrain.Tests.Linking;

public sealed class LlmTop5FilterTests
{
    private const string InputText = "Заметка про SQLite WAL и параллельную запись в индекс.";

    [Fact]
    public async Task FilterAsync_ValidJson_KeepsExactlySelectedCandidates()
    {
        IReadOnlyList<Top5Candidate> candidates = BuildCandidates(5);
        IChatClient client = CreateClient(new LlmKeepSelection([1, 3]), "{\"keep\":[1,3]}");
        var filter = CreateFilter(client);

        LlmTop5FilterResult result = await filter.FilterAsync(InputText, candidates);

        result.UsedFallback.Should().BeFalse();
        result.ProposedLinks.Should().Equal(candidates[0].Path, candidates[2].Path);
        result.RejectedOrdinals.Should().BeEmpty();
    }

    [Fact]
    public async Task FilterAsync_OutOfRangeOrdinals_AreRejected_KeptOneSurvives()
    {
        IReadOnlyList<Top5Candidate> candidates = BuildCandidates(5);
        IChatClient client = CreateClient(new LlmKeepSelection([1, 99, 0]), "{\"keep\":[1,99,0]}");
        var filter = CreateFilter(client);

        LlmTop5FilterResult result = await filter.FilterAsync(InputText, candidates);

        result.UsedFallback.Should().BeFalse();
        result.ProposedLinks.Should().Equal(candidates[0].Path);
        result.RejectedOrdinals.Should().BeEquivalentTo(new[] { 99, 0 });
        result.ProposedLinks.Should().OnlyContain(p => candidates.Any(c => c.Path == p));
    }

    [Fact]
    public async Task FilterAsync_AllOrdinalsOutOfRange_FallsBackToDeterministicTop5()
    {
        IReadOnlyList<Top5Candidate> candidates = BuildCandidates(5);
        IChatClient client = CreateClient(new LlmKeepSelection([99, -1]), "{\"keep\":[99,-1]}");
        var filter = CreateFilter(client);

        LlmTop5FilterResult result = await filter.FilterAsync(InputText, candidates);

        result.UsedFallback.Should().BeTrue();
        result.ProposedLinks.Should().Equal(candidates.Select(c => c.Path));
        result.ParseError.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task FilterAsync_NullResponse_FallsBackAndFillsDiagnostics()
    {
        IReadOnlyList<Top5Candidate> candidates = BuildCandidates(5);
        var client = Substitute.For<IChatClient, ILlmDiagnostics>();
        client.ExtractAsync<LlmKeepSelection>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<LlmKeepSelection?>(null));
        // Приводим к ILlmDiagnostics для настройки свойств
        var diagnostics = (ILlmDiagnostics)client;
        diagnostics.LastRawResponse.Returns("   ");
        diagnostics.LastParseError.Returns("Empty assistant content.");

        var filter = CreateFilter(client);
        LlmTop5FilterResult result = await filter.FilterAsync(InputText, candidates);

        result.UsedFallback.Should().BeTrue();
        result.ProposedLinks.Should().Equal(candidates.Select(c => c.Path));
        result.ParseError.Should().Contain("Empty");
        filter.LastRawResponse.Should().Be("   ");
        filter.LastParseError.Should().Contain("Empty");
    }

    [Fact]
    public async Task FilterAsync_BrokenJson_FallsBackToDeterministicTop5()
    {
        // Arrange: 7 кандидатов — фильтр не режет список до 5 сам, лимит формирует раннер (BuildTop5Candidates);
        // fallback возвращает всех переданных кандидатов
        IReadOnlyList<Top5Candidate> candidates = BuildCandidates(7);
        const string brokenJson = "{\"keep\": [1,";
        const string parseError = "Expected end of string, but instead reached end of data.";

        var client = Substitute.For<IChatClient, ILlmDiagnostics>();
        client.ExtractAsync<LlmKeepSelection>(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns((LlmKeepSelection?)null); // NSubstitute сам обернёт null в Task

        // Приводим к ILlmDiagnostics для настройки свойств
        var diagnostics = (ILlmDiagnostics)client;
        diagnostics.LastRawResponse.Returns(brokenJson);
        diagnostics.LastParseError.Returns(parseError);
        var filter = CreateFilter(client);

        // Act
        LlmTop5FilterResult result = await filter.FilterAsync(InputText, candidates);

        // Assert
        result.UsedFallback.Should().BeTrue();
        // Fallback возвращает всех переданных кандидатов без изменений: фильтр не ограничивает
        // список до 5 — шортлист top-5 формирует раннер (BuildTop5Candidates).
        result.ProposedLinks.Should().Equal(candidates.Select(c => c.Path));
        filter.LastRawResponse.Should().Be(brokenJson);
        filter.LastParseError.Should().Be(parseError);
    }

    [Fact]
    public async Task FilterAsync_ExceptionFromLlm_FallsBackToDeterministicTop5()
    {
        IReadOnlyList<Top5Candidate> candidates = BuildCandidates(5);
        IChatClient client = CreateFaultingClient(new HttpRequestException("ollama down"));
        var filter = CreateFilter(client);

        LlmTop5FilterResult result = await filter.FilterAsync(InputText, candidates);

        result.UsedFallback.Should().BeTrue();
        result.ProposedLinks.Should().Equal(candidates.Select(c => c.Path));
        result.ParseError.Should().Contain("ollama down");
    }

    [Fact]
    public async Task FilterAsync_ExceedsFiveSecondTimeout_FallsBackToDeterministicTop5()
    {
        IReadOnlyList<Top5Candidate> candidates = BuildCandidates(5);
        var fakeTime = new ManualTimeProvider();

        var client = Substitute.For<IChatClient, ILlmDiagnostics>();
        client.ExtractAsync<LlmKeepSelection>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                fakeTime.Advance(TimeSpan.FromSeconds(6));
                ci.Arg<CancellationToken>().ThrowIfCancellationRequested();
                return Task.FromResult<LlmKeepSelection?>(new LlmKeepSelection([1, 2]));
            });

        var filter = new LlmTop5Filter(
            CreateRouter(client),
            fakeTime,
            new LlmTop5FilterOptions(MaxConcurrency: 1, TimeoutSeconds: 5));

        LlmTop5FilterResult result = await filter.FilterAsync(InputText, candidates);

        result.UsedFallback.Should().BeTrue();
        result.ProposedLinks.Should().Equal(candidates.Select(c => c.Path));
        result.ParseError.Should().Contain("timed out");
    }

    [Fact]
    public async Task FilterAsync_HundredPercentLlmFailures_MatchesDeterministicTop5Bitwise()
    {
        IReadOnlyList<Top5Candidate> candidates = BuildCandidates(5);
        IReadOnlyList<string> deterministic = candidates.Select(c => c.Path).ToList();

        IChatClient faulting = CreateFaultingClient(new TimeoutException("boom"));
        var filter = CreateFilter(faulting);

        LlmTop5FilterResult first = await filter.FilterAsync(InputText, candidates);
        LlmTop5FilterResult second = await filter.FilterAsync(InputText, candidates);

        first.ProposedLinks.Should().Equal(deterministic);
        second.ProposedLinks.Should().Equal(deterministic);
        first.ProposedLinks.Should().Equal(second.ProposedLinks);
        // Фильтр не умеет создавать цели вне кандидатов, поэтому up-map/mentions остаются детерминированными.
        first.ProposedLinks.Should().OnlyContain(p => deterministic.Contains(p));
    }

    [Fact]
    public void BuildUserPrompt_StaysWithinHardCharBudget_NoYamlNoTags()
    {
        var filter = CreateFilter(CreateClient(new LlmKeepSelection([1]), "{\"keep\":[1]}"));
        IReadOnlyList<Top5Candidate> candidates = BuildCandidates(5, textLength: 800);
        string longInput = new('я', 1000);

        string userPrompt = filter.BuildUserPrompt(longInput, candidates);
        IReadOnlyList<string> lines = filter.BuildCandidateLines(candidates);

        filter.SystemPrompt.Length.Should().BeLessThanOrEqualTo(400);
        userPrompt.Length.Should().BeLessThanOrEqualTo(1400);
        (filter.SystemPrompt.Length + userPrompt.Length).Should().BeLessThanOrEqualTo(1700);

        userPrompt.Should().NotContain("---");
        userPrompt.Should().NotContain("tags:");

        lines.Should().HaveCount(5);
        lines.Should().OnlyContain(line => line.Length <= 280);
        lines.Should().OnlyContain(line => line.Length >= 150);

        userPrompt.Should().NotContain(new string('я', 300));
    }

    [Fact]
    public void BuildUserPrompt_WithUpMapTitles_RendersMapContextWithoutTouchingShortlist()
    {
        var filter = CreateFilter(CreateClient(new LlmKeepSelection([1]), "{\"keep\":[1]}"));
        IReadOnlyList<Top5Candidate> candidates = BuildCandidates(5);

        string withContext = filter.BuildUserPrompt(InputText, candidates, ["Реляционные базы", "Заметки о SQLite"]);
        string withoutContext = filter.BuildUserPrompt(InputText, candidates);

        withContext.Should().Contain("Контекст иерархии");
        withContext.Should().Contain("- [type:map] Реляционные базы");
        withContext.Should().Contain("- [type:map] Заметки о SQLite");

        // Строки шортлиста кандидатов не зависят от контекста up-карт.
        IReadOnlyList<string> shortlist = filter.BuildCandidateLines(candidates);
        withContext.Should().Contain(shortlist[0]);
        withContext.Should().Contain(shortlist[^1]);

        // Без up-карт секции контекста в промпте нет вовсе.
        withoutContext.Should().NotContain("[type:map]");
        withoutContext.Should().NotContain("Контекст иерархии");
    }

    [Fact]
    public void BuildUserPrompt_UpMapTitle_IsTruncatedTo80Chars()
    {
        var filter = CreateFilter(CreateClient(new LlmKeepSelection([1]), "{\"keep\":[1]}"));
        IReadOnlyList<Top5Candidate> candidates = BuildCandidates(5);
        string longTitle = new('к', 300);

        string userPrompt = filter.BuildUserPrompt(InputText, candidates, [longTitle]);

        userPrompt.Should().Contain("- [type:map] " + new string('к', 80));
        userPrompt.Should().NotContain(new string('к', 81));
    }

    [Fact]
    public async Task FilterAsync_TwoRunsOnDeterministicResponse_StabilityJaccardIsOne()
    {
        IReadOnlyList<Top5Candidate> candidates = BuildCandidates(5);
        IChatClient client = CreateClient(new LlmKeepSelection([1, 2, 4]), "{\"keep\":[1,2,4]}"));
        var filter = CreateFilter(client);

        LlmTop5FilterResult first = await filter.FilterAsync(InputText, candidates);
        LlmTop5FilterResult second = await filter.FilterAsync(InputText, candidates);

        Jaccard(first.ProposedLinks, second.ProposedLinks).Should().Be(1.0);
    }

    [Fact]
    public async Task FilterBatchAsync_HonoursMaxConcurrency()
    {
        IReadOnlyList<Top5Candidate> candidates = BuildCandidates(5);
        int concurrent = 0;
        int maxConcurrent = 0;
        var sync = new object();

        var client = Substitute.For<IChatClient, ILlmDiagnostics>();
        client.ExtractAsync<LlmKeepSelection>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())!
            .Returns(async ci =>
            {
                lock (sync)
                {
                    concurrent++;
                    maxConcurrent = Math.Max(maxConcurrent, concurrent);
                }

                await Task.Delay(60);

                lock (sync)
                {
                    concurrent--;
                }

                return new LlmKeepSelection([1]);
            });
        
        var filter = new LlmTop5Filter(
            CreateRouter(client),
            options: new LlmTop5FilterOptions(MaxConcurrency: 2, TimeoutSeconds: 30));

        IReadOnlyList<LlmTop5FilterRequest> requests = Enumerable
            .Range(0, 6)
            .Select(_ => new LlmTop5FilterRequest(InputText, candidates))
            .ToList();

        IReadOnlyList<LlmTop5FilterResult> results = await filter.FilterBatchAsync(requests);

        results.Should().HaveCount(6);
        results.Should().OnlyContain(r => r.ProposedLinks.Count == 1);
        maxConcurrent.Should().BeGreaterThan(1);
        maxConcurrent.Should().BeLessThanOrEqualTo(2);
    }

    private static double Jaccard(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        var setA = new HashSet<string>(a, StringComparer.Ordinal);
        var setB = new HashSet<string>(b, StringComparer.Ordinal);
        int intersection = setA.Count(s => setB.Contains(s));
        int union = setA.Count + setB.Count - intersection;
        return union == 0 ? 1.0 : (double)intersection / union;
    }

    private static IReadOnlyList<Top5Candidate> BuildCandidates(int count, int textLength = 400)
    {
        var list = new List<Top5Candidate>(count);
        for (int i = 1; i <= count; i++)
        {
            list.Add(new Top5Candidate(
                Ordinal: i,
                Path: $"notes/candidate-{i}.md",
                Title: $"Note {i}",
                Text: new string((char)('a' + i), textLength)));
        }

        return list;
    }

    private static LlmTop5Filter CreateFilter(IChatClient client)
        => new(CreateRouter(client));

    private static IChatRouter CreateRouter(IChatClient client)
    {
        var router = Substitute.For<IChatRouter>();
        router.Resolve(Arg.Any<string>()).Returns(client);
        return router;
    }

    private IChatClient CreateClient(LlmKeepSelection selection, string rawResponse)
    {
        var client = Substitute.For<IChatClient, ILlmDiagnostics>();

        client.ExtractAsync<LlmKeepSelection>(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())!
            .Returns(Task.FromResult<LlmKeepSelection>(selection));

        // Приводим к ILlmDiagnostics для настройки свойств
        ((ILlmDiagnostics)client).LastRawResponse.Returns(rawResponse);
        return client;
    }

    private static IChatClient CreateFaultingClient(Exception exception)
    {
        var client = Substitute.For<IChatClient, ILlmDiagnostics>();
        client.ExtractAsync<LlmKeepSelection>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<LlmKeepSelection?>(exception));
        return client;
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly List<ManualTimer> _timers = new();
        private DateTimeOffset _utcNow = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            lock (_timers)
            {
                _timers.Add(timer);
            }

            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            List<ManualTimer> due;
            lock (_timers)
            {
                _utcNow += delta;
                due = _timers.Where(t => t.IsDue(_utcNow)).ToList();
            }

            foreach (ManualTimer timer in due)
            {
                timer.Fire();
            }
        }

        private void Remove(ManualTimer timer)
        {
            lock (_timers)
            {
                _timers.Remove(timer);
            }
        }

        private sealed class ManualTimer : ITimer
        {
            private readonly ManualTimeProvider _owner;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private DateTimeOffset? _dueAt;
            private bool _disposed;

            public ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state)
            {
                _owner = owner;
                _callback = callback;
                _state = state;
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (_disposed)
                {
                    return false;
                }

                _dueAt = dueTime == Timeout.InfiniteTimeSpan
                    ? null
                    : _owner.GetUtcNow() + dueTime;
                return true;
            }

            public bool IsDue(DateTimeOffset now) => !_disposed && _dueAt is { } due && now >= due;

            public void Fire()
            {
                if (_disposed || _dueAt is null)
                {
                    return;
                }

                _dueAt = null;
                _callback(_state);
            }

            public void Dispose()
            {
                _disposed = true;
                _owner.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
