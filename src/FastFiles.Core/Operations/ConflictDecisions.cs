namespace FastFiles.Core.Operations;

public sealed partial class FileOperations
{
    /// <summary>The unanswered conflicts and choices for just one dialog sequence. No files are changed here.</summary>
    public sealed class ConflictDecisions
    {
        private readonly FileOperations _operations;
        private readonly OperationPlan _plan;
        private readonly PlannedItem[] _conflicts;
        private readonly Dictionary<int, ConflictChoice> _choices = [];
        private readonly Dictionary<int, string> _names = [];
        private readonly HashSet<string> _reserved;
        private int _at;

        internal ConflictDecisions(FileOperations operations, OperationPlan plan)
        {
            if (!plan.IsOriginal || plan.Request.Kind is not (OperationKind.Copy or OperationKind.Move))
                throw new ArgumentException("An original transfer plan is required.", nameof(plan));
            (_operations, _plan) = (operations, plan);
            _conflicts = [.. plan.Items.Where(i => i.Refused == Reason.None && i.Conflict is not null)];
            _reserved = RequestedNames(plan);
        }

        public PlannedItem? Current => _at == _conflicts.Length ? null : _conflicts[_at];
        public ConflictChoice ChoiceFor(int number) => _choices.GetValueOrDefault(number);
        public string? NewNameFor(int number) => _names.GetValueOrDefault(number);

        /// <summary>For the final dialog only. No choice or permission has been bound to the plan yet.</summary>
        public IReadOnlyList<Warning> WarningsForConfirmation()
        {
            if (Current is not null) throw new InvalidOperationException("The file conflicts have not all been answered.");
            return [.. _plan.Warnings.Where(w => w.AppliesTo(ChoiceFor(w.Number)))];
        }

        /// <summary>For immediate feedback while typing. Choose performs the binding check.</summary>
        public bool Reserved(string name) => _reserved.Contains(name);
        public int Remaining => Math.Max(0, _conflicts.Length - _choices.Count - 1);

        /// <summary>Query on the worker thread. A suggestion reserves nothing on disk.</summary>
        public string? SuggestName(CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            if (Current is not { } current) return null;
            try
            {
                if (_plan.Request.Items?.Drop is not { } drop) return Suggest(_operations);
                var name = _operations.WithDrop(_plan, drop, stop, Suggest, out var restored,
                    () => _operations._reports?.Report(DiagnosticStage.Copying));
                return restored && !stop.IsCancellationRequested ? name : null;

                string? Suggest(FileOperations engine)
                {
                    using var folder = engine.Hold(_plan.Request.TargetFolder, _plan.TargetFolder);
                    return engine.FindSpare(folder, current, _reserved, stop);
                }
            }
            catch (Halt) { stop.ThrowIfCancellationRequested(); return null; }
        }

        /// <summary>Only the displayed item gets a typed name. Other items get individual free names.</summary>
        public Reason Choose(ConflictChoice choice, bool applyToRemaining, string? newName = null)
        {
            if (Current is not { } current || choice is not (ConflictChoice.KeepBoth or ConflictChoice.Skip or ConflictChoice.Overwrite))
                return Reason.NoAnswer;
            if (choice == ConflictChoice.Overwrite && !current.Conflict!.MayOverwrite)
                return current.Conflict.WhyNot == Reason.None ? Reason.NotSupported : current.Conflict.WhyNot;
            if (newName is not null)
            {
                if (choice != ConflictChoice.KeepBoth || !CanRename(current, newName)) return Reason.InvalidName;
                if (!_reserved.Add(newName)) return Reason.NameTaken;
                _names.Add(current.Number, newName);
            }
            _choices.Add(current.Number, choice);
            if (applyToRemaining)
            {
                for (var i = _at + 1; i < _conflicts.Length; i++)
                {
                    var next = _conflicts[i];
                    if (choice != ConflictChoice.Overwrite || next.Conflict!.MayOverwrite)
                        _choices.TryAdd(next.Number, choice);
                }
            }
            do { _at++; } while (_at < _conflicts.Length && _choices.ContainsKey(_conflicts[_at].Number));
            return Reason.None;
        }

        /// <summary>Cancellation discards the dialog sequence. An incomplete one cannot start a batch.</summary>
        public Answers Confirm(Confirmed warnings = Confirmed.None)
        {
            if (Current is not null) throw new InvalidOperationException("The file conflicts have not all been answered.");
            return Answers.ForPlan(_plan, _choices, warnings, _names);
        }
    }

    public ConflictDecisions DecideConflicts(OperationPlan plan) => new(this, plan);

    /// <summary>Use the same policy for a name entered in the window and for the final name on disk.</summary>
    public static bool CanRename(PlannedItem item, string? name)
    {
        if (name is null || !SafeNames.IsNewName(name) || SafeNames.Shown(name) != name
            || OnlyCase(item.RelativePath, name) || item.Conflict?.ExistingName is { } old && OnlyCase(old, name)) return false;
        if (item.Source.IsFolder) return true;
        if (!SafeNames.IsProgram(item.RelativePath) && !SafeNames.IsProgram(name)) return true;
        return OnlyCase(SafeNames.EndingOf(item.RelativePath), SafeNames.EndingOf(name));
    }
}
