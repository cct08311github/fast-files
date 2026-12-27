using System.Buffers.Binary;
using System.Text;
using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class PasteTicketTests
{
    private const string Folder = @"C:\plants", First = "芽.txt", Last = "apple.bin";
    private const int Window = 73;
    private readonly FakeFiles _disk = new();
    private readonly MemoryJournal _journal = new();
    private readonly FileOperations _operations;

    public PasteTicketTests()
    {
        _disk.AddFolder(@"C:\", "plants");
        _disk.AddFile(Folder, First);
        _disk.AddFile(Folder, "not-selected");
        _disk.AddFile(Folder, Last);
        _operations = new FileOperations(_disk, _journal);
    }

    private FileOperations.PasteSelection Capture(OperationKind kind, string last = Last)
    {
        var items = _disk.Choose(Folder, First, last);
        var selection = _operations.CapturePasteSelection(kind, items, default, out var why);
        Assert.Equal(Reason.None, why);
        Assert.NotNull(selection);
        Assert.Equal(0, _disk.OpenHandles);
        return selection;
    }

    private static PasteTicket? Issue(FileOperations.PasteSelection saved, uint before = 51) =>
        PasteTicket.Begin(saved.Kind, saved.Items, Window, before)?.Complete(saved, Window, before);

    [Theory]
    [InlineData("new clipboard")]
    [InlineData("busy clipboard")]
    [InlineData("new window")]
    [InlineData("selection")]
    [InlineData("kind")]
    [InlineData("cancelled")]
    public void Only_the_pending_capture_can_publish_and_only_while_the_original_clipboard_is_unchanged(string cause)
    {
        var original = Capture(OperationKind.Move);
        var request = PasteTicket.Begin(original.Kind, original.Items, Window, 51)!;
        var saved = cause switch
        {
            "selection" => Capture(OperationKind.Move),
            "kind" => _operations.CapturePasteSelection(OperationKind.Copy, original.Items, default, out _)!,
            _ => original,
        };
        if (cause == "cancelled") request.Forget();
        var owner = cause == "new window" ? Window + 1 : Window;
        var sequence = cause switch { "new clipboard" => 52u, "busy clipboard" => 0u, _ => 51u };
        Assert.Null(request.Complete(saved, owner, sequence));
        Assert.Null(request.Complete(original, Window, 51));
        Assert.Empty(_journal.Records);
    }

    [Fact]
    public void A_missing_baseline_or_unconfirmed_selection_never_starts_a_request()
    {
        var saved = Capture(OperationKind.Copy);
        Assert.Null(PasteTicket.Begin(saved.Kind, saved.Items, 0, 51));
        Assert.Null(PasteTicket.Begin(saved.Kind, saved.Items, Window, 0));
        Assert.Null(PasteTicket.Begin(saved.Kind, null, Window, 51));
        Assert.Null(PasteTicket.Begin(OperationKind.Delete, saved.Items, Window, 51));
    }

    [Fact]
    public void A_new_sequence_or_second_seal_invalidates_the_previous_publication()
    {
        var ticket = Issue(Capture(OperationKind.Move))!;
        Assert.True(ticket.Seal(Current(ticket)));
        Assert.False(ticket.Matches(Window, 56));
        Assert.Null(ticket.Take(Current(ticket)));

        var next = Issue(Capture(OperationKind.Copy))!;
        Assert.True(next.Seal(Current(next)));
        Assert.False(next.Seal(Current(next)));
        Assert.Null(next.Take(Current(next)));
    }

    private static PasteTicket.Evidence Current(PasteTicket ticket) => new(Window, 55, 55, ticket.Marker);

    [Fact]
    public void Copy_exports_only_the_actual_selection_and_never_takes_the_action_from_the_clipboard()
    {
        var before = _disk.Snapshot();
        var saved = Capture(OperationKind.Copy);
        var ticket = Issue(saved)!;
        var data = ticket.FileDrop();
        Assert.Equal(20, BinaryPrimitives.ReadInt32LittleEndian(data));
        Assert.Equal(new byte[12], data[4..16]);
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(16)));
        var expected = Folder + "\\" + First + "\0" + Folder + "\\" + Last + "\0\0";
        Assert.Equal(expected, Encoding.Unicode.GetString(data, 20, data.Length - 20));
        data[20] = 0;
        Assert.NotEqual(data, ticket.FileDrop());
        var current = Current(ticket);
        Assert.True(ticket.Seal(current));
        Assert.True(ticket.Matches(Window, current.Sequence));
        Assert.Same(saved, ticket.Take(current));
        Assert.Same(saved, ticket.Take(current));
        Assert.Null(Issue(saved));
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_journal.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Fact]
    public async Task Cut_has_no_file_list_and_only_one_caller_can_take_the_original_selection()
    {
        var before = _disk.Snapshot();
        var saved = Capture(OperationKind.Move);
        var ticket = Issue(saved)!;
        Assert.Empty(ticket.FileDrop());
        var current = Current(ticket);
        Assert.True(ticket.Seal(current));
        var requests = Enumerable.Range(0, 32).Select(_ => Task.Run(() => ticket.Take(current)));
        var results = await Task.WhenAll(requests);
        Assert.Same(saved, Assert.Single(results, item => item is not null));
        Assert.False(ticket.Matches(Window, current.Sequence));
        Assert.Null(ticket.Take(current));
        Assert.Null(Issue(saved));
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_journal.Records);
    }

    [Theory]
    [InlineData("old.txt.")]
    [InlineData("name ")]
    [InlineData("NUL")]
    [InlineData("abc\u202e.txt")]
    [InlineData("a?b")]
    public void A_single_unsafe_name_cancels_the_entire_export(string name)
    {
        _disk.AddFile(Folder, name);
        Assert.Null(Issue(Capture(OperationKind.Copy, name)));
        Assert.Empty(_journal.Records);
    }

    [Fact]
    public void A_path_that_may_be_truncated_refuses_the_whole_export()
    {
        var longest = new string('p', 259 - Folder.Length - 1);
        _disk.AddFile(Folder, longest);
        _disk.AddFile(Folder, longest + "p");
        Assert.NotNull(Issue(Capture(OperationKind.Copy, longest)));
        Assert.Null(Issue(Capture(OperationKind.Copy, longest + "p")));
    }

    [Fact]
    public void Links_are_never_published_as_paths()
    {
        var item = _disk.Find(Folder + "\\" + Last)!;
        item.Attributes |= FileAttributes.ReparsePoint;
        item.Tag = 0xA000_000C;
        Assert.Null(Issue(Capture(OperationKind.Copy)));
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("unknown owner")]
    [InlineData("changed")]
    [InlineData("in progress")]
    [InlineData("no sequence")]
    [InlineData("another marker")]
    [InlineData("empty marker")]
    [InlineData("read failure")]
    public void A_failed_check_permanently_rejects_even_a_replay_of_the_original(string failure)
    {
        var ticket = Issue(Capture(OperationKind.Copy))!;
        var current = Current(ticket);
        Assert.True(ticket.Seal(current));
        var observed = failure switch
        {
            "owner" => current with { Owner = Window + 1 },
            "unknown owner" => current with { Owner = 0 },
            "changed" => current with { Sequence = 57, Closed = 57 },
            "in progress" => current with { Closed = 56 },
            "no sequence" => current with { Sequence = 0, Closed = 0 },
            "another marker" => current with { Marker = Guid.NewGuid() },
            "empty marker" => current with { Marker = Guid.Empty },
            _ => default,
        };
        Assert.Null(ticket.Take(observed));
        Assert.False(ticket.Matches(Window, current.Sequence));
        Assert.Null(ticket.Take(current));
        Assert.False(ticket.Seal(current));
        Assert.Empty(_journal.Records);
    }

    [Theory]
    [InlineData(56, 55, 55)]
    [InlineData(55, 55, 55)]
    [InlineData(51, 0, 0)]
    [InlineData(51, 55, 56)]
    public void Failed_publication_cannot_be_retried(int prior, int observed, int closed)
    {
        var ticket = Issue(Capture(OperationKind.Move), (uint)prior)!;
        var current = Current(ticket);
        Assert.False(ticket.Seal(current with { Sequence = (uint)observed, Closed = (uint)closed }));
        Assert.False(ticket.Seal(current));
        Assert.Null(ticket.Take(current));
    }

    [Fact]
    public void An_old_window_marker_or_a_new_selection_cannot_rearm_a_cut()
    {
        var first = Issue(Capture(OperationKind.Move))!;
        var second = Issue(Capture(OperationKind.Move))!;
        Assert.NotEqual(first.Marker, second.Marker);
        Assert.True(first.Seal(Current(first)));
        first.Forget();
        Assert.Null(first.Take(Current(first)));
        Assert.False(second.Seal(Current(first)));
        Assert.Null(second.Take(Current(second)));
    }

    [Fact]
    public void An_unpublished_ticket_grants_nothing()
    {
        var ticket = Issue(Capture(OperationKind.Move))!;
        Assert.Null(ticket.Take(Current(ticket)));
        Assert.False(ticket.Seal(Current(ticket)));
    }
}
