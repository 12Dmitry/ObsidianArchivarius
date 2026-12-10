using System.Text.Json;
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
    public async Task FilterAsync_MixedVerdicts_KeepsTrueCandidates_RejectsExplicitFalse_SavesFailedCandidate()
    {
        // Микс: 1,3 → related=true; 2,4 → related=false; 5 → исключение.
        // ⇒ ProposedLinks={1,3,5}, RejectedOrdinals={2,4}, UsedFallback=false.
        IReadOnlyList<Top5Candidate> candidates = BuildCandidates(5);
        var capturedPrompts = new List<string>();

        var client = Substitute.For<IChatClient, ILlmDiagnostics>();
        client.ExtractAsync<LlmRelatedVerdict>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                string userPrompt = ci.ArgAt<string>(1) ?? string.Empty;
                if (userPrompt.Contains("Note 5", StringComparison.Ordinal))
                {
                    throw new HttpRequestException("ollama down");
                }

                bool related = !(userPrompt.Contains("Note 2", StringComparison.Ordinal) ||
                                userPrompt.Contains("Note 4", StringComparison.Ordinal));
                capturedPrompts.Add(userPrompt);
                return Task.FromResult<LlmRelatedVerdict?>(new LlmRelatedVerdict(related));
            });

        var filter = CreateFilter(client);

        LlmTop5FilterResult result = await filter.FilterAsync(InputText, candidates);

        result.UsedFallback.Should().BeFalse();
        result.ProposedLinks.Should().Equal(candidates[0].Path, candidates[2].Path, candidates[4].Path);
        result.RejectedOrdinals.Should().Equal(2, 4);

        // RawResponse — компактный NDJSON по-кандидатно: успех {"ordinal":N,"related":bool},
        // сбой {"ordinal":N,"error":"..."}; порядок строк — по ординалам.
        result.RawResponse.Should().NotBeNullOrWhiteSpace();
        string[] lines = result.RawResponse!.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.Should().HaveCount(5);
        for (int i = 0; i < lines.Length; i++)
        {
            using JsonDocument doc = JsonDocument.Parse(lines[i]);
            doc.RootElement.GetProperty("ordinal").GetInt32().Should().Be(i + 1);
        }

        lines[0].Should().Contain("\"related\":true");
        lines[1].Should().Contain("\"related\":false");
        lines[4].Should().Contain("\"error\":");
        lines[4].Should().Contain("HttpRequestException");

        // ParseError — сводка сбоев по ординалам.
        result.ParseError.Should().Contain("1/5");
        result.ParseError.Should().Contain("ordinal 5");

        // PromptTokens — сумма по всем пяти вызовам (промпты одинаковой длины).
        capturedPrompts.Should().HaveCount(4);
        result.PromptTokens.Should().Be(5 * EstimatePerCallTokens(filter, capturedPrompts[0]));
    }

    [Fact]
    public async Task FilterAsync_AllCallsFail_AllCandidatesSavedBitwiseIdenticalAcrossRuns()
    {
        IReadOnlyList<Top5Candidate> candidates = BuildCandidates(5);
        IReadOnlyList<string> deterministic = candidates.Select(static c => c.Path).ToList();

        IChatClient faulting = CreateFaultingClient(new TimeoutException("boom"));
        var filter = CreateFilter(faulting);

        LlmTop5FilterResult first = await filter.FilterAsync(InputText, candidates);
        LlmTop5FilterResult second = await filter.FilterAsync(InputText, candidates);

        first.UsedFallback.Should().BeTrue();
        second.UsedFallback.Should().BeTrue();
        first.ProposedLinks.Should().Equal(deterministic);
        second.ProposedLinks.Should().Equal(deterministic);
        first.ProposedLinks.Should().Equal(second.ProposedLinks);
        // Побитовый паритет с H+G: фильтр не создаёт целей вне кандидатов,
        // up-map/mentions остаются детерминированными.
        first.ProposedLinks.Should().OnlyContain(p => deterministic.Contains(p));
        first.RejectedOrdinals.Should().BeEmpty();
        first.ParseError.Should().Contain("TimeoutException");
        first.ParseError.Should().Contain("5/5");
        first.RawResponse!.Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().HaveCount(5);
    }

    [Fact]
    public async Task FilterAsync_RelatedIsNullInVerdict_CandidateSavedWithErrorLine()
    {
        IReadOnlyList<Top5Candidate> candidates = BuildCandidates(5);
        var client = Substitute.For<IChatClient, ILlmDiagnostics>();
        client.ExtractAsync<LlmRelatedVerdict>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<LlmRelatedVerdict?>(new LlmRelatedVerdict(null)));

        var filter = CreateFilter(client);

        LlmTop5FilterResult result = await filter.FilterAsync(InputText, candidates);

        result.UsedFallback.Should().BeTrue();
        result.ProposedLinks.Should().Equal(candidates.Select(static c => c.Path));
        result.RejectedOrdinals.Should().BeEmpty();
        result.ParseError.Should().Contain("related");
        result.RawResponse.Should().Contain("\"error\":");
        result.RawResponse.Should().NotContain("\"related\":true").And.NotContain("\"related\":false");
    }

    [Fact]
    public async Task FilterAsync_BrokenJsonFromClient_CandidateSavedWithParseErrorDiagnostics()
    {
        IReadOnlyList<Top5Candidate> candidates = BuildCandidates(5);
        const string brokenJson = "{\"related\": tru";
        const string parseError = "Expected end of string, but instead reached end of data.";

        var client = Substitute.For<IChatClient, ILlmDiagnostics>();
        client.ExtractAsync<LlmRelatedVerdict>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<LlmRelatedVerdict?>(null));

        // Приводим к ILlmDiagnostics для настройки свойств
        var diagnostics = (ILlmDiagnostics)client;
        diagnostics.LastRawResponse.Returns(brokenJson);
        diagnostics.LastParseError.Returns(parseError);

        var filter = CreateFilter(client);

        LlmTop5FilterResult result = await filter.FilterAsync(InputText, candidates);

        result.UsedFallback.Should().BeTrue();
        result.ProposedLinks.Should().Equal(candidates.Select(static c => c.Path));
        result.ParseError.Should().Contain(parseError);
        result.RawResponse.Should().Contain("Expected end of string");
    }

    [Fact]
    public async Task FilterAsync_SingleCandidateTimeout_CandidateSavedByPerCandidateFallback()
    {
        IReadOnlyList<Top5Candidate> candidates = BuildCandidates(5);
        var fakeTime = new ManualTimeProvider();

        var client = Substitute.For<IChatClient, ILlmDiagnostics>();
        client.ExtractAsync<LlmRelatedVerdict>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                string userPrompt = ci.ArgAt<string>(1) ?? string.Empty;
                if (userPrompt.Contains("Note 5", StringComparison.Ordinal))
                {
                    fakeTime.Advance(TimeSpan.FromSeconds(6));
                    ci.Arg<CancellationToken>().ThrowIfCancellationRequested();
                }

                return Task.FromResult<LlmRelatedVerdict?>(new LlmRelatedVerdict(true));
            });

        var filter = new LlmTop5Filter(
            CreateRouter(client),
            fakeTime,
            new LlmTop5FilterOptions(MaxConcurrency: 1, TimeoutSeconds: 5));

        LlmTop5FilterResult result = await filter.FilterAsync(InputText, candidates);

        // Таймаут пятого вызова не выкидывает кандидата: 1–4 → true, 5 → сохранён fallback-ом.
        result.UsedFallback.Should().BeFalse();
        result.ProposedLinks.Should().Equal(candidates.Select(static c => c.Path));
        result.RejectedOrdinals.Should().BeEmpty();
        result.ParseError.Should().Contain("timed out");
        result.ParseError.Should().Contain("ordinal 5");
        result.RawResponse.Should().Contain("\"error\":");
        result.RawResponse.Should().Contain("\"related\":true");
    }

    [Fact]
    public async Task FilterAsync_AllCandidatesExplicitlyRejected_ProposesNothingWithoutFallback()
    {
        IReadOnlyList<Top5Candidate> candidates = BuildCandidates(5);
        IChatClient client = CreateVerdictClient(false);
        var filter = CreateFilter(client);

        LlmTop5FilterResult result = await filter.FilterAsync(InputText, candidates);

        // Явные false по всем кандидатам — это успешные ответы, а не fallback.
        result.UsedFallback.Should().BeFalse();
        result.ProposedLinks.Should().BeEmpty();
        result.RejectedOrdinals.Should().Equal(1, 2, 3, 4, 5);
        result.ParseError.Should().BeNull();
        result.RawResponse.Should().NotContain("\"error\":");
    }

    [Fact]
    public async Task FilterAsync_NoCandidates_MakesNoLlmCalls()
    {
        int calls = 0;
        var client = Substitute.For<IChatClient, ILlmDiagnostics>();
        client.ExtractAsync<LlmRelatedVerdict>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                calls++;
                return Task.FromResult<LlmRelatedVerdict?>(new LlmRelatedVerdict(true));
            });

        var filter = CreateFilter(client);

        LlmTop5FilterResult result = await filter.FilterAsync(InputText, Array.Empty<Top5Candidate>());

        calls.Should().Be(0);
        result.ProposedLinks.Should().BeEmpty();
        result.UsedFallback.Should().BeFalse();
        result.RawResponse.Should().BeNull();
        result.ParseError.Should().BeNull();
        result.PromptTokens.Should().Be(0);
        result.CandidateLines.Should().BeEmpty();
    }

    [Fact]
    public void BuildUserPrompt_SingleCallStaysWithinHardCharBudget_NoYamlNoTags()
    {
        var filter = CreateFilter(CreateVerdictClient(true));
        string longInput = new('я', 1000);
        var candidate = new Top5Candidate(
            Ordinal: 1,
            Path: "notes/candidate-1.md",
            Title: new string('к', 300),
            Text: "---\ntags: [sqlite, wal]\n---\nТранзакции WAL и конкурентный доступ к локальному индексу SQLite." + new string('а', 800));

        string userPrompt = filter.BuildUserPrompt(longInput, candidate);

        filter.SystemPrompt.Length.Should().BeLessThanOrEqualTo(400);
        userPrompt.Length.Should().BeLessThanOrEqualTo(500);

        userPrompt.Should().Contain("Входная заметка:");
        userPrompt.Should().Contain("Заметка-кандидат «");
        userPrompt.Should().Contain("Связана ли она по теме с входной заметкой? Ответ строго JSON.");

        userPrompt.Should().NotContain("---");
        userPrompt.Should().NotContain("tags:");
        userPrompt.Should().NotContain(new string('я', 201));
        userPrompt.Should().NotContain(new string('к', 61));
        userPrompt.Should().Contain("Транзакции WAL");
    }

    [Fact]
    public void BuildCandidateLines_TraceLinesStayCompact()
    {
        var filter = CreateFilter(CreateVerdictClient(true));
        IReadOnlyList<Top5Candidate> candidates = BuildCandidates(5, textLength: 800);

        IReadOnlyList<string> lines = filter.BuildCandidateLines(candidates);

        lines.Should().HaveCount(5);
        lines.Should().OnlyContain(line => line.Length <= 280);
        lines.Should().OnlyContain(line => line.Length >= 150);
        lines[0].Should().StartWith("1. ");
    }

    [Fact]
    public void EmbeddedPromptAndSchema_MatchPerCandidateBinaryContract()
    {
        LlmTop5Filter.DefaultSystemPrompt.Should().Contain("Контрастные двойники");
        LlmTop5Filter.DefaultSystemPrompt.Should().Contain("{\"related\":true} или {\"related\":false}");
        LlmTop5Filter.DefaultSystemPrompt.Should().NotContain("keep");

        LlmTop5Filter.JsonSchema.Should().Contain("\"related\": { \"type\": \"boolean\" }");
        LlmTop5Filter.JsonSchema.Should().Contain("\"required\": [\"related\"]");
        LlmTop5Filter.JsonSchema.Should().Contain("\"additionalProperties\": false");

        LlmTop5Filter.PromptRelativePath.Should().Be("90_Meta/Prompts/linking/filter_top5.md");
    }

    [Fact]
    public void LoadSystemPrompt_WithoutVaultFile_ReturnsEmbeddedPrompt()
    {
        string missingRoot = Path.Combine(Path.GetTempPath(), $"sb-missing-{Guid.NewGuid():N}");

        string prompt = LlmTop5Filter.LoadSystemPrompt(missingRoot);

        prompt.Should().Be(LlmTop5Filter.DefaultSystemPrompt);
    }

    [Fact]
    public async Task FilterAsync_TwoRunsOnDeterministicVerdicts_StabilityJaccardIsOne()
    {
        IReadOnlyList<Top5Candidate> candidates = BuildCandidates(5);
        var client = Substitute.For<IChatClient, ILlmDiagnostics>();
        client.ExtractAsync<LlmRelatedVerdict>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                string userPrompt = ci.ArgAt<string>(1) ?? string.Empty;
                bool related = userPrompt.Contains("Note 1", StringComparison.Ordinal) ||
                               userPrompt.Contains("Note 2", StringComparison.Ordinal) ||
                               userPrompt.Contains("Note 4", StringComparison.Ordinal);
                return Task.FromResult<LlmRelatedVerdict?>(new LlmRelatedVerdict(related));
            });

        var filter = CreateFilter(client);

        LlmTop5FilterResult first = await filter.FilterAsync(InputText, candidates);
        LlmTop5FilterResult second = await filter.FilterAsync(InputText, candidates);

        first.ProposedLinks.Should().Equal(candidates[0].Path, candidates[1].Path, candidates[3].Path);
        first.RejectedOrdinals.Should().Equal(3, 5);
        Jaccard(first.ProposedLinks, second.ProposedLinks).Should().Be(1.0);
    }

    [Fact]
    public async Task FilterAsync_PerCandidateCalls_RespectMaxConcurrency()
    {
        IReadOnlyList<Top5Candidate> candidates = BuildCandidates(5);
        int concurrent = 0;
        int maxConcurrent = 0;
        var sync = new object();

        var client = Substitute.For<IChatClient, ILlmDiagnostics>();
        client.ExtractAsync<LlmRelatedVerdict>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())!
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

                return new LlmRelatedVerdict(true);
            });

        var filter = new LlmTop5Filter(
            CreateRouter(client),
            options: new LlmTop5FilterOptions(MaxConcurrency: 2, TimeoutSeconds: 30));

        LlmTop5FilterResult result = await filter.FilterAsync(InputText, candidates);

        result.ProposedLinks.Should().HaveCount(5);
        result.UsedFallback.Should().BeFalse();
        maxConcurrent.Should().BeGreaterThan(1);
        maxConcurrent.Should().BeLessThanOrEqualTo(2);
    }

    [Fact]
    public async Task FilterBatchAsync_HonoursMaxConcurrencyAcrossAllCandidateCalls()
    {
        IReadOnlyList<Top5Candidate> candidates = BuildCandidates(5);
        int concurrent = 0;
        int maxConcurrent = 0;
        var sync = new object();

        var client = Substitute.For<IChatClient, ILlmDiagnostics>();
        client.ExtractAsync<LlmRelatedVerdict>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())!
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

                return new LlmRelatedVerdict(true);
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
        results.Should().OnlyContain(r => r.ProposedLinks.Count == 5);
        results.Should().OnlyContain(r => !r.UsedFallback);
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

    private static int EstimatePerCallTokens(LlmTop5Filter filter, string userPrompt)
        => (filter.SystemPrompt.Length + 3) / 4
            + (userPrompt.Length + 3) / 4
            + (LlmTop5Filter.JsonSchema.Length + 3) / 4;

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

    private static IChatClient CreateVerdictClient(bool related)
    {
        var client = Substitute.For<IChatClient, ILlmDiagnostics>();
        client.ExtractAsync<LlmRelatedVerdict>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<LlmRelatedVerdict?>(new LlmRelatedVerdict(related)));
        return client;
    }

    private static IChatClient CreateFaultingClient(Exception exception)
    {
        var client = Substitute.For<IChatClient, ILlmDiagnostics>();
        client.ExtractAsync<LlmRelatedVerdict>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<LlmRelatedVerdict?>(exception));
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
