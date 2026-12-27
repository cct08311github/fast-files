using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FastFiles.Core.Operations;

internal sealed partial class WindowsFileSystem
{
    // No emulation when the local transaction manager or transacted file I/O is unavailable.
    public FsError BeginTransfer(out ITransferTransaction? transaction)
    {
        transaction = null;
        try
        {
            const uint doNotPromote = 1;
            // Zero disables automatic expiry during a long copy or comparison. Dispose aborts an unfinished item.
            var handle = CreateTransaction(0, 0, doNotPromote, 0, 0, 0, 0);
            if (handle.IsInvalid)
            {
                var error = Transfer.LastError();
                handle.Dispose();
                return error;
            }
            transaction = new Transfer(handle, _folders);
            return default;
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
            return new(FsKind.Other, e.HResult);
        }
    }

    // One transaction per item, used synchronously by its operation. A read-only second transaction
    // could end before the first one commits and leave the destination unprotected.
    internal sealed class Transfer(SafeFileHandle transaction, DropFolders? drop = null) : ITransferTransaction
    {
        private const uint Pending = 1, Committed = 2, Aborted = 3;
        private Held? _source, _copy, _original;
        private IHeld? _destination;
        private string? _originalName;
        private FileDacl? _wanted;
        private FileIdentity _placedId;
        private ReplaceProof? _replacement;
        private bool _requested, _replaceAttempted, _moving, _placed;
        private IHeld? _folder;
        private string? _name;
        private ReplaceProof.RemovalProof? _marked;
        private bool _attempted, _ended, _committed;

        internal static FsError LastError()
        {
            var code = Marshal.GetLastPInvokeError();
            return code switch
            {
                0 => new(FsKind.Other),
                6800 => new(FsKind.InUse, code), // ERROR_TRANSACTIONAL_CONFLICT
                _ => FsError.OfWin32(code),
            };
        }

        public FsError OpenSource(IHeld folder, string name, out IHeld? item)
        {
            item = null;
            if (_source is not null || _ended || _attempted) return new(FsKind.Other);
            var status = OpenProtected(folder, name, out _source, source: true);
            if (!status.Ok) return status;
            _folder = folder;
            _name = name;
            item = _source;
            return default;
        }

        public FsError OpenCopy(IHeld folder, string name, out IHeld? item)
        {
            item = null;
            if (_source is null || !_source.KeepsWritersOut || _copy is not null || _ended || _attempted)
                return new(FsKind.Other);
            var status = OpenProtected(folder, name, out _copy);
            if (status.Ok) _destination = folder;
            item = _copy;
            return status;
        }

        public FsError OpenOriginal(IHeld folder, string name, out IHeld? item)
        {
            item = null;
            if (_ended || _attempted || _requested || _marked is not null) return new(FsKind.Other);
            _requested = true;
            if (_source?.KeepsWritersOut != true || _copy?.KeepsWritersOut != true
                || !ReferenceEquals(folder, _destination) || !name.Equals(_name, StringComparison.OrdinalIgnoreCase))
                return new(FsKind.ProofLost);
            var status = OpenProtected(folder, name, out _original);
            if (!status.Ok) return status;
            status = ReadDacl(_original!.Handle, out _wanted);
            if (!status.Ok || _wanted is null)
            {
                _original.Dispose();
                return new(FsKind.ProofLost, status.Code);
            }
            _originalName = name;
            item = _original;
            return default;
        }

        private FsError OpenProtected(IHeld folder, string name, out Held? item, bool source = false)
        {
            item = null;
            if (!SafeNames.IsReachable(name)) return new(FsKind.NameInvalid);
            var parent = Of(folder);
            // Use only the normalised volume GUID name from the held directory. Never try a drive
            // letter, a server path or an alias. Check the child and parent again before exposing it.
            var code = WindowsFiles.FinalPath(parent, Native.VolumeNameGuid, out var directory);
            if (code != 0) return FsError.OfWin32(code);
            if (directory.Length < 49 || !directory.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase)
                || !Guid.TryParseExact(directory.AsSpan(10, 38), "B", out _) || directory[48] != '\\')
                return new(FsKind.NameInvalid);
            if (drop is not null && (!(source ? drop.From : drop.To).Location((Held)folder, out var confirmed)
                || directory != confirmed)) return new(FsKind.ProofLost);
            var path = WindowsFiles.Join(directory, name);
            // A drop already has a guard against deletion. Its source must remain in place.
            // Still require the active transaction on all three objects, including this one.
            var access = Native.FileReadAttributes | Native.ReadControl | Native.FileReadData
                | Native.FileWriteAttributes | (drop is not null && source ? 0u : Native.Delete);
            const uint openExisting = 3, noRecall = 0x0010_0000;
            var file = CreateFileTransactedW(path, access, Native.ShareRead, 0, openExisting,
                Native.OpenReparsePoint | noRecall, 0, transaction, 0, 0);
            if (file.IsInvalid)
            {
                var failed = LastError();
                file.Dispose();
                return failed;
            }
            try
            {
                if (Native.GetFileType(file) != 1) return new(FsKind.Other);
                code = WindowsFiles.FinalPath(file, Native.VolumeNameGuid, out var actual);
                if (code != 0) return FsError.OfWin32(code);
                if (actual != path) return new(FsKind.Other);
                code = WindowsFiles.FinalPath(parent, Native.VolumeNameGuid, out var current);
                if (code != 0) return FsError.OfWin32(code);
                if (current != directory) return new(FsKind.Other);
                code = WindowsFiles.ReadStamp(file, out var stamp);
                if (code != 0) return FsError.OfWin32(code);
                if (!PermissionPair.PlainFile(stamp) || stamp!.Id.OnServer) return new(FsKind.Other);
                var locked = TransactionLock.Check(transaction, file);
                if (!locked.Ok) return locked;
                item = new Held(file, access, Native.ShareRead, transferring: true);
                return default;
            }
            finally
            {
                if (item is null) file.Dispose();
            }
        }

        private bool Locked(Held file) =>
            file.KeepsWritersOut && file.Transferring && TransactionLock.Check(transaction, file.Handle).Ok;

        private bool SameDacl(Held file) =>
            _wanted is not null && ReadDacl(file.Handle, out var actual).Ok && _wanted.Matches(actual);

        // All three entries are now reserved in this transaction. Use the exact name that was opened.
        // Close the previous destination under its reservation. Any uncertainty leaves only rollback.
        public FsError Replace(IHeld source, IHeld copy, IHeld original, ReplaceProof proof, bool moving)
        {
            if (drop is not null && moving || !_requested || _ended || _attempted || _replaceAttempted || _marked is not null)
                return new(FsKind.ProofLost);
            _replaceAttempted = true;
            if (_source is null || _copy is null || _original is null || _originalName is null
                || !ReferenceEquals(source, _source) || !ReferenceEquals(copy, _copy)
                || !ReferenceEquals(original, _original) || moving && proof is not ReplaceProof.RemovalProof
                || !CheckOutcome(Pending).Ok || !Locked(_source) || !Locked(_copy) || !Locked(_original)
                || WindowsFiles.ReadStamp(_source.Handle, out var start) != 0 || !PermissionPair.PlainFile(start)
                || WindowsFiles.ReadStamp(_copy.Handle, out var ready) != 0
                || WindowsFiles.ReadStamp(_original.Handle, out var old) != 0 || !PermissionPair.CanMatch(old, ready)
                || start!.Id.OnServer || old!.Id.OnServer || start.Id.MayBeSameAs(old.Id)
                || start.Id.MayBeSameAs(ready!.Id) || !SameDacl(_original) || !SameDacl(_copy)
                || !proof.IsFor(source, copy)) return new(FsKind.ProofLost);
            _placedId = ready.Id;
            _original.Dispose();
            if (!_original.Handle.IsClosed || !CheckOutcome(Pending).Ok || !Locked(_source) || !Locked(_copy)
                || !SameDacl(_copy) || !proof.IsFor(source, copy)) return new(FsKind.ProofLost);
            var status = WindowsFiles.Rename(_copy.Handle, null, _originalName, RenameMode.Replace);
            if (status != NtStatus.Success) return NtStatus.Ok(status) ? new(FsKind.Other) : FsError.OfStatus(status);
            _copy.Replaced();
            _replacement = proof;
            _moving = moving;
            if (!Locked(_source) || !Locked(_copy) || !SameDacl(_copy) || !CheckOutcome(Pending).Ok
                || WindowsFiles.ReadStamp(_copy.Handle, out var placed) != 0
                || !PermissionPair.PlainFile(placed) || !_placedId.IsSameAs(placed!.Id) || placed.Id.OnServer)
                return new(FsKind.ProofLost);
            _placed = true;
            return default;
        }

        public FsError VerifyReplacement(IHeld placed)
        {
            if (!_committed || !_placed || transaction.IsClosed || placed is not Held { Transferring: false } file
                || !file.KeepsWritersOut || _destination is null || _originalName is null) return new(FsKind.ProofLost);
            var code = WindowsFiles.ReadStamp(file.Handle, out var stamp);
            if (code != 0) return new(FsKind.ProofLost, code);
            code = WindowsFiles.FinalPath(Of(_destination), Native.VolumeNameGuid, out var folder);
            if (code != 0) return new(FsKind.ProofLost, code);
            code = WindowsFiles.FinalPath(file.Handle, Native.VolumeNameGuid, out var path);
            if (code != 0) return new(FsKind.ProofLost, code);
            if (path != WindowsFiles.Join(folder, _originalName)
                || !PermissionPair.PlainFile(stamp) || !_placedId.IsSameAs(stamp!.Id)
                || stamp.Id.OnServer || !SameDacl(file)) return new(FsKind.ProofLost);
            return default;
        }

        public FsError MarkRemoval(IHeld source, IHeld copy, ReplaceProof.RemovalProof proof)
        {
            if (drop is not null || _marked is not null || _ended || _attempted || !ReferenceEquals(source, _source) || !ReferenceEquals(copy, _copy)
                || _source is null || _copy is null) return new(FsKind.ProofLost);
            var status = CheckOutcome(Pending);
            if (status.Ok) status = TransactionLock.Check(transaction, _source.Handle);
            if (status.Ok) status = TransactionLock.Check(transaction, _copy.Handle);
            if (!status.Ok) return new(FsKind.ProofLost, status.Code);
            if (WindowsFiles.ReadStamp(_source.Handle, out var start) != 0
                || WindowsFiles.ReadStamp(_copy.Handle, out var placed) != 0
                || !PermissionPair.PlainFile(start) || !PermissionPair.PlainFile(placed)
                || start!.Id.OnServer || placed!.Id.OnServer || start.Id.MayBeSameAs(placed.Id)
                || (_requested ? !_placed || !_moving || _replacement is null || ReferenceEquals(proof, _replacement)
                    || !_placedId.IsSameAs(placed.Id) || !SameDacl(_copy) : start.Id.Volume == placed.Id.Volume)
                || !proof.IsFor(source, copy)) return new(FsKind.ProofLost);
            status = FsError.OfStatus(WindowsFiles.Delete(_source.Handle));
            if (status.Ok) _marked = proof;
            return status;
        }

        private bool FilesClosed => (_source is null || _source.Handle.IsClosed)
            && (_copy is null || _copy.Handle.IsClosed) && (_original is null || _original.Handle.IsClosed)
            && _replacement is not { Released: false } && _marked is not { Released: false };

        public FsError Commit()
        {
            if (_attempted || _ended) return new(FsKind.Other);
            _attempted = true;
            if (!FilesClosed || (_requested
                ? !_placed || _replacement is null || _moving != (_marked is not null)
                : _marked is null)) return new(FsKind.Other);
            _ended = true;
            if (!CommitTransaction(transaction)) return LastError();
            var status = CheckOutcome(Committed);
            _committed = status.Ok;
            return status;
        }

        public FsError Rollback()
        {
            if (_ended || !FilesClosed) return new(FsKind.Other);
            _ended = true;
            // Windows may have ended the transaction first. Require an explicit aborted outcome either way.
            var rollback = RollbackTransaction(transaction) ? default : LastError();
            var outcome = CheckOutcome(Aborted);
            return outcome.Ok || rollback.Ok ? outcome : rollback;
        }

        private FsError CheckOutcome(uint expected)
        {
            if (!GetTransactionInformation(transaction, out var outcome, 0, 0, 0, 0, 0)) return LastError();
            return outcome == expected ? default : new(FsKind.Other);
        }

        public FsError VerifyAbsent()
        {
            if (!_committed || _marked is null || _folder is null || _name is null) return new(FsKind.Other);
            var status = WindowsFiles.Open(Of(_folder), _name, Native.FileReadAttributes,
                Native.ShareRead | Native.ShareWrite | Native.ShareDelete, out var file);
            using (file)
            {
                if (status == NtStatus.ObjectNameNotFound && file.IsInvalid) return default;
                return NtStatus.Ok(status) ? new(FsKind.NameTaken) : FsError.OfStatus(status);
            }
        }

        public void Dispose()
        {
            if (transaction.IsClosed) return;
            _original?.Dispose();
            _source?.Dispose();
            _copy?.Dispose();
            // A commit with a lost answer is never retried or contradicted by another request.
            if (!_ended) _ = RollbackTransaction(transaction);
            _ended = true;
            transaction.Dispose();
        }
    }

    [LibraryImport("KtmW32", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial SafeFileHandle CreateTransaction(nint attributes, nint unitOfWork, uint options,
        uint isolationLevel, uint isolationFlags, uint timeout, nint description);

    [LibraryImport("KtmW32", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTransactionInformation(SafeFileHandle transaction, out uint outcome,
        nint isolation, nint flags, nint timeout, uint length, nint description);

    [LibraryImport("KtmW32", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CommitTransaction(SafeFileHandle transaction);

    [LibraryImport("KtmW32", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RollbackTransaction(SafeFileHandle transaction);

    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial SafeFileHandle CreateFileTransactedW(string path, uint access, uint share, nint attributes,
        uint disposition, uint flags, nint template, SafeFileHandle transaction, nint miniVersion, nint extended);
}
