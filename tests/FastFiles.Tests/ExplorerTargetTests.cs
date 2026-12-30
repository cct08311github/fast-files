using FastFiles.App;
using Xunit;

namespace FastFiles.Tests;

public sealed unsafe class ExplorerTargetTests
{
    private static byte[] Token(nint data) => BitConverter.GetBytes((long)data);

    private static readonly DropPoint Here = new(-217, 906);

    [Fact]
    public void OnlyAdvertiseCopyAndNeverReportCompletionBeforeConfirmation()
    {
        for (uint effects = 0; effects < 8; effects++)
        for (uint keys = 0; keys < 64; keys++)
        {
            var received = new List<byte[]?>();
            var reads = 0;
            var hover = new List<DropPoint>();
            var endpoint = new ExplorerTarget(() => new DropVisit(p => { hover.Add(p); return true; }, received.Add), _ => { },
                data => { reads++; return Token(data); });
            var copy = effects is 1 or 3 or 5 or 7 && keys is 0 or 1 or 8 or 9;
            var effect = effects | 0x80000000;
            Assert.Equal(0, endpoint.DragEnter(21, keys, Here, &effect));
            Assert.Equal(copy ? 1u : 0u, effect);
            effect = effects;
            Assert.Equal(0, endpoint.DragOver(keys, Here, &effect));
            Assert.Equal(copy ? 1u : 0u, effect);
            Assert.Empty(received);
            Assert.Equal(0, reads);
            effect = effects;
            Assert.Equal(0, endpoint.Drop(22, keys & ~1u, Here, &effect));
            Assert.Equal(0u, effect);
            if (copy) Assert.Equal(Token(22), Assert.Single(received));
            else Assert.Empty(received);
            if ((effects & 1) == 0) Assert.Empty(hover);
            else if (copy) Assert.Equal([Here, Here, Here, Here], hover);
            else Assert.Equal([Here, Here, Here], hover);
            effect = 7;
            Assert.Equal(0, endpoint.Drop(23, 0, Here, &effect));
            Assert.Equal(0u, effect);
            Assert.Equal(copy ? 1 : 0, received.Count);
            Assert.Equal(copy ? 1 : 0, reads);
        }
    }

    [Theory]
    [InlineData("leave")]
    [InlineData("stale")]
    [InlineData("exit")]
    [InlineData("retire")]
    [InlineData("outside")]
    [InlineData("no effect")]
    [InlineData("null item")]
    [InlineData("shift")]
    [InlineData("move")]
    [InlineData("control shift")]
    [InlineData("right")]
    [InlineData("alt")]
    [InlineData("over")]
    [InlineData("no data")]
    [InlineData("no visit")]
    public void NoWriteRequestAfterCancellationOrAChangeOfIntent(string reason)
    {
        var current = true;
        var calls = 0;
        var target = new ExplorerTarget(() => reason == "no visit" ? null :
            new DropVisit(point => point == Here && current, _ => calls++), _ => { }, Token);
        uint effect = 7;
        var zero = reason == "no data";
        var status = target.DragEnter(zero ? 0 : 1, 1, Here, &effect);
        Assert.Equal(zero, status < 0);
        Assert.Equal(zero || reason == "no visit" ? 0u : 1u, effect);
        switch (reason)
        {
            case "leave": Assert.Equal(0, target.DragLeave()); break;
            case "stale": current = false; break;
            case "retire": target.Retire(); target.Retire(); break;
            case "exit":
            case "over":
                effect = reason == "exit" ? 7u : 2u;
                Assert.Equal(0, target.DragOver(1, reason == "exit" ? default : Here, &effect));
                Assert.Equal(0u, effect);
                break;
        }
        uint keys = reason switch { "shift" => 4, "control shift" => 12, "right" => 2, "alt" => 32, _ => 0 };
        effect = reason == "move" ? 2u : 7u;
        status = target.Drop(reason == "null item" ? 0 : 1, keys, reason == "outside" ? default : Here,
            reason == "no effect" ? null : &effect);
        if (reason != "no effect") Assert.Equal(0u, effect);
        Assert.Equal(reason is "no effect" or "null item", status < 0);
        current = true;
        effect = 7;
        Assert.Equal(0, target.Drop(1, 0, Here, &effect));
        Assert.Equal(0u, effect);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("entry")]
    [InlineData("hover")]
    [InlineData("receive")]
    public void ProviderAndReportingFailuresCannotCrossTheNativeBoundary(string where)
    {
        var errors = 0;
        var receives = 0;
        var target = new ExplorerTarget(() =>
        {
            if (where == "entry") throw new IOException();
            return new DropVisit(_ => where != "hover" ? true : throw new IOException(), _ =>
            {
                receives++;
                throw new IOException();
            });
        }, _ => { errors++; throw new InvalidOperationException(); }, Token);
        uint effect = 3;
        var entry = target.DragEnter(1, 1, Here, &effect);
        Assert.Equal(where == "receive", entry == 0);
        Assert.Equal(where == "receive" ? 1u : 0u, effect);
        effect = 3;
        Assert.Equal(where == "receive", target.Drop(1, 0, Here, &effect) < 0);
        Assert.Equal(0u, effect);
        effect = 3;
        Assert.Equal(0, target.Drop(1, 0, Here, &effect));
        Assert.Equal(0u, effect);
        Assert.Equal(1, errors);
        Assert.Equal(where == "receive" ? 1 : 0, receives);
    }

    [Theory]
    [InlineData("entry")]
    [InlineData("over")]
    [InlineData("drop")]
    [InlineData("receive")]
    [InlineData("retire")]
    public void NestedCallsCannotIssueAnotherRequest(string where)
    {
        ExplorerTarget? target = null;
        var calls = 0;
        var nested = false;
        var step = "entry";
        target = new ExplorerTarget(() => new DropVisit(_ =>
        {
            if (where == step) Interrupt();
            if (where == "retire") target!.Retire();
            return true;
        }, _ => { calls++; if (where == "receive") Interrupt(); }), _ => { }, Token);
        uint effect = 7;
        Assert.Equal(0, target.DragEnter(1, 1, Here, &effect));
        step = "over";
        effect = 7;
        Assert.Equal(0, target.DragOver(1, Here, &effect));
        step = "drop";
        effect = 7;
        Assert.Equal(0, target.Drop(1, 0, Here, &effect));
        Assert.Equal(0u, effect);
        Assert.Equal(where == "receive" ? 1 : 0, calls);
        Assert.Equal(where != "retire", nested);

        void Interrupt()
        {
            uint extra = 7;
            nested = target!.Drop(2, 0, Here, &extra) < 0 && extra == 0;
        }
    }

    [Theory]
    [InlineData("begin", "nested")]
    [InlineData("begin", "retire")]
    [InlineData("begin", "other thread")]
    [InlineData("hover", "other thread")]
    [InlineData("receive", "other thread")]
    [InlineData("receive", "retire")]
    public void InterruptingACallbackCannotContinueTheVisit(string phase, string action)
    {
        ExplorerTarget? target = null;
        var attempted = false;
        var handled = false;
        var errors = 0;
        var calls = 0;
        target = new ExplorerTarget(() =>
        {
            Interrupt("begin");
            return new DropVisit(_ => { Interrupt("hover"); return true; }, _ => { calls++; Interrupt("receive"); });
        }, _ => errors++, Token);
        uint effect = 7;
        Assert.Equal(0, target.DragEnter(1, 1, Here, &effect));
        Assert.Equal(phase == "receive" ? 1u : 0u, effect);
        for (var i = 0; i < 2; i++)
        {
            effect = 7;
            Assert.Equal(0, target.Drop(1, 0, Here, &effect));
            Assert.Equal(0u, effect);
        }
        Assert.True(attempted && handled);
        Assert.Equal(phase == "receive" ? 1 : 0, calls);
        Assert.Equal(0, errors);
        if (action == "retire")
        {
            effect = 7;
            Assert.Equal(0, target.DragEnter(1, 1, Here, &effect));
            Assert.Equal(0u, effect);
        }

        void Interrupt(string now)
        {
            if (attempted || phase != now) return;
            attempted = true;
            if (action == "retire") { target!.Retire(); handled = true; return; }
            if (action == "nested") { TryEnter(); return; }
            var thread = new Thread(TryEnter) { IsBackground = true };
            thread.Start();
            if (!thread.Join(TimeSpan.FromSeconds(5))) throw new TimeoutException();
        }

        void TryEnter()
        {
            uint local = 7;
            handled = target!.DragEnter(2, 1, Here, &local) < 0 && local == 0;
        }
    }

    private sealed class Clock : TimeProvider
    {
        internal long Milliseconds { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }

    [Theory]
    [InlineData("normal")]
    [InlineData("limit")]
    [InlineData("late")]
    [InlineData("empty")]
    [InlineData("provider error")]
    [InlineData("new view")]
    [InlineData("retire")]
    [InlineData("nested")]
    [InlineData("nested enter")]
    [InlineData("nested drop")]
    [InlineData("nested over")]
    [InlineData("foreign")]
    [InlineData("last check")]
    public void OnlyAnUninterruptedReadCanHandOffBytes(string action)
    {
        var clock = new Clock();
        var stillHere = true;
        var reads = 0;
        var errors = 0;
        var stopped = false;
        var replies = new List<byte[]?>();
        ExplorerTarget? target = null;
        target = new ExplorerTarget(() => new DropVisit(point =>
        {
            if (action == "last check" && reads != 0) target!.Retire();
            return point == Here && stillHere;
        }, replies.Add), _ => errors++, data =>
        {
            reads++;
            switch (action)
            {
                case "limit": clock.Milliseconds += 2000; break;
                case "late": clock.Milliseconds += 2001; break;
                case "empty": return null;
                case "provider error": throw new IOException();
                case "new view": stillHere = false; break;
                case "retire": target!.Retire(); break;
                case "nested": Cancel(); break;
                case "nested enter":
                case "nested drop":
                case "nested over":
                    uint local = 7;
                    var hr = action switch
                    {
                        "nested enter" => target!.DragEnter(10, 1, Here, &local),
                        "nested drop" => target!.Drop(10, 0, Here, &local),
                        _ => target!.DragOver(1, Here, &local),
                    };
                    stopped = hr < 0 && local == 0;
                    break;
                case "foreign":
                    var thread = new Thread(Cancel) { IsBackground = true };
                    thread.Start();
                    if (!thread.Join(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                    break;
            }
            return Token(data);
        }, clock);
        uint effect = 7;
        Assert.Equal(0, target.DragEnter(4, 1, Here, &effect));
        Assert.Equal(1u, effect);
        Assert.Equal(0, reads);
        Assert.Equal(action == "provider error", target.Drop(8, 0, Here, &effect) < 0);
        Assert.Equal(0u, effect);
        Assert.Equal(action == "provider error" ? 1 : 0, errors);
        Assert.Equal(action is "nested" or "nested enter" or "nested drop" or "nested over" or "foreign", stopped);
        if (action is "normal" or "limit") Assert.Equal(Token(8), Assert.Single(replies));
        else if (action is "empty" or "late") Assert.Null(Assert.Single(replies));
        else Assert.Empty(replies);
        effect = 7;
        Assert.Equal(0, target.Drop(9, 0, Here, &effect));
        Assert.Equal(0u, effect);
        Assert.Equal(1, reads);

        void Cancel() => stopped = target!.DragLeave() < 0;
    }

    [Theory]
    [InlineData("leave")]
    [InlineData("stale")]
    [InlineData("drop")]
    [InlineData("retire")]
    [InlineData("entry throws")]
    [InlineData("hover throws")]
    [InlineData("receive throws")]
    [InlineData("foreign")]
    [InlineData("nested")]
    public void EveryWayAVisitEndsIsToldExactlyOnce(string how)
    {
        var log = new List<string>();
        var current = true;
        var throws = false;
        var errors = new List<Exception>();
        var early = false;
        ExplorerTarget? target = null;
        target = new ExplorerTarget(() => new DropVisit(_ =>
        {
            if (throws) throw new IOException();
            return current;
        }, _ =>
        {
            log.Add("review");
            if (how == "receive throws") throw new IOException();
        }, () => log.Add("ended")), errors.Add, data =>
        {
            if (how == "nested") { uint extra = 7; target!.DragOver(1, Here, &extra); }
            early |= log.Contains("ended");
            return Token(data);
        });
        if (how == "entry throws") throws = true;
        uint effect = 7;
        target.DragEnter(1, 1, Here, &effect);
        switch (how)
        {
            case "leave": target.DragLeave(); break;
            case "stale": current = false; effect = 7; target.DragOver(1, Here, &effect); break;
            case "drop" or "receive throws" or "nested": effect = 7; target.Drop(1, 0, Here, &effect); break;
            case "retire": target.Retire(); break;
            case "hover throws": throws = true; effect = 7; target.DragOver(1, Here, &effect); break;
            case "foreign":
                var thread = new Thread(() => target.DragLeave()) { IsBackground = true };
                thread.Start();
                Assert.True(thread.Join(TimeSpan.FromSeconds(5)));
                Assert.Empty(log);
                effect = 7;
                target.DragOver(1, Here, &effect);
                break;
        }
        // A later call, a second retirement or a leave says nothing more.
        target.DragLeave();
        target.Retire();
        target.Retire();
        Assert.False(early);
        if (how is "entry throws" or "hover throws" or "receive throws") Assert.IsType<IOException>(Assert.Single(errors));
        else Assert.Empty(errors);
        Assert.Equal(how is "drop" or "receive throws" ? ["review", "ended"] : ["ended"], log);
    }

    [Theory]
    [InlineData("review")]
    [InlineData("hover")]
    [InlineData("entry")]
    public void ARetirementInsideACallbackIsToldAfterTheCallEnds(string where)
    {
        var log = new List<string>();
        var errors = new List<Exception>();
        // How much had been told when each callback was about to return.
        var told = new List<int>();
        ExplorerTarget? target = null;
        target = new ExplorerTarget(() =>
        {
            if (where == "entry") target!.Retire();
            return new DropVisit(_ =>
            {
                if (where == "hover") target!.Retire();
                told.Add(log.Count);
                return true;
            }, _ =>
            {
                target!.Retire();
                told.Add(log.Count);
                log.Add("review");
            }, () => log.Add("ended"));
        }, errors.Add, Token);
        uint effect = 7;
        target.DragEnter(1, 1, Here, &effect);
        effect = 7;
        target.Drop(1, 0, Here, &effect);
        Assert.Empty(errors);
        // Nothing is said while a callback that retired the target is still running.
        Assert.All(told, n => Assert.Equal(0, n));
        if (where != "entry") Assert.NotEmpty(told);
        Assert.Equal(where == "review" ? ["review", "ended"] : ["ended"], log);
    }

    [Fact]
    public void AnEntryEndsTheEarlierVisitBeforeTheNextBeginsAndTheEndMayCallBackIn()
    {
        var log = new List<string>();
        var visits = 0;
        var errors = new List<Exception>();
        var inner = new List<int>();
        ExplorerTarget? target = null;
        target = new ExplorerTarget(() =>
        {
            var number = ++visits;
            log.Add($"begin {number}");
            return new DropVisit(_ => true, _ => { }, () =>
            {
                log.Add($"end {number}");
                if (number != 2) return;
                // Not nested any more: a call from here is an ordinary one.
                uint inside = 7;
                inner.Add(target!.DragOver(1, Here, &inside));
            });
        }, errors.Add, Token);
        uint effect = 7;
        target.DragEnter(1, 1, Here, &effect);
        effect = 7;
        target.DragEnter(1, 1, Here, &effect);
        Assert.Equal(1u, effect);
        Assert.Equal(["begin 1", "end 1", "begin 2"], log);
        Assert.Equal(0, target.DragLeave());
        Assert.Equal([0], inner);
        Assert.Empty(errors);
        Assert.Equal(["begin 1", "end 1", "begin 2", "end 2"], log);
    }

    [Theory]
    [InlineData("leave")]
    [InlineData("drop")]
    [InlineData("retire")]
    public void AFailingEndIsReportedAndChangesNothingElse(string how)
    {
        var errors = 0;
        var received = 0;
        var target = new ExplorerTarget(() => new DropVisit(_ => true, _ => received++, () => throw new IOException()),
            _ => { errors++; throw new InvalidOperationException(); }, Token);
        uint effect = 7;
        Assert.Equal(0, target.DragEnter(1, 1, Here, &effect));
        Assert.Equal(1u, effect);
        effect = 7;
        if (how == "leave") Assert.Equal(0, target.DragLeave());
        else if (how == "drop") Assert.Equal(0, target.Drop(1, 0, Here, &effect));
        else target.Retire();
        Assert.Equal(how == "drop" ? 1 : 0, received);
        Assert.Equal(1, errors);
        effect = 7;
        Assert.Equal(0, target.Drop(1, 0, Here, &effect));
        Assert.Equal(0u, effect);
        Assert.Equal(1, errors);
    }

    [Fact]
    public void AnotherThreadCannotObserveOrContinueTheVisit()
    {
        var calls = 0;
        var target = new ExplorerTarget(() => new DropVisit(_ => true, _ => calls++), _ => { }, Token);
        uint effect = 3;
        Assert.Equal(0, target.DragEnter(1, 1, Here, &effect));
        var refused = false;
        var other = new Thread(() =>
        {
            uint foreign = 3;
            refused = target.Drop(1, 0, Here, &foreign) < 0 && foreign == 0;
        }) { IsBackground = true };
        other.Start();
        Assert.True(other.Join(TimeSpan.FromSeconds(5)));
        Assert.True(refused);
        Assert.Equal(0, target.Drop(1, 0, Here, &effect));
        Assert.Equal(0u, effect);
        Assert.Equal(0, calls);
    }
}
