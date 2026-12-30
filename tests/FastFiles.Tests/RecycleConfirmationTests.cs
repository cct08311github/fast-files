using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests;

public sealed class RecycleConfirmationTests
{
    private const string Folder = @"D:\林間", Name = "芽🌱.txt";
    private const long Created = 638_700_000_000_000_000, Written = Created + 300;
    private static readonly FileEntry Row = new(Name, 31, Written, FileAttributes.Archive) { Created = Created };
    private readonly Listing _listing = View();
    private readonly RecycleObservation _original = Observe();

    private static Listing View() => Listing.Create([Row with { Name = "other.txt" }, Row],
        new(SortColumn.Unsorted, false), true, folder: Folder);

    private static RecycleObservation Observe() => new(Folder, Folder + @"\" + Name,
        new(new(17, 18), 0, Written, Written + 1, FileAttributes.Directory, 0, 1) { Created = Created },
        new(new(17, 19), Row.Size, Written, Written + 1, Row.Attributes, 0, 1) { Created = Created },
        @"\Device\HarddiskVolume4", DriveType.Fixed, "NTFS", false, false,
        new Guid("2644add9-7bc5-48c1-9169-67ffccba8cc1"));

    private RecycleConfirmation Prepare(CancellationToken stop = default)
    {
        var question = RecycleConfirmation.Prepare(_listing, [1], _original, stop);
        Assert.NotNull(question);
        return question;
    }

    private static RecycleInput Packet(RecycleInput candidate)
    {
        using var bytes = new MemoryStream(candidate.Encode(), writable: false);
        var packet = RecycleInput.Read(bytes);
        Assert.NotNull(packet);
        return packet;
    }

    private static RecycleObservation Unexpected() => throw new InvalidOperationException("Unexpected inspection");

    private void Spent(RecycleConfirmation question)
    {
        var packet = Packet(question.Candidate);
        Assert.False(question.MatchesOnce(packet, _listing, [1], Unexpected));
        question.Answer(question.Candidate, _listing, [1]);
        Assert.False(question.MatchesOnce(packet, _listing, [1], Unexpected));
        Assert.Null(RecycleConfirmation.Prepare(_listing, [1], _original));
    }

    [Fact]
    public void One_answer_compares_once_and_a_new_observation_needs_its_own_answer()
    {
        var question = Prepare();
        var packet = Packet(question.Candidate);
        Assert.Null(RecycleConfirmation.Prepare(_listing, [1], _original));
        question.Answer(question.Candidate, _listing, [1]);
        Assert.True(question.MatchesOnce(packet, _listing, [1], Observe));
        Spent(question);

        var another = RecycleConfirmation.Prepare(_listing, [1], Observe());
        Assert.NotNull(another);
        another.Answer(question.Candidate, _listing, [1]);
        Assert.False(another.MatchesOnce(packet, _listing, [1], Unexpected));
    }

    [Fact]
    public void An_observation_cannot_be_used_for_both_a_question_and_a_recheck()
    {
        var question = Prepare();
        question.Answer(question.Candidate, _listing, [1]);
        var other = Observe();
        Assert.NotNull(RecycleConfirmation.Prepare(_listing, [1], other));
        Assert.False(question.MatchesOnce(Packet(question.Candidate), _listing, [1], () => other));
        Spent(question);

        var another = RecycleConfirmation.Prepare(_listing, [1], Observe());
        Assert.NotNull(another);
        another.Answer(another.Candidate, _listing, [1]);
        var checkedOnce = Observe();
        Assert.True(another.MatchesOnce(Packet(another.Candidate), _listing, [1], () => checkedOnce));
        Assert.Null(RecycleConfirmation.Prepare(_listing, [1], checkedOnce));
    }

    [Fact]
    public void Missing_evidence_a_veto_or_an_invalid_selection_cannot_issue_a_question()
    {
        Assert.Null(RecycleConfirmation.Prepare(_listing, [1], null));
        Assert.Null(RecycleConfirmation.Prepare(_listing, [1], Observe() with { Elevated = true }));
        Assert.Null(RecycleConfirmation.Prepare(_listing, [1], Observe() with { NoRecycleFiles = null }));
        Assert.Null(RecycleConfirmation.Prepare(_listing.AsEarlier(), [1], Observe()));
        Assert.Null(RecycleConfirmation.Prepare(_listing, [1, 1], Observe()));
        Assert.Null(RecycleConfirmation.Prepare(_listing, [0], Observe()));
        Assert.Null(RecycleConfirmation.Prepare(_listing, [1], _original, new CancellationToken(true)));
        Assert.Null(RecycleConfirmation.Prepare(_listing, [1], _original));
    }

    [Theory]
    [InlineData("declined")]
    [InlineData("withdrawn")]
    [InlineData("cancelled")]
    public void A_late_answer_cannot_revive_a_closed_question(string cause)
    {
        using var stop = new CancellationTokenSource();
        var question = Prepare(stop.Token);
        switch (cause)
        {
            case "declined": question.Answer(null, _listing, [1]); break;
            case "withdrawn": question.Withdraw(); break;
            case "cancelled": stop.Cancel(); break;
            default: throw new ArgumentOutOfRangeException(nameof(cause));
        }
        question.Answer(question.Candidate, _listing, [1]);
        Spent(question);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("refused")]
    [InlineData("wire")]
    [InlineData("other local candidate")]
    [InlineData("other view")]
    [InlineData("other index")]
    [InlineData("duplicate")]
    [InlineData("withdrawn")]
    public void Only_the_original_candidate_in_the_original_view_can_be_accepted(string cause)
    {
        var question = Prepare();
        var candidate = question.Candidate;
        switch (cause)
        {
            case "missing": break;
            case "refused": question.Answer(null, _listing, [1]); break;
            case "wire": question.Answer(Packet(candidate), _listing, [1]); break;
            case "other local candidate":
                question.Answer(RecycleInput.Preflight(_listing, [1], Observe()), _listing, [1]);
                break;
            case "other view": question.Answer(candidate, View(), [1]); break;
            case "other index": question.Answer(candidate, _listing, [0]); break;
            case "duplicate":
                question.Answer(candidate, _listing, [1]);
                question.Answer(candidate, _listing, [1]);
                break;
            case "withdrawn":
                question.Answer(candidate, _listing, [1]);
                question.Withdraw();
                break;
            default: throw new ArgumentOutOfRangeException(nameof(cause));
        }
        Spent(question);
    }

    [Theory]
    [InlineData("missing packet")]
    [InlineData("local instead of wire")]
    [InlineData("different packet")]
    [InlineData("new view")]
    [InlineData("old view")]
    [InlineData("different index")]
    [InlineData("multiple selections")]
    [InlineData("no inspection")]
    public void Changed_inputs_retire_the_answer_before_inspection(string cause)
    {
        var question = Prepare();
        question.Answer(question.Candidate, _listing, [1]);
        RecycleInput? packet = Packet(question.Candidate);
        var listing = _listing;
        int[] indexes = [1];
        Func<RecycleObservation?>? inspect = Unexpected;
        switch (cause)
        {
            case "missing packet": packet = null; break;
            case "local instead of wire": packet = question.Candidate; break;
            case "different packet":
                var other = Observe() with { VolumeId = new Guid("a68b7b34-44c4-47fb-bfd7-ac1d5718fe14") };
                packet = Packet(RecycleInput.Preflight(_listing, [1], other)!);
                break;
            case "new view": listing = View(); break;
            case "old view": listing = _listing.AsEarlier(); break;
            case "different index": indexes[0] = 0; break;
            case "multiple selections": indexes = [1, 0]; break;
            case "no inspection": inspect = null; break;
            default: throw new ArgumentOutOfRangeException(nameof(cause));
        }
        Assert.False(question.MatchesOnce(packet, listing, indexes, inspect));
        Spent(question);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("original snapshot")]
    [InlineData("file")]
    [InlineData("parent")]
    [InlineData("parent time")]
    [InlineData("volume")]
    [InlineData("elevated")]
    [InlineData("policy")]
    [InlineData("device")]
    [InlineData("links")]
    public void Only_a_new_matching_observation_counts_and_failure_is_final(string cause)
    {
        var question = Prepare();
        question.Answer(question.Candidate, _listing, [1]);
        var fresh = Observe();
        RecycleObservation? change = cause switch
        {
            "unknown" => null,
            "original snapshot" => _original,
            "file" => fresh with { File = fresh.File with { Id = new(17, 20) } },
            "parent" => fresh with { Folder = fresh.Folder with { Id = new(17, 21) } },
            "parent time" => fresh with { Folder = fresh.Folder with { Changed = Written + 2 } },
            "volume" => fresh with { VolumeId = new Guid("4444da41-48f8-4c35-883d-8248ec309836") },
            "elevated" => fresh with { Elevated = true },
            "policy" => fresh with { NoRecycleFiles = true },
            "device" => fresh with { Device = @"\Device\HarddiskVolume5" },
            "links" => fresh with { File = fresh.File with { Links = 2 } },
            _ => throw new ArgumentOutOfRangeException(nameof(cause)),
        };
        var calls = 0;
        Assert.False(question.MatchesOnce(Packet(question.Candidate), _listing, [1], () => { calls++; return change; }));
        Assert.Equal(1, calls);
        Spent(question);
    }

    [Theory]
    [InlineData("withdraw")]
    [InlineData("answer again")]
    [InlineData("cancel")]
    [InlineData("change selection")]
    [InlineData("reenter")]
    public void A_change_during_inspection_invalidates_the_outer_comparison_too(string cause)
    {
        using var stop = new CancellationTokenSource();
        var question = Prepare(stop.Token);
        var packet = Packet(question.Candidate);
        question.Answer(question.Candidate, _listing, [1]);
        int[] indexes = [1];
        var calls = 0;
        Assert.False(question.MatchesOnce(packet, _listing, indexes, () =>
        {
            calls++;
            switch (cause)
            {
                case "withdraw": question.Withdraw(); break;
                case "answer again": question.Answer(question.Candidate, _listing, [1]); break;
                case "cancel": stop.Cancel(); break;
                case "change selection": indexes[0] = 0; break;
                case "reenter": Assert.False(question.MatchesOnce(packet, _listing, [1], Unexpected)); break;
                default: throw new ArgumentOutOfRangeException(nameof(cause));
            }
            return Observe();
        }));
        Assert.Equal(1, calls);
        Spent(question);
    }

    [Fact]
    public void Failure_to_observe_is_visible_and_cannot_be_retried()
    {
        var question = Prepare();
        question.Answer(question.Candidate, _listing, [1]);
        Assert.Throws<IOException>(() => question.MatchesOnce(Packet(question.Candidate), _listing, [1],
            () => throw new IOException()));
        Spent(question);
    }

    [Fact]
    public async Task Two_overlapping_checks_invalidate_both_and_only_one_inspects()
    {
        var question = Prepare();
        question.Answer(question.Candidate, _listing, [1]);
        var packet = Packet(question.Candidate);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var stop = TestContext.Current.CancellationToken;
        var first = Task.Run(() => question.MatchesOnce(packet, _listing, [1], () =>
        {
            started.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15), stop)) throw new TimeoutException();
            return Observe();
        }), stop);
        bool second;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), stop);
            second = question.MatchesOnce(packet, _listing, [1], Unexpected);
        }
        finally { release.Set(); }
        Assert.False(await first.WaitAsync(TimeSpan.FromSeconds(10), stop));
        Assert.False(second);
        Spent(question);
    }
}
