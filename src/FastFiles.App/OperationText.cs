using System.Text;
using FastFiles.Core;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>For display only. Never use a displayed name to open, remove or restore an item.</summary>
internal static class OperationText
{
    private const string Mismatch = "結果與這次操作不符，請核對實際位置，先不要重試。";
    private const string CheckFirst = "請先核對實際位置和內容，勿重試或刪除。";
    private const string Journal = "操作紀錄寫入失敗，紀錄可能不完整。";

    // A plain-looking name can gain the ability to run code, or lose its visible program suffix.
    public static bool ChangesProgramEnding(string oldName, string newName, bool folder) =>
        !folder && (SafeNames.IsProgram(oldName) || SafeNames.IsProgram(newName))
        && !SafeNames.EndingOf(oldName).Equals(SafeNames.EndingOf(newName), StringComparison.OrdinalIgnoreCase);

    internal static string? Target(OperationPlan plan, PlannedItem item) => plan.Request.Kind switch
    {
        OperationKind.Rename => item.RenameTo ?? plan.Request.NewName,
        OperationKind.CreateFolder => plan.Request.NewName,
        _ => item.RelativePath,
    };

    internal static bool ChangesProgramEnding(OperationPlan plan, PlannedItem item) =>
        plan.Request.Kind == OperationKind.Rename && item.Refused == Reason.None && Target(plan, item) is { } name
        && ChangesProgramEnding(item.RelativePath, name, item.Source.IsFolder);

    internal static bool TooManyRenames(OperationPlan plan) => plan.Request.Kind == OperationKind.Rename
        && plan.Items.Count > UndoHistory.BatchLimit && plan.Items.All(item => item.Refused == Reason.None);

    private static bool UsesServer(OperationPlan plan) =>
        plan.SourceFolder?.Id.OnServer == true || plan.TargetFolder?.Id.OnServer == true;

    // Resolve conflicts first when the decision determines which warning applies.
    public static bool ChooseBeforeConfirming(OperationPlan plan) =>
        plan.Request.Kind == OperationKind.Move && plan.Warnings.Any(w =>
            w.Kind == WarningKind.LosesPermissions && (uint)w.Number < (uint)plan.Items.Count
            && plan.Items[w.Number] is { Refused: Reason.None, Conflict: not null })
        || UsesServer(plan) && plan.Items.Any(item => item.Refused == Reason.None && item.Conflict is not null
            && (plan.AcrossVolumes || item.Conflict.MayOverwrite));

    internal static bool WarnAboutServer(OperationPlan plan, FileOperations.ConflictDecisions? decisions) =>
        UsesServer(plan) && plan.Items.Any(item => item.Refused == Reason.None
            && (plan.AcrossVolumes && decisions?.ChoiceFor(item.Number) != ConflictChoice.Skip
                || decisions?.ChoiceFor(item.Number) == ConflictChoice.Overwrite));

    internal static string Planned(OperationPlan plan, PlannedItem item, string? note, FileOperations.ConflictDecisions? decisions)
    {
        var request = plan.Request;
        var from = request.Items?.Folder ?? plan.SourceFolder?.FinalPath;
        var to = request.Kind == OperationKind.Rename ? from : request.TargetFolder ?? plan.TargetFolder?.FinalPath;
        var name = Target(plan, item);
        var choice = decisions?.ChoiceFor(item.Number);
        var text = new StringBuilder();
        if (item.Refused != Reason.None) text.Append("無法處理。").AppendLine(ReasonText(item.Refused));
        else if (item.Conflict is { } conflict)
        {
            switch (choice)
            {
                case ConflictChoice.Overwrite:
                    text.AppendLine(!conflict.TargetKeepsNoPermissions ? "覆寫目的檔，保留目的檔原有的權限。"
                        : plan.Warnings.Any(w => w.Kind == WarningKind.LosesPermissions && w.Number == item.Number)
                            ? "覆寫目的檔。目的地無法保留權限，來源檔案自己設定的權限會遺失。"
                            : "覆寫目的檔。目的地無法保留權限。");
                    name = conflict.ExistingName ?? name;
                    break;
                case ConflictChoice.Skip:
                    text.AppendLine("略過，不移動這個項目。");
                    break;
                case ConflictChoice.KeepBoth:
                    name = decisions!.NewNameFor(item.Number);
                    text.AppendLine(name is null ? "保留兩者，移動時另取未使用的名稱。" : "更名並保留兩者。");
                    break;
                default:
                    text.AppendLine("目的地有同名項目，尚未決定如何處理。");
                    break;
            }
        }
        if (note is not null) text.AppendLine(note);
        var changed = false;
        void Place(string label, string? folder, string? file, bool folderOnly = false)
        {
            var path = string.IsNullOrEmpty(folder) ? "（資料夾未確認）" : folder;
            if (!folderOnly)
                path = path.TrimEnd('\\', '/') + "\\" + (string.IsNullOrEmpty(file) ? "（名稱未確認）" : file);
            var shown = SafeNames.Shown(path);
            if (!SafeNames.IsWellFormedUtf16(shown)) shown = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(shown));
            changed |= shown != path;
            text.Append(label).Append("　「").Append(shown).Append('」');
            if (!item.Source.IsFolder && file is not null && SafeNames.IsDisguised(file))
                text.Append(SafeNames.DisguisedNote);
        }
        if (request.Kind != OperationKind.CreateFolder) Place("來源", from, item.RelativePath);
        if (request.Kind != OperationKind.Delete && choice != ConflictChoice.Skip)
        {
            if (request.Kind != OperationKind.CreateFolder) text.Append('\n');
            if (choice == ConflictChoice.KeepBoth && name is null)
                Place("目的資料夾", to, null, folderOnly: true);
            else Place("預定位置", to, name);
        }
        if (changed) text.Append("\n部分字元已替換顯示，請核對原始名稱。");
        return text.ToString();
    }

    /// <summary>Show the same list that drives the consent checkboxes.</summary>
    public static string Warnings(IReadOnlyList<Warning> warnings)
    {
        if (warnings.Count == 0) return "";
        int delete = 0, access = 0, streams = 0, hard = 0, links = 0, open = 0, own = 0, unknown = 0;
        var none = false;
        foreach (var warning in warnings)
        {
            switch (warning.Kind)
            {
                case WarningKind.PermanentDelete: delete++; break;
                case WarningKind.KeepsOldPermissions: access++; break;
                case WarningKind.LosesStreams: streams++; break;
                case WarningKind.LosesPermissions: own++; none |= warning.TargetKeepsNone; break;
                case WarningKind.HardLinked: hard++; break;
                case WarningKind.LinkSkipped: links++; break;
                case WarningKind.OpenElsewhere: open++; break;
                default: unknown++; break;
            }
        }
        var text = new StringBuilder();
        void Warn(int count, string what)
        {
            if (count == 0) return;
            if (text.Length > 0) text.Append('\n');
            text.Append($"{count:N0} 項{what}");
        }
        Warn(unknown, "的警告無法辨識，請取消操作。");
        Warn(delete, "將永久刪除，不會移到資源回收筒，無法復原。");
        Warn(access, "移動後會保留原有權限，可能讓更多人存取。");
        Warn(streams, "的複本可能失去網際網路來源標記或其他附加資料。");
        if (own > 0)
        {
            if (text.Length > 0) text.Append('\n');
            text.Append($"{own:N0} 個檔案有自己設定的權限，");
            text.Append(none ? "目的地無法保留權限，移過去後這些權限會遺失。" : "移到別的磁碟後會改用目的資料夾的權限。");
        }
        Warn(open, "正在使用，複本內容可能不一致。");
        Warn(hard, "有硬連結，複本會成為獨立檔案。");
        Warn(links, "是連結，將略過。");
        return text.ToString();
    }

    private static bool Matches(OperationPlan plan, OperationResult result) =>
        plan.Id == result.Id && plan.Items.Count == result.Items.Count;

    // A new result or a contradictory reason must never fall through to a success message.
    private static Outcome Status(ItemResult item) => item.Outcome switch
    {
        Outcome.Done when item.Reason is Reason.None or Reason.JournalFailed or Reason.CopiedWhileOpen => Outcome.Done,
        Outcome.Skipped or Outcome.Refused or Outcome.Failed or Outcome.Cancelled or Outcome.CopiedSourceKept => item.Outcome,
        _ => Outcome.Unknown,
    };

    public static bool BatchWarning(OperationResult result) => result.WorkerRestoreFailed
        || result.ServerChangesNotExcluded || result.TargetRightsChanged || result.TargetRightsUnread;

    /// <summary>One pass over the results. Format names only when a particular row is requested.</summary>
    public static string Summary(OperationPlan plan, OperationResult result)
    {
        if (!Matches(plan, result)) return Mismatch;
        if (result.Items.Count == 0) return "沒有可處理的項目。";
        int done = 0, doubtful = 0, skipped = 0, refused = 0, failed = 0, cancelled = 0, kept = 0, unknown = 0;
        int temps = 0, folders = 0, renamed = 0, changedSources = 0;
        var journal = false;
        for (var i = 0; i < result.Items.Count; i++)
        {
            var item = result.Items[i];
            if (item.Number != i || plan.Items[i].Number != i) return Mismatch;
            switch (Status(item))
            {
                case Outcome.Done:
                    if (item.Reason == Reason.CopiedWhileOpen) doubtful++;
                    else done++;
                    if (plan.Request.Kind != OperationKind.Rename && item.AlternateName is not null) renamed++;
                    if (item.SourceChangedAfterCopy) changedSources++;
                    break;
                case Outcome.Skipped: skipped++; break;
                case Outcome.Refused: refused++; break;
                case Outcome.Failed: failed++; break;
                case Outcome.Cancelled: cancelled++; break;
                case Outcome.CopiedSourceKept: kept++; break;
                default: unknown++; break;
            }
            journal |= item.NotRecorded || item.Reason == Reason.JournalFailed;
            if (item.TempLeft is not null) temps++;
            if (item.Retention is not null) folders++;
        }
        var text = new StringBuilder($"{Verb(plan.Request.Kind)} {result.Items.Count:N0} 項");
        void Count(int number, string label)
        {
            if (number > 0) text.Append($"　{label} {number:N0}");
        }
        Count(unknown, "結果不明");
        Count(kept, "移動中止，保留兩份");
        Count(doubtful, "複本可能不一致");
        Count(failed, "失敗");
        Count(refused, "拒絕");
        Count(cancelled, "取消");
        Count(skipped, "略過");
        Count(done, "完成");
        if (plan.Request.Kind == OperationKind.Rename && done > UndoHistory.BatchLimit)
            text.Append($"\n完成超過 {UndoHistory.BatchLimit:N0} 項，整批無法用 Ctrl+Z 復原。");
        if (unknown > 0) text.Append('\n').Append(CheckFirst);
        if (journal) text.Append('\n').Append(Journal);
        if (temps > 0) text.Append($"\n{temps:N0} 項可能留下暫存檔，請查看個別位置，勿直接刪除。");
        if (folders > 0) text.Append($"\n請查看 {folders:N0} 個資料夾的保留狀態和位置。");
        if (renamed > 0) text.Append($"\n其中 {renamed:N0} 項使用新名稱，未覆寫同名項目。");
        if (changedSources > 0) text.Append($"\n{changedSources:N0} 項覆寫已完成，事後核對時來源已變更。請確認兩邊的檔案，勿直接重做。");
        if (result.WorkerRestoreFailed) text.Append("\n無法確認已還原檔案讀取設定。請先核對各項結果，再重新啟動程式。");
        if (result.ServerChangesNotExcluded) text.Append("\n來源在伺服器上，處理期間其他人可能同時修改了來源。");
        if (result.TargetRightsChanged) text.Append("\n目的資料夾的權限已變更，請核對移動後的存取權限。");
        if (result.TargetRightsUnread) text.Append("\n無法讀取目的資料夾的權限，請核對移動後的存取權限。");
        return text.ToString();
    }

    public static string Item(OperationPlan plan, OperationResult result, int index)
    {
        if (!Matches(plan, result) || (uint)index >= (uint)result.Items.Count) return Mismatch;
        var planned = plan.Items[index];
        var item = result.Items[index];
        if (planned.Number != index || item.Number != index) return Mismatch;
        var request = plan.Request;
        var from = request.Items?.Folder ?? plan.SourceFolder?.FinalPath;
        var to = request.Kind == OperationKind.Rename ? from : request.TargetFolder ?? plan.TargetFolder?.FinalPath;
        var existing = item.AlternateName is null && Status(item) is Outcome.Skipped or Outcome.Refused
            ? planned.Conflict?.ExistingName : null;
        var name = item.AlternateName ?? existing ?? Target(plan, planned);
        var source = request.Kind == OperationKind.CreateFolder ? null : Join(from, planned.RelativePath);
        var target = request.Kind == OperationKind.Delete ? null : Join(to, name);
        return Detail(item, request.Kind, source, target, to, planned.Source.IsFolder, undo: false, existing is not null);
    }

    /// <summary>Pass the record submitted to Undo, whose target is now the source. Undo has its own operation ID.</summary>
    public static string Undo(UndoRecord record, OperationResult result)
    {
        if (!result.IsUndoOf(record) || result.Items is not [{ Number: 0 } item]) return Mismatch;
        var source = Join(record.TargetFolder.FinalPath, record.TargetName);
        var target = record.Kind == OperationKind.CreateFolder ? null : Join(record.SourceFolder.FinalPath, record.SourceName);
        return Detail(item, record.Kind, source, target, record.SourceFolder.FinalPath, record.Result.IsFolder, undo: true);
    }

    private static string Join(string? folder, string? name) => string.IsNullOrEmpty(folder) ? name ?? ""
        : folder.TrimEnd('\\', '/') + "\\" + name;

    private static string Detail(ItemResult item, OperationKind kind, string? source, string? target,
        string? destination, bool isFolder, bool undo, bool conflict = false)
    {
        var status = Status(item);
        var action = undo ? "復原" : Verb(kind);
        var text = new StringBuilder(status switch
        {
            Outcome.Done when item.Reason == Reason.CopiedWhileOpen => "已產生複本。",
            Outcome.Done => $"{action}完成。",
            Outcome.CopiedSourceKept => "移動中止，已產生複本，來源保留。",
            Outcome.Skipped => "已略過。",
            Outcome.Refused => $"已拒絕{action}。",
            Outcome.Failed => $"{action}失敗。",
            Outcome.Cancelled => $"已取消{action}。",
            _ => $"{action}結果不明。",
        });
        if (undo && item.Reason == Reason.CannotKeepPermissions)
            text.Append("移回後可能讓更多人存取，或無法確認權限。未移回原位置。");
        else if (item.Reason != Reason.Cancelled || status != Outcome.Cancelled) text.Append(ReasonText(item.Reason));
        if (item.WindowsError != 0) text.Append($"（代碼 0x{item.WindowsError:X8}）");
        if (item.NotRecorded && item.Reason != Reason.JournalFailed) text.Append('\n').Append(Journal);
        if (status == Outcome.Unknown) text.Append('\n').Append(CheckFirst);
        if (status == Outcome.Done && kind != OperationKind.Rename && item.AlternateName is not null)
            text.Append("\n已使用新名稱，未覆寫同名項目。");
        if (!undo && status == Outcome.Done && kind == OperationKind.Copy)
            text.Append(item.SourceChangedAfterCopy
                ? "\n已覆寫目的檔，事後核對時來源已變更。請確認兩邊的檔案，勿直接重做。這次操作無法復原。"
                : "\n來源保留。為避免刪除已變更的複本，複製無法復原。");
        else if (!undo && status == Outcome.Done && item.Undo is null && item.Retention is null)
            text.Append("\n這次操作無法復原。");

        var changed = false;
        void Place(string label, string value)
        {
            // Keep a trailing space visible between the quotes. Replace malformed UTF-16 only in this view.
            var shown = SafeNames.Shown(value);
            if (!SafeNames.IsWellFormedUtf16(shown)) shown = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(shown));
            changed |= shown != value;
            text.Append('\n').Append(label).Append("　「").Append(shown).Append('」');
            if (!isFolder && SafeNames.IsDisguised(value)) text.Append(SafeNames.DisguisedNote);
        }
        if (item.Retention is { } folder)
        {
            Place("原位置", folder.OriginalPath);
            if (status != Outcome.Unknown && folder.Location is { } location)
            {
                Place("保留位置", location);
                text.Append("\n資料夾已改名保留，不會自動清除。可嘗試還原，不會覆寫同名項目。");
            }
            else
            {
                if (folder.ProposedPath is { } possible) Place("另一個可能位置", possible);
                text.Append("\n未確認資料夾目前的位置。");
            }
        }
        else
        {
            if (source is not null) Place("來源", source);
            if (target is not null) Place(status switch
            {
                Outcome.Unknown => "可能的目的地",
                Outcome.Done or Outcome.CopiedSourceKept => "目的地",
                _ when conflict => "操作前的同名項目",
                _ => "預定目的地",
            }, target);
        }
        if (item.TempLeft is { } temp)
        {
            Place("可能的暫存位置", temp.AsSpan().ContainsAny('\\', '/') ? temp : Join(destination, temp));
            text.Append("\n該名稱可能已被其他檔案使用，勿直接刪除。");
        }
        if (changed) text.Append("\n部分字元已替換顯示，請核對原始名稱。");
        return text.ToString();
    }

    internal static string Verb(OperationKind kind) => kind switch
    {
        OperationKind.Copy => "複製",
        OperationKind.Move => "移動",
        OperationKind.Rename => "改名",
        OperationKind.CreateFolder => "建立資料夾",
        OperationKind.Delete => "刪除",
        _ => "操作",
    };

    public static string Question(OperationKind kind, int available, int permanent) =>
        available <= 0 ? "沒有可處理的項目。" :
        permanent == 0 ? $"要{Verb(kind)}這 {available:N0} 項嗎？" :
        permanent == available ? $"要永久刪除這 {available:N0} 項嗎？" :
        $"要刪除這 {available:N0} 項嗎？其中 {permanent:N0} 項將永久刪除。";

    public static string ReasonText(Reason reason) => reason switch
    {
        Reason.None => "",
        Reason.IncompleteListing => "清單尚未讀完，請等候或重新整理。",
        Reason.NothingSelected => "請先選取項目。",
        Reason.InvalidPath => "無法使用這個路徑。",
        Reason.InvalidName => "無法使用這個名稱。",
        Reason.NoAnswer => "尚未選擇如何處理同名項目。",
        Reason.NotConfirmed => "這項操作缺少有效的確認。",
        Reason.TargetChanged => "目的地已變更或無法確認。",
        Reason.SourceChanged => "來源已變更或無法確認。",
        Reason.DropChanged => "無法重新確認拖入的檔案或目的資料夾，請重新拖入。",
        Reason.PriorSourceChanged => "前一個項目的來源已變更，這一項尚未執行。",
        Reason.PriorItemChanged => "同一批的其他項目又有變更，這一項尚未執行。請重新掃描。",
        Reason.NameTaken => "名稱已被占用。",
        Reason.InUse => "項目正在使用。",
        Reason.SameFile => "來源與目的地是同一個項目。",
        Reason.IntoItself => "無法將資料夾移入自身或其子資料夾。",
        Reason.CaseTwin => "有多個名稱只差在大小寫。",
        Reason.ReadOnlyTarget => "目的檔是唯讀檔案。",
        Reason.LinkConflict => "同名項目是連結。",
        Reason.UnsupportedLink => "無法處理這種連結。",
        Reason.OnlineOnly => "檔案尚未下載到這台電腦。",
        Reason.CannotKeepPermissions => "無法保留目的檔的存取權限。",
        Reason.CannotKeepStreams => "無法確認所有附加資料都能保留。",
        Reason.UnknownIdentity => "無法確認檔案或資料夾的身分。",
        Reason.ConnectionLost => "與伺服器的連線中斷。",
        Reason.Cancelled => "收到取消要求。",
        Reason.SystemError => "系統發生錯誤。",
        Reason.DiskFull => "磁碟空間不足。",
        Reason.OtherVolume => "來源與目的地位於不同磁碟，無法直接移動。",
        Reason.NameRefusedByServer => "伺服器不接受這個名稱。",
        Reason.JournalFailed => Journal,
        Reason.NotSupported => "目前不支援這項操作。",
        Reason.CopiedWhileOpen => "複製時檔案正在使用，內容可能不一致。",
        Reason.TargetTakesNoFiles => "無法在目的資料夾建立檔案。",
        Reason.ContentsDiffer => "來源與複本的內容不一致。",
        Reason.ComparisonCancelled => "核對已取消，請保留兩份檔案並檢查內容。",
        Reason.NoValidTime => "無法確認檔案的修改時間。",
        Reason.SourceRemovalUnavailable => "無法安全移除來源，請保留兩份檔案並檢查內容。",
        Reason.VerificationLost => "無法確認核對結果仍然有效。",
        _ => "原因不明，請核對實際結果。",
    };
}
