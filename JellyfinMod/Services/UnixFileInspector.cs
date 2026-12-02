using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace JellyfinMod.Services;

/// <summary>Reads stable Linux file identity, size and hardlink information without changing the file.</summary>
public sealed partial class UnixFileInspector
{
    private const int AtFileDescriptorCurrentWorkingDirectory = -100;
    private const uint StatxBasicStats = 0x7ff;
    private const uint StatxBirthTime = 0x800;
    private const uint StatxRequiredStats = 0x304;
    private const uint StatxType = 0x1;
    private const uint StatxTypeAndInode = 0x101;
    private const uint StatxSize = 0x200;

    /// <summary>Inspects an existing regular file and resolves its final canonical path.</summary>
    public bool TryInspect(string path, out UnixFileSnapshot snapshot)
    {
        snapshot = default;
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var fullPath = Path.GetFullPath(path);
            if (!File.Exists(fullPath) || new FileInfo(fullPath).LinkTarget is not null) return false;
            var resolved = RealPath(fullPath);
            if (resolved is null) return false;
            var buffer = Marshal.AllocHGlobal(256);
            try
            {
                for (var offset = 0; offset < 256; offset += sizeof(long)) Marshal.WriteInt64(buffer, offset, 0);
                if (NativeMethods.Statx(AtFileDescriptorCurrentWorkingDirectory, resolved, 0,
                        StatxBasicStats | StatxBirthTime, buffer) != 0)
                    return false;
                var mask = unchecked((uint)Marshal.ReadInt32(buffer, 0));
                if ((mask & StatxRequiredStats) != StatxRequiredStats) return false;
                var linkCount = unchecked((uint)Marshal.ReadInt32(buffer, 16));
                var size = unchecked((ulong)Marshal.ReadInt64(buffer, 40));
                snapshot = new UnixFileSnapshot(resolved, Identity(buffer), linkCount, size) { ContentStamp = ContentStamp(buffer) };
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads the canonical path and filesystem device of an existing directory with <c>statx</c>, so acquisition can
    /// prove that downloads and the library share one filesystem before any import relies on hardlinks
    /// (user decision 6).
    /// </summary>
    public bool TryGetDirectoryDevice(string path, out string canonicalPath, out string device)
    {
        canonicalPath = string.Empty;
        device = string.Empty;
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var resolved = RealPath(Path.GetFullPath(path));
            if (resolved is null || !Directory.Exists(resolved)) return false;
            var buffer = Marshal.AllocHGlobal(256);
            try
            {
                for (var offset = 0; offset < 256; offset += sizeof(long)) Marshal.WriteInt64(buffer, offset, 0);
                if (NativeMethods.Statx(AtFileDescriptorCurrentWorkingDirectory, resolved, 0, StatxBasicStats, buffer) != 0)
                    return false;
                var mode = unchecked((ushort)Marshal.ReadInt16(buffer, 28));
                if ((mode & 0xF000) != 0x4000) return false;
                var deviceMajor = unchecked((uint)Marshal.ReadInt32(buffer, 136));
                var deviceMinor = unchecked((uint)Marshal.ReadInt32(buffer, 140));
                canonicalPath = resolved;
                device = $"{deviceMajor:x8}:{deviceMinor:x8}";
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Resolves a path a deletion would act on: its deepest existing ancestor through every symbolic link, followed by the
    /// components that do not exist yet (a file a torrent has not created). False when nothing can be resolved, when a
    /// component cannot be read, or when a missing component is a dangling symbolic link, whose target a later write could
    /// create anywhere (whole-review P1 9).
    /// </summary>
    public bool TryResolveForDeletion(string path, out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var current = Path.GetFullPath(path);
            var missing = new Stack<string>();
            while (true)
            {
                switch (Probe(current))
                {
                    case PathPresence.Present:
                        if (!TryCanonicalize(current, out var canonical)) return false;
                        resolvedPath = missing.Aggregate(canonical, (prefix, name) => prefix.TrimEnd('/') + "/" + name);
                        return true;
                    case PathPresence.Unknown:
                        return false;
                }

                if (new FileInfo(current).LinkTarget is not null) return false;
                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || parent == current) return false;
                missing.Push(Path.GetFileName(current));
                current = parent;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Resolves an existing path through every symbolic-link segment.</summary>
    public bool TryCanonicalize(string path, out string canonicalPath)
    {
        canonicalPath = string.Empty;
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            canonicalPath = RealPath(Path.GetFullPath(path)) ?? string.Empty;
            return canonicalPath.Length > 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reports whether a path exists. Only a missing file or directory counts as absent; permission or
    /// I/O errors are unknown, so an unreadable mount is never mistaken for a removed file.
    /// </summary>
    public PathPresence Probe(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return PathPresence.Present;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return PathPresence.Absent;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException)
        {
            return PathPresence.Unknown;
        }
    }

    /// <summary>
    /// Reports whether this process may remove the file: its directory must be writable and searchable.
    /// A read-only mount fails this check even for root.
    /// </summary>
    public bool CanUnlink(string path)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(path)) return false;
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        return !string.IsNullOrEmpty(directory) && NativeMethods.Access(directory, AccessWrite | AccessExecute) == 0;
    }

    /// <summary>
    /// Reports whether this process may create entries in an existing directory (P1.FU24): writable and searchable. A
    /// read-only mount fails this check even for root.
    /// </summary>
    public bool CanCreateIn(string directory)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(directory)) return false;
        return NativeMethods.Access(directory, AccessWrite | AccessExecute) == 0;
    }

    /// <summary>
    /// Creates a hardlink with <c>link(2)</c> (P5.I4). Never copies: a failure is reported with its errno and nothing
    /// else is attempted.
    /// </summary>
    public HardlinkResult Link(string source, string destination)
    {
        if (!OperatingSystem.IsLinux()) return new(false, -1);
        return NativeMethods.Link(source, destination) == 0
            ? new(true, 0)
            : new(false, Marshal.GetLastPInvokeError());
    }

    /// <summary>Reads free and total bytes of the filesystem holding <paramref name="path"/> with <c>statvfs</c> (P6.M1).</summary>
    public bool TryGetFreeSpace(string path, out ulong freeBytes, out ulong totalBytes)
    {
        freeBytes = totalBytes = 0;
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(path)) return false;
        // struct statvfs on 64-bit Linux: f_bsize, f_frsize, f_blocks, f_bfree, f_bavail, ... (all 8 bytes wide).
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            for (var offset = 0; offset < 256; offset += sizeof(long)) Marshal.WriteInt64(buffer, offset, 0);
            if (NativeMethods.StatVfs(path, buffer) != 0) return false;
            var fragment = unchecked((ulong)Marshal.ReadInt64(buffer, 8));
            if (fragment == 0) fragment = unchecked((ulong)Marshal.ReadInt64(buffer, 0));
            var blocks = unchecked((ulong)Marshal.ReadInt64(buffer, 16));
            var available = unchecked((ulong)Marshal.ReadInt64(buffer, 32));
            totalBytes = blocks * fragment;
            freeBytes = available * fragment;
            return totalBytes > 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private const int ErrorExists = 17;

    /// <summary>
    /// Creates one directory with <c>mkdir(2)</c>, which fails when anything already has the name, so a directory another process
    /// made meanwhile is never taken for the caller's own (prod safety review 2, finding 8). Returns the new directory's device and
    /// inode, or null when it was not made here: <paramref name="existed"/> is then true when the name was already there, false
    /// when the directory could not be made. Off Linux the directory is made as before and never called the caller's own.
    /// </summary>
    public string? CreateOwnDirectory(string path, out bool existed)
    {
        existed = false;
        if (!OperatingSystem.IsLinux())
        {
            existed = Directory.Exists(path);
            if (!existed) Directory.CreateDirectory(path);
            return null;
        }

        if (NativeMethods.MakeDirectory(path, 0x1ff) != 0)
        {
            existed = Marshal.GetLastPInvokeError() == ErrorExists;
            return null;
        }

        return TryGetDirectoryId(path, out var id) ? id : null;
    }

    /// <summary>
    /// Removes a directory the caller made with <see cref="CreateOwnDirectory"/>, only while it is still that same directory
    /// (<paramref name="identity"/>) and empty; anything else is left alone.
    /// </summary>
    public bool RemoveOwnDirectory(string path, string identity)
    {
        if (!OperatingSystem.IsLinux() || !TryGetDirectoryId(path, out var current) || current != identity) return false;
        return NativeMethods.RemoveDirectory(path) == 0;
    }

    private const int AccessWrite = 2;
    private const int AccessExecute = 1;
    private const int AtSymlinkNoFollow = 0x100;
    private const int OpenPath = 0x200000;
    private const int ErrorNoEntry = 2;

    // O_DIRECTORY, O_NOFOLLOW and O_CLOEXEC differ between x86-64 and the generic (ARM) Linux ABI.
    private static int DirectoryFlags => RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.X86
        ? OpenPath | 0x10000 | 0x20000 | 0x80000
        : OpenPath | 0x4000 | 0x8000 | 0x80000;

    /// <summary>
    /// Unlinks the verified file (P3.T12). Every directory from <c>/</c> down is opened relative to its parent without
    /// following symbolic links, so a directory swapped for a symlink before the walk cannot redirect the unlink; the final
    /// name is checked, through that pinned folder, to be the very file with the same content fingerprint (device, inode,
    /// birth time, size and modification time, <see cref="UnixFileSnapshot.FileFingerprint"/>) just before the unlink, so a
    /// same-name replacement and a rewrite in place made before that check are both detected and kept (prod safety review 2,
    /// finding 6).
    /// </summary>
    /// <remarks>
    /// The check and the unlink are two system calls (<c>statx</c>, then <c>unlinkat</c> on the same folder descriptor), not
    /// one: a replacement made in that instant is unlinked instead, and a folder moved after the walk is unlinked from in its
    /// new place (Codex delta review 9, P3 8). The two calls run back to back with nothing between them.
    /// </remarks>
    public PinnedUnlinkResult UnlinkPinned(string canonicalPath, string expectedFingerprint)
    {
        if (!OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(canonicalPath))
            return PinnedUnlinkResult.Failed("Pinned unlink needs Linux and a canonical path.");
        var segments = canonicalPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(segment => segment is "." or ".."))
            return PinnedUnlinkResult.Failed("The canonical path is not a file path.");
        var directory = NativeMethods.Open("/", DirectoryFlags, 0);
        if (directory < 0) return PinnedUnlinkResult.Failed($"Opening / failed ({Marshal.GetLastPInvokeError()}).");
        try
        {
            foreach (var segment in segments[..^1])
            {
                var next = NativeMethods.OpenAt(directory, segment, DirectoryFlags, 0);
                var error = Marshal.GetLastPInvokeError();
                NativeMethods.Close(directory);
                directory = next;
                if (directory < 0)
                    return error == ErrorNoEntry
                        ? PinnedUnlinkResult.Replaced("A parent directory of the media file is gone.")
                        : PinnedUnlinkResult.Replaced($"A parent directory changed or became a link ({error}).");
            }

            var name = segments[^1];
            if (!TryReadIdentity(directory, name, out var identity, out var fingerprint, out var isRegular))
                return PinnedUnlinkResult.Replaced("The media file is gone or unreadable at unlink time.");
            if (!isRegular || !string.Equals(identity + "|" + fingerprint, expectedFingerprint, StringComparison.Ordinal))
                return PinnedUnlinkResult.Replaced(isRegular && expectedFingerprint.StartsWith(identity + "|", StringComparison.Ordinal)
                    ? "The media file was rewritten since it was checked."
                    : "A different file now has the media file's name.");
            if (NativeMethods.UnlinkAt(directory, name, 0) != 0)
                return PinnedUnlinkResult.Failed($"unlinkat failed ({Marshal.GetLastPInvokeError()}).");
            return PinnedUnlinkResult.Unlinked;
        }
        finally
        {
            if (directory >= 0) NativeMethods.Close(directory);
        }
    }

    private const int AtEmptyPath = 0x1000;

    /// <summary>
    /// Reads one directory entry through descriptors: every directory from <c>/</c> down is opened relative to its parent
    /// without following symbolic links, the final entry is read with <c>statx</c> without following it, and each directory
    /// on the way is identified by device and inode, so a folder reached under another name is recognised (retention's guard
    /// for kept downloads). Nothing is changed.
    /// </summary>
    public EntryInspection InspectEntry(string canonicalPath)
    {
        if (!OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(canonicalPath))
            return EntryInspection.Unreadable("Reading a download needs Linux and a canonical path.");
        var segments = canonicalPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(segment => segment is "." or ".."))
            return EntryInspection.Unreadable("The path is not a file path.");
        var ancestors = new List<string>(segments.Length);
        var directory = NativeMethods.Open("/", DirectoryFlags, 0);
        if (directory < 0) return EntryInspection.Unreadable($"Opening / failed ({Marshal.GetLastPInvokeError()}).");
        try
        {
            if (DirectoryId(directory) is { } rootId) ancestors.Add(rootId);
            foreach (var segment in segments[..^1])
            {
                var next = NativeMethods.OpenAt(directory, segment, DirectoryFlags, 0);
                var error = Marshal.GetLastPInvokeError();
                NativeMethods.Close(directory);
                directory = next;
                if (directory < 0)
                    return error == ErrorNoEntry ? EntryInspection.Gone
                        : EntryInspection.Unreadable($"A folder on its path changed or is a link ({error}).");
                if (DirectoryId(directory) is { } id) ancestors.Add(id);
            }

            var buffer = Marshal.AllocHGlobal(256);
            try
            {
                for (var offset = 0; offset < 256; offset += sizeof(long)) Marshal.WriteInt64(buffer, offset, 0);
                if (NativeMethods.Statx(directory, segments[^1], AtSymlinkNoFollow, StatxBasicStats | StatxBirthTime, buffer) != 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    return error == ErrorNoEntry ? EntryInspection.Gone : EntryInspection.Unreadable($"statx failed ({error}).");
                }

                var mode = unchecked((ushort)Marshal.ReadInt16(buffer, 28));
                return new EntryInspection(true, (mode & 0xF000) == 0x8000, Identity(buffer),
                    unchecked((long)(ulong)Marshal.ReadInt64(buffer, 40)), unchecked((uint)Marshal.ReadInt32(buffer, 16)),
                    DescriptorPath(directory), ancestors, null);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            if (directory >= 0) NativeMethods.Close(directory);
        }
    }

    private const int ErrorNotDirectory = 20;
    private const int ErrorLoop = 40;

    private static bool IsX86 => RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.X86;

    // O_RDONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC: a link is refused, and a FIFO or device opens without waiting for a writer.
    private static int MarkedFileFlags => (IsX86 ? 0x20000 : 0x8000) | 0x800 | 0x80000;

    // O_PATH | O_DIRECTORY | O_CLOEXEC: a configured library folder, its links followed as the library itself reads it.
    private static int LocationFlags => OpenPath | (IsX86 ? 0x10000 : 0x4000) | 0x80000;

    /// <summary>
    /// Whether the file at <paramref name="path"/> is a regular file (not a link, FIFO or device) of at most
    /// <paramref name="maxBytes"/> whose first bytes are <paramref name="head"/>; null when it could not be read. Nothing is
    /// changed. On Linux it is read through one no-follow, non-blocking handle; elsewhere by its path, as a plain file read.
    /// </summary>
    public bool? ReadsAsMarked(string path, ReadOnlySpan<byte> head, long maxBytes)
    {
        if (!Path.IsPathFullyQualified(path)) return false;
        if (!OperatingSystem.IsLinux()) return ReadsAsMarkedPortable(path, head, maxBytes);
        var file = NativeMethods.Open(path, MarkedFileFlags, 0);
        if (file < 0) return Marshal.GetLastPInvokeError() is ErrorNoEntry or ErrorLoop ? false : null;
        using var handle = new SafeFileHandle(file, true);
        return ReadMarked(handle, head, maxBytes, false, out _);
    }

    private static bool? ReadsAsMarkedPortable(string path, ReadOnlySpan<byte> head, long maxBytes)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null || info.Length > maxBytes || info.Length < head.Length) return false;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.None);
            var read = new byte[head.Length];
            var total = 0;
            while (total < read.Length)
            {
                var count = stream.Read(read, total, read.Length - total);
                if (count == 0) return false;
                total += count;
            }

            return read.AsSpan().SequenceEqual(head);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Opens a library location once, as configured (its links followed this once), and holds it by descriptor, so every folder
    /// and file reached below it is reached in that one tree, whatever happens to its name meanwhile; null when it is not a folder
    /// that can be opened, or off Linux.
    /// </summary>
    public PinnedFolder? PinLocation(string location)
    {
        if (!OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(location)) return null;
        var directory = NativeMethods.Open(location, LocationFlags, 0);
        return directory < 0 ? null : new PinnedFolder(directory);
    }

    /// <summary>
    /// A folder held by descriptor (<see cref="PinLocation"/>): its contents are listed through the descriptor, its subfolders opened
    /// relative to it without following a link, and its marked files checked and removed through it.
    /// </summary>
    public sealed class PinnedFolder : IDisposable
    {
        private int descriptor;

        internal PinnedFolder(int descriptor) => this.descriptor = descriptor;

        /// <summary>A path that names this folder itself, through its descriptor, for listing what is in it.</summary>
        public string ListingPath => $"/proc/self/fd/{descriptor}";

        /// <summary>
        /// Opens the folder <paramref name="name"/> in this one without following a link; null with <paramref name="failed"/>
        /// false when it is gone or is a link (nothing of the walk is there), null with it true when it could not be opened.
        /// </summary>
        public PinnedFolder? OpenFolder(string name, out bool failed)
        {
            failed = false;
            if (!IsName(name)) return null;
            var next = NativeMethods.OpenAt(descriptor, name, DirectoryFlags, 0);
            if (next >= 0) return new PinnedFolder(next);
            failed = Marshal.GetLastPInvokeError() is not (ErrorNoEntry or ErrorNotDirectory or ErrorLoop);
            return null;
        }

        /// <summary>The device and inode of this folder, for telling the names it is reached under apart; null when unreadable.</summary>
        public string? Identity => DirectoryId(descriptor);

        /// <summary>
        /// Whether there is a folder <paramref name="name"/> in this one, a link to one followed as Jellyfin's own check follows it;
        /// null when that could not be read (an error is not an absence).
        /// </summary>
        public bool? HasFolder(string name)
        {
            if (!IsName(name)) return false;
            var buffer = Marshal.AllocHGlobal(256);
            try
            {
                for (var offset = 0; offset < 256; offset += sizeof(long)) Marshal.WriteInt64(buffer, offset, 0);
                if (NativeMethods.Statx(descriptor, name, 0, StatxBasicStats, buffer) != 0)
                    return Marshal.GetLastPInvokeError() is ErrorNoEntry or ErrorNotDirectory ? false : null;
                // A type the filesystem did not report (STATX_TYPE missing from the mask) is no answer either way.
                if ((unchecked((uint)Marshal.ReadInt32(buffer, 0)) & StatxType) == 0) return null;
                return (unchecked((ushort)Marshal.ReadInt16(buffer, 28)) & 0xF000) == 0x4000;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        /// <summary>Whether the file <paramref name="name"/> in this folder reads as marked (see <see cref="ReadsAsMarked"/>); null when unreadable.</summary>
        public bool? ReadsAsMarked(string name, ReadOnlySpan<byte> head, long maxBytes)
        {
            if (!IsName(name)) return false;
            var file = NativeMethods.OpenAt(descriptor, name, MarkedFileFlags, 0);
            if (file < 0) return Marshal.GetLastPInvokeError() is ErrorNoEntry or ErrorLoop ? false : null;
            using var handle = new SafeFileHandle(file, true);
            return ReadMarked(handle, head, maxBytes, false, out _);
        }

        /// <summary>
        /// Removes the file <paramref name="name"/> in this folder when it is a marked file: opened without following a link and
        /// without blocking, on that one handle a regular file with one link, at most <paramref name="maxBytes"/>, starting with
        /// <paramref name="head"/>; with that handle still open, the name is read again and must still be that file, and only then
        /// unlinked. Nothing that cannot be read is called kept: a read that fails is <see cref="MarkedRemoval.Failed"/>.
        /// </summary>
        /// <remarks>
        /// The open file is read again after its first bytes, and the name must then still be that file with the same size, times
        /// and status change time (prod safety review 2, finding 6), so a write after the read is detected and kept. The last check
        /// and the unlink are still two system calls (<c>statx</c>, then <c>unlinkat</c> on this folder's descriptor), as in
        /// <see cref="UnlinkPinned"/>: a file renamed into the name in that instant is unlinked instead. Accepted for the one-time
        /// clean-up of the stubs line's files at start.
        /// </remarks>
        public MarkedRemoval RemoveMarked(string name, ReadOnlySpan<byte> head, long maxBytes)
        {
            if (!IsName(name)) return MarkedRemoval.Kept;
            var file = NativeMethods.OpenAt(descriptor, name, MarkedFileFlags, 0);
            if (file < 0) return Marshal.GetLastPInvokeError() is ErrorNoEntry or ErrorLoop ? MarkedRemoval.Kept : MarkedRemoval.Failed;
            using var handle = new SafeFileHandle(file, true);
            switch (ReadMarked(handle, head, maxBytes, true, out var identity))
            {
                case null: return MarkedRemoval.Failed;
                case false: return MarkedRemoval.Kept;
            }

            var buffer = Marshal.AllocHGlobal(256);
            try
            {
                // The open file is read again after its first bytes were: a write meanwhile changed it, and it is kept (prod
                // safety review 2, finding 6).
                for (var offset = 0; offset < 256; offset += sizeof(long)) Marshal.WriteInt64(buffer, offset, 0);
                if (NativeMethods.Statx((int)handle.DangerousGetHandle(), string.Empty, AtEmptyPath | AtSymlinkNoFollow,
                        StatxBasicStats | StatxBirthTime, buffer) != 0)
                    return MarkedRemoval.Failed;
                if (!string.Equals(WriteState(buffer), identity, StringComparison.Ordinal)) return MarkedRemoval.Kept;
                for (var offset = 0; offset < 256; offset += sizeof(long)) Marshal.WriteInt64(buffer, offset, 0);
                if (NativeMethods.Statx(descriptor, name, AtSymlinkNoFollow, StatxBasicStats | StatxBirthTime, buffer) != 0)
                    return Marshal.GetLastPInvokeError() == ErrorNoEntry ? MarkedRemoval.Kept : MarkedRemoval.Failed;
                // A type or inode the filesystem did not report cannot prove the name is still that file.
                if ((unchecked((uint)Marshal.ReadInt32(buffer, 0)) & StatxTypeAndInode) != StatxTypeAndInode) return MarkedRemoval.Failed;
                var mode = unchecked((ushort)Marshal.ReadInt16(buffer, 28));
                // The name must still be that file, unchanged since it was read: same identity, size, times and status change.
                if ((mode & 0xF000) != 0x8000 || !string.Equals(WriteState(buffer), identity, StringComparison.Ordinal)) return MarkedRemoval.Kept;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            if (NativeMethods.UnlinkAt(descriptor, name, 0) == 0) return MarkedRemoval.Removed;
            return Marshal.GetLastPInvokeError() == ErrorNoEntry ? MarkedRemoval.Kept : MarkedRemoval.Failed;
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (descriptor < 0) return;
            NativeMethods.Close(descriptor);
            descriptor = -1;
        }

        private static bool IsName(string name) => name.Length > 0 && name is not ("." or "..") && !name.Contains('/');
    }

    /// <summary>
    /// Whether an open file is a regular file (with one link, when asked) of at most a size, starting with the given bytes; null when
    /// unreadable, or when the filesystem did not report its type or size (and, when asked for one link, its link count and inode).
    /// </summary>
    private static bool? ReadMarked(SafeFileHandle handle, ReadOnlySpan<byte> head, long maxBytes, bool singleLink, out string identity)
    {
        identity = string.Empty;
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            for (var offset = 0; offset < 256; offset += sizeof(long)) Marshal.WriteInt64(buffer, offset, 0);
            if (NativeMethods.Statx((int)handle.DangerousGetHandle(), string.Empty, AtEmptyPath | AtSymlinkNoFollow,
                    StatxBasicStats | StatxBirthTime, buffer) != 0)
                return null;
            var mask = unchecked((uint)Marshal.ReadInt32(buffer, 0));
            var mode = unchecked((ushort)Marshal.ReadInt16(buffer, 28));
            var links = unchecked((uint)Marshal.ReadInt32(buffer, 16));
            var size = Marshal.ReadInt64(buffer, 40);
            if ((mask & StatxType) == 0) return null;
            if ((mode & 0xF000) != 0x8000) return false;
            // StatxRequiredStats: the link count, inode and size an unlink is decided on.
            var needed = singleLink ? StatxRequiredStats : StatxSize;
            if ((mask & needed) != needed) return null;
            if (size > maxBytes || size < head.Length || (singleLink && links != 1)) return false;
            identity = WriteState(buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        try
        {
            var read = new byte[head.Length];
            var total = 0;
            while (total < read.Length)
            {
                var count = RandomAccess.Read(handle, read.AsSpan(total), total);
                if (count == 0) return false;
                total += count;
            }

            return read.AsSpan().SequenceEqual(head);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The device and inode of a directory, following links, for comparing folders reached under different names.</summary>
    public bool TryGetDirectoryId(string path, out string id)
    {
        id = string.Empty;
        if (!OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(path)) return false;
        var directory = NativeMethods.Open(path, OpenPath | 0x80000, 0);
        if (directory < 0) return false;
        try
        {
            id = DirectoryId(directory) ?? string.Empty;
            return id.Length > 0;
        }
        finally
        {
            NativeMethods.Close(directory);
        }
    }

    private static string? DirectoryId(int descriptor)
    {
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            for (var offset = 0; offset < 256; offset += sizeof(long)) Marshal.WriteInt64(buffer, offset, 0);
            if (NativeMethods.Statx(descriptor, string.Empty, AtEmptyPath | AtSymlinkNoFollow, StatxBasicStats, buffer) != 0) return null;
            // Only a directory whose inode the filesystem reported (STATX_TYPE and STATX_INO in the mask) has an identity here.
            var mask = unchecked((uint)Marshal.ReadInt32(buffer, 0));
            var mode = unchecked((ushort)Marshal.ReadInt16(buffer, 28));
            if ((mask & StatxTypeAndInode) != StatxTypeAndInode || (mode & 0xF000) != 0x4000) return null;
            var inode = unchecked((ulong)Marshal.ReadInt64(buffer, 32));
            var major = unchecked((uint)Marshal.ReadInt32(buffer, 136));
            var minor = unchecked((uint)Marshal.ReadInt32(buffer, 140));
            return $"{major:x8}:{minor:x8}:{inode:x16}";
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>Where an open directory is now, read from the kernel through its descriptor.</summary>
    private static string? DescriptorPath(int descriptor)
    {
        var buffer = new byte[PathMax];
        var length = NativeMethods.ReadLink($"/proc/self/fd/{descriptor}", buffer, buffer.Length);
        return length > 0 ? System.Text.Encoding.UTF8.GetString(buffer, 0, (int)length) : null;
    }

    /// <summary>
    /// Device and inode, plus the birth time where the filesystem records one (else the modification time):
    /// a freed inode number is often reused at once, so device and inode alone cannot tell a same-name
    /// replacement from the original (P3.T12).
    /// </summary>
    /// <summary>Size and modification time, the content half of <see cref="UnixFileSnapshot.FileFingerprint"/>.</summary>
    private static string ContentStamp(IntPtr statx)
    {
        var size = unchecked((ulong)Marshal.ReadInt64(statx, 40));
        var modifiedSeconds = Marshal.ReadInt64(statx, 112);
        var modifiedNanoseconds = unchecked((uint)Marshal.ReadInt32(statx, 120));
        return $"{size:x}:{modifiedSeconds:x}.{modifiedNanoseconds:x8}";
    }

    /// <summary>
    /// Everything a write changes, for a check made within one short window: identity, size, modification time and the status
    /// change time, which no writer can set back.
    /// </summary>
    private static string WriteState(IntPtr statx) =>
        Identity(statx) + "|" + ContentStamp(statx) + "|c" + Marshal.ReadInt64(statx, 96).ToString("x", System.Globalization.CultureInfo.InvariantCulture) +
        "." + unchecked((uint)Marshal.ReadInt32(statx, 104)).ToString("x8", System.Globalization.CultureInfo.InvariantCulture);

    private static string Identity(IntPtr statx)
    {
        var mask = unchecked((uint)Marshal.ReadInt32(statx, 0));
        var inode = unchecked((ulong)Marshal.ReadInt64(statx, 32));
        var deviceMajor = unchecked((uint)Marshal.ReadInt32(statx, 136));
        var deviceMinor = unchecked((uint)Marshal.ReadInt32(statx, 140));
        var hasBirth = (mask & StatxBirthTime) != 0;
        var timeOffset = hasBirth ? 80 : 112;
        var seconds = Marshal.ReadInt64(statx, timeOffset);
        var nanoseconds = unchecked((uint)Marshal.ReadInt32(statx, timeOffset + 8));
        return $"{deviceMajor:x8}:{deviceMinor:x8}:{inode:x16}:{(hasBirth ? 'b' : 'm')}{seconds:x}.{nanoseconds:x8}";
    }

    private static bool TryReadIdentity(int directory, string name, out string identity, out string contentStamp, out bool isRegular)
    {
        identity = string.Empty;
        contentStamp = string.Empty;
        isRegular = false;
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            for (var offset = 0; offset < 256; offset += sizeof(long)) Marshal.WriteInt64(buffer, offset, 0);
            if (NativeMethods.Statx(directory, name, AtSymlinkNoFollow, StatxBasicStats | StatxBirthTime, buffer) != 0)
                return false;
            var mode = unchecked((ushort)Marshal.ReadInt16(buffer, 28));
            isRegular = (mode & 0xF000) == 0x8000;
            identity = Identity(buffer);
            contentStamp = ContentStamp(buffer);
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // realpath writes into a caller-owned PATH_MAX buffer: freeing a libc-allocated result from managed code
    // aborted the host with "free(): invalid pointer" inside Jellyfin (P3.T18).
    private const int PathMax = 4096;

    private static string? RealPath(string path)
    {
        var buffer = Marshal.AllocHGlobal(PathMax);
        try
        {
            return NativeMethods.RealPath(path, buffer) == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static partial class NativeMethods
    {
        [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        internal static partial int Statx(int directoryFileDescriptor, string path, int flags, uint mask, IntPtr buffer);

        [LibraryImport("libc", EntryPoint = "realpath", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        internal static partial IntPtr RealPath(string path, IntPtr resolvedPath);

        [LibraryImport("libc", EntryPoint = "access", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        internal static partial int Access(string path, int mode);

        [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        internal static partial int Open(string path, int flags, uint mode);

        [LibraryImport("libc", EntryPoint = "openat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        internal static partial int OpenAt(int directoryFileDescriptor, string path, int flags, uint mode);

        [LibraryImport("libc", EntryPoint = "unlinkat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        internal static partial int UnlinkAt(int directoryFileDescriptor, string path, int flags);

        [LibraryImport("libc", EntryPoint = "readlink", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        internal static partial nint ReadLink(string path, byte[] buffer, nint size);

        [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
        internal static partial int Close(int fileDescriptor);

        [LibraryImport("libc", EntryPoint = "link", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        internal static partial int Link(string existing, string created);

        [LibraryImport("libc", EntryPoint = "statvfs", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        internal static partial int StatVfs(string path, IntPtr buffer);

        [LibraryImport("libc", EntryPoint = "rmdir", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        internal static partial int RemoveDirectory(string path);

        [LibraryImport("libc", EntryPoint = "mkdir", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        internal static partial int MakeDirectory(string path, uint mode);
    }
}

/// <summary>The outcome of one <c>link(2)</c> call.</summary>
/// <param name="Linked">True when the new name was created.</param>
/// <param name="Errno">The errno when it was not.</param>
public readonly record struct HardlinkResult(bool Linked, int Errno)
{
    /// <summary>EXDEV: the two paths are on different mounts.</summary>
    public bool CrossDevice => Errno == 18;

    /// <summary>EEXIST: the destination name already exists.</summary>
    public bool Exists => Errno == 17;
}

/// <summary>What retention's guard for kept downloads read about one directory entry.</summary>
/// <param name="Found">Whether the entry exists.</param>
/// <param name="IsRegular">Whether it is a regular file.</param>
/// <param name="Identity">Its device, inode and birth time.</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="LinkCount">How many names share its data.</param>
/// <param name="Folder">Its folder as the kernel reports the descriptor that reached it.</param>
/// <param name="FolderIds">The device and inode of every folder from <c>/</c> down to its own.</param>
/// <param name="Error">Why it could not be read, when it could not.</param>
public sealed record EntryInspection(bool Found, bool IsRegular, string Identity, long Size, uint LinkCount, string? Folder,
    IReadOnlyList<string> FolderIds, string? Error)
{
    /// <summary>Nothing is at the path any more.</summary>
    public static EntryInspection Gone { get; } = new(false, false, string.Empty, 0, 0, null, [], null);

    /// <summary>The path could not be read; retention refuses.</summary>
    public static EntryInspection Unreadable(string error) => new(false, false, string.Empty, 0, 0, null, [], error);
}

/// <summary>The outcome of a pinned unlink.</summary>
/// <param name="Removed">True when the name was unlinked after it last checked as the verified file (the check and the unlink are separate system calls).</param>
/// <param name="IsReplacement">True when the path now leads to a different file or directory chain.</param>
/// <param name="Detail">Why nothing was removed.</param>
public readonly record struct PinnedUnlinkResult(bool Removed, bool IsReplacement, string? Detail)
{
    /// <summary>The verified file was unlinked.</summary>
    public static PinnedUnlinkResult Unlinked => new(true, false, null);

    /// <summary>The path leads somewhere else now; nothing was removed.</summary>
    public static PinnedUnlinkResult Replaced(string detail) => new(false, true, detail);

    /// <summary>The unlink could not be attempted or failed; nothing was removed.</summary>
    public static PinnedUnlinkResult Failed(string detail) => new(false, false, detail);
}

/// <summary>The outcome of removing a marked file (<see cref="UnixFileInspector.PinnedFolder.RemoveMarked"/>).</summary>
public enum MarkedRemoval
{
    /// <summary>The marked file was unlinked.</summary>
    Removed,

    /// <summary>Nothing was removed: the file is not a marked regular file with one link, is gone, or was replaced.</summary>
    Kept,

    /// <summary>The file could not be read or checked; nothing was removed.</summary>
    Failed
}

/// <summary>Whether a path exists, is gone, or could not be determined.</summary>
public enum PathPresence
{
    /// <summary>The path exists.</summary>
    Present,

    /// <summary>The path does not exist (ENOENT).</summary>
    Absent,

    /// <summary>Existence could not be determined, for example because the mount is unreadable.</summary>
    Unknown
}

/// <summary>One immutable observation of a Linux regular file.</summary>
/// <param name="CanonicalPath">The path after resolving all symbolic-link segments.</param>
/// <param name="PhysicalIdentity">The filesystem device and inode identity.</param>
/// <param name="HardlinkCount">The inode's current hardlink count.</param>
/// <param name="LogicalBytes">The file's logical size.</param>
public readonly record struct UnixFileSnapshot(
    string CanonicalPath,
    string PhysicalIdentity,
    uint HardlinkCount,
    ulong LogicalBytes)
{
    /// <summary>Gets the file's size and modification time, which change when it is rewritten in place (RET3-R3).</summary>
    public string ContentStamp { get; init; } = string.Empty;

    /// <summary>
    /// Gets which file this is and which bytes it holds: the physical identity (device, inode, birth time), the size and the
    /// modification time. Deleting and rewriting a file at the same path changes the inode; copying over it in place
    /// changes the size or the modification time (RET3-R3).
    /// </summary>
    public string FileFingerprint => PhysicalIdentity + "|" + ContentStamp;
}
