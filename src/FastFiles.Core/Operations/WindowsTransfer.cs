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
            transaction = new Transfer(handle);
            return default;
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
            return new(FsKind.Other, e.HResult);
        }
    }

    // One transaction per item, used synchronously by its operation. A read-only second transaction
    // could end before the first one commits and leave the destination unprotected.
    internal sealed class Transfer(SafeFileHandle transaction) : ITransferTransaction
    {
        private const uint Pending = 1, Committed = 2, Aborted = 3;
        private Held? _source, _copy;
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
            var status = OpenProtected(folder, name, out _source);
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
            item = _copy;
            return status;
        }

        private FsError OpenProtected(IHeld folder, string name, out Held? item)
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
            var path = WindowsFiles.Join(directory, name);
            const uint access = Native.Delete | Native.FileReadAttributes | Native.ReadControl
                | Native.FileReadData | Native.FileWriteAttributes;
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
                if (Native.GetFileType(file) != 1
                    || WindowsFiles.FinalPath(file, Native.VolumeNameGuid, out var actual) != 0 || actual != path
                    || WindowsFiles.FinalPath(parent, Native.VolumeNameGuid, out var current) != 0 || current != directory
                    || WindowsFiles.ReadStamp(file, out var stamp) != 0 || !PermissionPair.PlainFile(stamp)
                    || stamp!.Id.OnServer) return new(FsKind.Other);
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

        public FsError MarkRemoval(IHeld source, IHeld copy, ReplaceProof.RemovalProof proof)
        {
            if (_marked is not null || _ended || _attempted || !ReferenceEquals(source, _source) || !ReferenceEquals(copy, _copy)
                || _source is null || _copy is null) return new(FsKind.ProofLost);
            var status = CheckOutcome(Pending);
            if (status.Ok) status = TransactionLock.Check(transaction, _source.Handle);
            if (status.Ok) status = TransactionLock.Check(transaction, _copy.Handle);
            if (!status.Ok) return new(FsKind.ProofLost, status.Code);
            if (WindowsFiles.ReadStamp(_source.Handle, out var start) != 0
                || WindowsFiles.ReadStamp(_copy.Handle, out var placed) != 0
                || !PermissionPair.PlainFile(start) || !PermissionPair.PlainFile(placed)
                || start!.Id.OnServer || placed!.Id.OnServer || start.Id.Volume == placed.Id.Volume
                || !proof.IsFor(source, copy)) return new(FsKind.ProofLost);
            status = FsError.OfStatus(WindowsFiles.Delete(_source.Handle));
            if (status.Ok) _marked = proof;
            return status;
        }

        private bool FilesClosed => (_source is null || _source.Handle.IsClosed) && (_copy is null || _copy.Handle.IsClosed);

        public FsError Commit()
        {
            if (_attempted || _ended) return new(FsKind.Other);
            _attempted = true;
            if (_marked?.Released != true || !FilesClosed) return new(FsKind.Other);
            _ended = true;
            if (!CommitTransaction(transaction)) return LastError();
            var status = CheckOutcome(Committed);
            _committed = status.Ok;
            return status;
        }

        public FsError Rollback()
        {
            if (_ended || _marked is { Released: false } || !FilesClosed) return new(FsKind.Other);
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
            if (!_committed || _folder is null || _name is null) return new(FsKind.Other);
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
