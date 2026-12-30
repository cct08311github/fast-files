using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

// A clipboard in memory. A successful Send transfers ownership immediately, even if a later step fails.
public sealed class ClipboardPublicationTests
{
    private const int Window = 71;
    private const uint Marker = 0xC001, Effect = 0xC002, Paths = 15;

    private sealed class Board(string? fault = null) : PasteTicket.IClipboard
    {
        public string? Fault = fault;
        public uint Sequence { get; set; } = 20;
        public nint Owner { get; set; }
        public int Count => Data.Count;
        public readonly Dictionary<uint, byte[]> Data = [];
        public readonly Dictionary<nint, byte[]> Ours = [];
        public readonly List<nint> Freed = [];
        public int InvalidFrees;
        public int Opens, Empties, Closes, Allocations, Sends, Checks;
        public bool Opened;
        public Action<string>? At;

        private bool Pass(string point)
        {
            At?.Invoke(point);
            if (Fault == "throw " + point) throw new IOException();
            return Fault != point;
        }

        public uint Register(string name) => name switch
        {
            "FastFiles.PaneSelection.1" => Marker,
            "Preferred DropEffect" => Effect,
            _ => 0,
        };

        public nint Allocate(ReadOnlySpan<byte> value)
        {
            if (!Pass("allocate" + ++Allocations)) return 0;
            Ours.Add(Allocations, value.ToArray());
            return Allocations;
        }

        public void Free(nint block)
        {
            Freed.Add(block);
            if (!Ours.Remove(block)) InvalidFrees++;
        }

        public bool Open(nint owner)
        {
            Opens++;
            return Opened = owner == Window && Pass("open");
        }

        public bool Empty()
        {
            Empties++;
            if (!Opened || !Pass("empty")) return false;
            Data.Clear();
            Sequence++;
            Owner = Window;
            At?.Invoke("emptied");
            return true;
        }

        public bool Send(uint format, nint block)
        {
            if (!Opened || !Pass("send" + ++Sends)) return false;
            Data.Add(format, Ours[block]);
            Ours.Remove(block);
            Sequence++;
            At?.Invoke("sent" + Sends);
            return true;
        }

        public bool Check(uint format, ReadOnlySpan<byte> value) =>
            Opened && Pass("check" + ++Checks) && Data.TryGetValue(format, out var data) && value.SequenceEqual(data);

        public bool Close()
        {
            Closes++;
            Opened = false;
            return Pass("close");
        }
    }

    private static PasteTicket NewTicket(OperationKind kind = OperationKind.Copy)
    {
        const string folder = @"C:\plants";
        var disk = new FakeFiles();
        disk.AddFolder(@"C:\", "plants");
        disk.AddFile(folder, "pear.txt");
        var items = disk.Choose(folder, "pear.txt");
        var request = PasteTicket.Begin(kind, items, Window, 20)!;
        var engine = new FileOperations(disk, new MemoryJournal());
        var saved = engine.CapturePasteSelection(kind, items, default, out _)!;
        return request.Complete(saved, Window, 20)!;
    }

    [Theory]
    [InlineData("throw allocate1", 0, 0, 0, 0)]
    [InlineData("throw allocate2", 0, 0, 0, 1)]
    [InlineData("throw allocate3", 0, 0, 0, 2)]
    [InlineData("throw open", 1, 0, 0, 3)]
    [InlineData("allocate1", 0, 0, 0, 0)]
    [InlineData("allocate2", 0, 0, 0, 1)]
    [InlineData("allocate3", 0, 0, 0, 2)]
    [InlineData("open", 1, 0, 0, 3)]
    [InlineData("empty", 1, 1, 1, 3)]
    public void A_refusal_before_clearing_keeps_the_previous_data(string fault, int opens, int empties, int closes, int freed)
    {
        var board = new Board(fault);
        board.Data.Add(99, [9]);
        var ticket = NewTicket();
        Assert.Equal(ClipboardPublication.Unchanged, ticket.Publish(board));
        Assert.Equal((opens, empties, closes), (board.Opens, board.Empties, board.Closes));
        Assert.Equal(99u, Assert.Single(board.Data).Key);
        Assert.Equal(Enumerable.Range(1, freed).Select(i => (nint)i), board.Freed);
        Assert.Empty(board.Ours);
        Assert.Equal(0, board.InvalidFrees);
        Assert.Null(ticket.Read(board, Window));
        Assert.Equal(opens, board.Opens);
    }

    [Theory]
    [InlineData("send1", 0)]
    [InlineData("send2", 1)]
    [InlineData("send3", 2)]
    [InlineData("check1", 3)]
    [InlineData("check2", 3)]
    [InlineData("check3", 3)]
    [InlineData("close", 3)]
    [InlineData("throw empty", 0)]
    [InlineData("throw send2", 1)]
    [InlineData("throw check3", 3)]
    [InlineData("throw close", 3)]
    public void After_empty_never_assume_the_old_or_new_contents_are_safe(string fault, int transferred)
    {
        var board = new Board(fault);
        var ticket = NewTicket();
        Assert.Equal(ClipboardPublication.Unconfirmed, ticket.Publish(board));
        Assert.Equal((1, 1, 1), (board.Opens, board.Empties, board.Closes));
        Assert.False(board.Opened);
        Assert.Equal(new[] { Marker, Effect, Paths }.Take(transferred), board.Data.Keys);
        Assert.Equal(Enumerable.Range(transferred + 1, 3 - transferred).Select(i => (nint)i), board.Freed);
        Assert.Empty(board.Ours);
        Assert.Equal(0, board.InvalidFrees);
        Assert.Null(ticket.Read(board, Window));
        Assert.Equal(ClipboardPublication.Unchanged, ticket.Publish(board));
        Assert.Equal(1, board.Opens);
    }

    [Theory]
    [InlineData("open", ClipboardPublication.Unchanged, 0)]
    [InlineData("emptied", ClipboardPublication.Unconfirmed, 0)]
    [InlineData("sent1", ClipboardPublication.Unconfirmed, 1)]
    [InlineData("close", ClipboardPublication.Unconfirmed, 3)]
    public void Reentrancy_cannot_issue_two_publications_or_continue_a_cancelled_one(string when,
        ClipboardPublication expected, int sent)
    {
        var board = new Board();
        var ticket = NewTicket();
        ClipboardPublication? nested = null;
        board.At = step =>
        {
            if (step != when) return;
            board.At = null;
            nested = ticket.Publish(board);
        };
        Assert.Equal(expected, ticket.Publish(board));
        Assert.Equal(ClipboardPublication.Unchanged, nested);
        Assert.Equal(sent, board.Sends);
        Assert.Equal((1, 1), (board.Opens, board.Closes));
        Assert.Equal(when == "open" ? 0 : 1, board.Empties);
        Assert.Empty(board.Ours);
        Assert.Equal(0, board.InvalidFrees);
        Assert.Null(ticket.Read(board, Window));
    }

    [Theory]
    [InlineData("open", ClipboardPublication.Unchanged)]
    [InlineData("emptied", ClipboardPublication.Unconfirmed)]
    [InlineData("sent1", ClipboardPublication.Unconfirmed)]
    [InlineData("check1", ClipboardPublication.Unconfirmed)]
    [InlineData("close", ClipboardPublication.Unconfirmed)]
    public void A_foreign_change_is_never_cleared_or_restored(string when, ClipboardPublication expected)
    {
        var board = new Board();
        var ticket = NewTicket();
        board.At = step =>
        {
            if (step != when) return;
            board.Sequence++;
            if (step is "emptied" or "sent1") board.Owner = Window + 1;
            board.Data.Clear();
            board.Data.Add(88, [8]);
        };
        Assert.Equal(expected, ticket.Publish(board));
        Assert.Equal(88u, Assert.Single(board.Data).Key);
        Assert.Equal((1, 1), (board.Opens, board.Closes));
        Assert.Equal(when == "open" ? 0 : 1, board.Empties);
        Assert.Empty(board.Ours);
        Assert.Equal(0, board.InvalidFrees);
        Assert.Null(ticket.Read(board, Window));
    }

    [Fact]
    public void Even_a_busy_clipboard_invalidates_the_cut_without_retrying()
    {
        var board = new Board();
        var ticket = NewTicket(OperationKind.Move);
        Assert.Equal(ClipboardPublication.Published, ticket.Publish(board));
        board.Fault = "open";
        Assert.Null(ticket.Read(board, Window));
        board.Fault = null;
        Assert.Null(ticket.Read(board, Window));
        Assert.Equal((2, 1, 1), (board.Opens, board.Empties, board.Closes));
        Assert.Empty(board.Ours);
        Assert.Equal(0, board.InvalidFrees);
        Assert.Single(board.Data);
    }

    [Theory]
    [InlineData(OperationKind.Copy)]
    [InlineData(OperationKind.Move)]
    public void A_confirmed_publication_transfers_only_the_intended_formats(OperationKind kind)
    {
        var board = new Board();
        var ticket = NewTicket(kind);
        Assert.Equal(ClipboardPublication.Published, ticket.Publish(board));
        Assert.Empty(board.Ours);
        Assert.Equal(0, board.InvalidFrees);
        Assert.Empty(board.Freed);
        Assert.Equal(ticket.Marker.ToByteArray(), board.Data[Marker]);
        if (kind == OperationKind.Copy)
        {
            Assert.Equal(new byte[] { 1, 0, 0, 0 }, board.Data[Effect]);
            Assert.Equal(ticket.FileDrop(), board.Data[Paths]);
        }
        else Assert.Single(board.Data);
        Assert.Equal(kind, ticket.Read(board, Window)!.Kind);
        if (kind == OperationKind.Move) Assert.Null(ticket.Read(board, Window));
        else
        {
            board.Data[Paths][20] ^= 1;
            Assert.Null(ticket.Read(board, Window));
            board.Data[Paths][20] ^= 1;
            Assert.Null(ticket.Read(board, Window));
        }
        Assert.Equal(1, board.Empties);
        Assert.Equal(board.Opens, board.Closes);
    }

    [Fact]
    public void TheTestBoardDetectsAnInvalidFreeEvenInsideAnExceptionHandler()
    {
        var board = new Board();
        var first = board.Allocate([1]);
        var second = board.Allocate([2]);
        Assert.True(board.Open(Window));
        Assert.True(board.Send(Marker, first));
        Assert.True(board.Close());
        board.Free(second);
        Assert.Equal(0, board.InvalidFrees);
        board.Free(second);
        board.Free(first);
        Assert.Equal(2, board.InvalidFrees);
    }

    [Theory]
    [InlineData("allocate1", ClipboardPublication.Unchanged, 0)]
    [InlineData("open", ClipboardPublication.Unchanged, 0)]
    [InlineData("empty", ClipboardPublication.Unchanged, 0)]
    [InlineData("send1", ClipboardPublication.Unconfirmed, 0)]
    [InlineData("check1", ClipboardPublication.Unconfirmed, 1)]
    [InlineData("close", ClipboardPublication.Unconfirmed, 1)]
    [InlineData("throw send1", ClipboardPublication.Unconfirmed, 0)]
    [InlineData("throw close", ClipboardPublication.Unconfirmed, 1)]
    public void FailedCutsNeverConveyFilesAndCannotBePasted(string fault, ClipboardPublication result, int sent)
    {
        var board = new Board(fault);
        var ticket = NewTicket(OperationKind.Move);
        Assert.Equal(result, ticket.Publish(board));
        Assert.Equal(sent, board.Data.Count);
        if (sent > 0) Assert.Equal(ticket.Marker.ToByteArray(), board.Data[Marker]);
        Assert.Empty(board.Ours);
        Assert.Equal(0, board.InvalidFrees);
        Assert.False(board.Opened);
        board.Fault = null;
        Assert.Null(ticket.Read(board, Window));
        Assert.Equal(ClipboardPublication.Unchanged, ticket.Publish(board));
        Assert.Equal(fault == "allocate1" ? 0 : 1, board.Opens);
    }

    [Theory]
    [InlineData(OperationKind.Copy)]
    [InlineData(OperationKind.Move)]
    public void AFailedReadRetiresTheTicketEvenIfTheOriginalStateReturns(OperationKind kind)
    {
        foreach (var fault in new[] { "sequence", "owner", "marker", "throw open", "throw read", "throw close",
            "check", "close", "new sequence on close", "new owner on close" })
        {
            var board = new Board();
            var ticket = NewTicket(kind);
            Assert.Equal(ClipboardPublication.Published, ticket.Publish(board));
            var sequence = board.Sequence;
            var check = "check" + (board.Checks + 1);
            switch (fault)
            {
                case "sequence": board.Sequence++; break;
                case "owner": board.Owner++; break;
                case "marker": board.Data[Marker][0] ^= 1; break;
                case "check": board.Fault = check; break;
                case "throw read": board.Fault = "throw " + check; break;
                case "new sequence on close": board.At = p => { if (p == "close") board.Sequence++; }; break;
                case "new owner on close": board.At = p => { if (p == "close") board.Owner++; }; break;
                default: board.Fault = fault; break;
            }
            Assert.Null(ticket.Read(board, Window));
            Assert.Equal(fault is "sequence" or "owner" ? 1 : 2, board.Opens);
            Assert.False(board.Opened);
            board.Sequence = sequence;
            board.Owner = Window;
            board.Data[Marker] = ticket.Marker.ToByteArray();
            board.Fault = null;
            board.At = null;
            var opened = board.Opens;
            Assert.Null(ticket.Read(board, Window));
            Assert.Equal(opened, board.Opens);
            Assert.Empty(board.Ours);
            Assert.Equal(0, board.InvalidFrees);
            Assert.Equal(1, board.Empties);
        }
    }
}
