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
                snapshot = new UnixFileSnapshot(resolved, Identity(buffer), linkCount, size)
                {
                    ContentStamp = ContentStamp(buffer),
                    WriteStamp = WriteState(buffer)
                };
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

    private const string ThinPrefix = ".jellyfinmod-";
    private const int RenameExchange = 2;

    // O_CREAT | O_EXCL | O_RDWR | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC.
    private static int CreateFlags => MarkedFileFlags | 0x40 | 0x80 | 0x2;

    /// <summary>
    /// Puts a file of the same name and size in a file's place that holds only its first <paramref name="head"/> and last <paramref name="tail"/> bytes and
    /// reads as zeros between them, taking no space there, and removes the file itself. Like any delete here it takes one name away: the bytes
    /// stay under every other the file has, or gets meanwhile. The two change places in one step, and only while the file is the very one expected; another that
    /// took its name is put back.
    /// </summary>
    /// <returns>The bytes the disk got back and the identity of the file there now, or null when nothing was changed.</returns>
    public (long Freed, string Identity)? Thin(UnixFileSnapshot expected, long head, long tail)
    {
        var size = checked((long)expected.LogicalBytes);
        if (!OperatingSystem.IsLinux() || head < 0 || tail < 0 || head + tail >= size || Path.GetDirectoryName(expected.CanonicalPath) is not { } folder) return null;
        var name = Path.GetFileName(expected.CanonicalPath);
        var made = ThinPrefix + Guid.NewGuid().ToString("N");
        var directory = NativeMethods.Open(folder, DirectoryFlags, 0);
        if (directory < 0) return null;
        var buffer = Marshal.AllocHGlobal(256);
        var discard = false;
        try
        {
            bool Read(int from, string path) => NativeMethods.Statx(from, path, path.Length == 0 ? AtEmptyPath : AtSymlinkNoFollow, StatxBasicStats | StatxBirthTime, buffer) == 0 &&
                (unchecked((uint)Marshal.ReadInt32(buffer, 0)) & StatxBasicStats) == StatxBasicStats;
            bool Expected() => (unchecked((ushort)Marshal.ReadInt16(buffer, 28)) & 0xF000) == 0x8000 && Marshal.ReadInt64(buffer, 40) == size &&
                string.Equals(Identity(buffer), expected.PhysicalIdentity, StringComparison.Ordinal) &&
                string.Equals(ContentStamp(buffer), expected.ContentStamp, StringComparison.Ordinal);
            var descriptor = NativeMethods.OpenAt(directory, name, MarkedFileFlags, 0);
            if (descriptor < 0) return null;
            using var source = new Microsoft.Win32.SafeHandles.SafeFileHandle(descriptor, true);
            if (!Read(descriptor, string.Empty) || !Expected()) return null;
            var created = NativeMethods.OpenAt(directory, made, CreateFlags, unchecked((uint)Marshal.ReadInt16(buffer, 28)) & 0x1FF);
            if (created < 0) return null;
            discard = true;
            long kept;
            string identity;
            using (var thin = new Microsoft.Win32.SafeHandles.SafeFileHandle(created, true))
            {
                RandomAccess.SetLength(thin, size);
                if (!CopyRange(source, thin, 0, head) || !CopyRange(source, thin, size - tail, tail)) return null;
                RandomAccess.FlushToDisk(thin);
                if (!Read(created, string.Empty)) return null;
                (kept, identity) = (Marshal.ReadInt64(buffer, 48) * 512, Identity(buffer));
            }

            if (NativeMethods.RenameAt2(directory, made, directory, name, RenameExchange) != 0) return null;
            // The file is under the made name now. Anything else took its name at the last moment, or was written: that goes back.
            discard = false;
            if (!Read(directory, made) || !Expected())
            {
                discard = NativeMethods.RenameAt2(directory, made, directory, name, RenameExchange) == 0;
                return null;
            }

            var (blocks, names) = (Marshal.ReadInt64(buffer, 48) * 512, unchecked((uint)Marshal.ReadInt32(buffer, 16)));
            return NativeMethods.UnlinkAt(directory, made, 0) == 0 && names == 1 ? (Math.Max(0, blocks - kept), identity) : (0, identity);
        }
        catch (IOException)
        {
            // The disk is full, or cannot be read: the new file goes again.
            return null;
        }
        finally
        {
            if (discard) _ = NativeMethods.UnlinkAt(directory, made, 0);
            Marshal.FreeHGlobal(buffer);
            _ = NativeMethods.Close(directory);
        }
    }

    private static bool CopyRange(Microsoft.Win32.SafeHandles.SafeFileHandle from, Microsoft.Win32.SafeHandles.SafeFileHandle to, long offset, long length)
    {
        var chunk = new byte[1 << 20];
        for (var end = offset + length; offset < end;)
        {
            var read = RandomAccess.Read(from, chunk.AsSpan(0, (int)Math.Min(chunk.Length, end - offset)), offset);
            if (read == 0) return false;
            RandomAccess.Write(to, chunk.AsSpan(0, read), offset);
            offset += read;
        }

        return true;
    }

    /// <summary>Whether <see cref="Thin"/> would work for this file: tried on a file of its own beside it, which is removed again.</summary>
    public bool CanThin(string file)
    {
        if (!OperatingSystem.IsLinux() || NativeMethods.Access(file, 4) != 0 || Path.GetDirectoryName(file) is not { } folder) return false;
        var path = Path.Combine(folder, ThinPrefix + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllBytes(path, [1, 1, 1]);
            if (!TryInspect(path, out var probe) || Thin(probe, 1, 1) is null) return false;
            // As large as an episode's middle, with nothing in it: some filesystems leave out only long stretches.
            const long Empty = 1L << 28;
            using (var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Write))
            {
                RandomAccess.SetLength(handle, Empty);
                RandomAccess.Write(handle, [1], Empty - 1);
            }

            return AllocatedBytes(path) < Empty / 2;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            RemoveThinLeftovers(folder);
        }
    }

    /// <summary>The space a file takes on the disk, less than its size when a part of it is empty; null when it cannot be read.</summary>
    public long? AllocatedBytes(string path)
    {
        if (!OperatingSystem.IsLinux()) return null;
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            return NativeMethods.Statx(AtFileDescriptorCurrentWorkingDirectory, path, AtSymlinkNoFollow, StatxBasicStats, buffer) == 0 ? Marshal.ReadInt64(buffer, 48) * 512 : null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>Removes what an interrupted <see cref="Thin"/> left in a folder: the new file, or the one it replaced. Called while none runs.</summary>
    public void RemoveThinLeftovers(string folder)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, ThinPrefix + "*"))
                if (Guid.TryParseExact(Path.GetFileName(file)[ThinPrefix.Length..], "N", out _)) File.Delete(file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Asked again with the next one.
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
    /// made meanwhile is never taken for the caller's own (prod safety review 2, finding 8). True when it was made here; otherwise
    /// <paramref name="existed"/> is true when the name was already there, false when the directory could not be made. Off Linux
    /// the directory is made as before and never called the caller's own.
    /// </summary>
    public bool CreateOwnDirectory(string path, out bool existed)
    {
        existed = false;
        if (!OperatingSystem.IsLinux())
        {
            existed = Directory.Exists(path);
            if (!existed) Directory.CreateDirectory(path);
            return false;
        }

        if (NativeMethods.MakeDirectory(path, 0x1ff) == 0) return true;
        existed = Marshal.GetLastPInvokeError() == ErrorExists;
        return false;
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

    /// <summary>The folder in a library location that holds what the plugin took out of that library; Jellyfin's scan skips it.</summary>
    public const string QuarantineFolderName = ".jellyfinmod-quarantine";

    /// <summary>How long a file stays in a quarantine folder before <see cref="PurgeQuarantine"/> deletes it.</summary>
    public static readonly TimeSpan QuarantineDays = TimeSpan.FromDays(7);

    /// <summary>
    /// Moves the verified file into the quarantine folder of the library location <paramref name="canonicalRoot"/> instead of
    /// unlinking it (prod safety fixes review, P1 5). Every directory from <c>/</c> down is opened relative to its parent without
    /// following symbolic links, so a directory swapped for a symlink cannot redirect the move. Just before the move the name must
    /// still be that very file, unwritten since <paramref name="expectedWriteState"/> was read (<see cref="UnixFileSnapshot.WriteStamp"/>:
    /// device, inode, birth time, size, modification time and the status change time, which no writer can set back). After the
    /// move the moved entry is checked again; a file that took the name in the instant between the check and the move is moved
    /// back, or, when the name was taken again, left in the quarantine. Nothing is ever deleted here. The entry is named with
    /// <paramref name="entryId"/> (<see cref="NewQuarantineEntryId"/>), which the caller recorded first, or with a new id.
    /// </summary>
    /// <remarks>
    /// The quarantine folder is made in the library location itself (mode 0700), so it is on the file's filesystem unless a mount
    /// lies between them, in which case the move fails and the file stays. Size and times stand in for the content of a media file:
    /// no copy of its bytes was ever recorded to compare with, and reading gigabytes at each removal is not done.
    /// </remarks>
    public PinnedUnlinkResult QuarantinePinned(string canonicalPath, string canonicalRoot, string expectedWriteState, string? entryId = null)
    {
        if (!OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(canonicalPath) || !Path.IsPathFullyQualified(canonicalRoot))
            return PinnedUnlinkResult.Failed("Moving a file into the quarantine needs Linux and canonical paths.");
        if (entryId is not null && !IsQuarantineEntryId(entryId)) return PinnedUnlinkResult.Failed("The quarantine entry id is not one this server makes.");
        var segments = canonicalPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var rootSegments = canonicalRoot.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(segment => segment is "." or ".."))
            return PinnedUnlinkResult.Failed("The canonical path is not a file path.");
        if (rootSegments.Length == 0 || rootSegments.Length >= segments.Length || !rootSegments.SequenceEqual(segments[..rootSegments.Length]))
            return PinnedUnlinkResult.Failed("The file is not inside the library folder its quarantine would be made in.");
        var directory = NativeMethods.Open("/", DirectoryFlags, 0);
        if (directory < 0) return PinnedUnlinkResult.Failed($"Opening / failed ({Marshal.GetLastPInvokeError()}).");
        var quarantine = -1;
        try
        {
            for (var depth = 0; depth < segments.Length - 1; depth++)
            {
                var next = NativeMethods.OpenAt(directory, segments[depth], DirectoryFlags, 0);
                var error = Marshal.GetLastPInvokeError();
                NativeMethods.Close(directory);
                directory = next;
                if (directory < 0)
                    return error == ErrorNoEntry
                        ? PinnedUnlinkResult.Replaced("A parent directory of the media file is gone.")
                        : PinnedUnlinkResult.Replaced($"A parent directory changed or became a link ({error}).");
                if (depth + 1 == rootSegments.Length && (quarantine = OpenQuarantine(directory)) < 0)
                    return PinnedUnlinkResult.Failed("The quarantine folder could not be made or opened in the library folder.");
            }

            return MoveVerified(directory, segments[^1], quarantine, expectedWriteState, null, entryId);
        }
        finally
        {
            if (directory >= 0) NativeMethods.Close(directory);
            if (quarantine >= 0) NativeMethods.Close(quarantine);
        }
    }

    /// <summary>
    /// Deletes the files the quarantine folder of <paramref name="canonicalRoot"/> received before <paramref name="olderThan"/> that
    /// <paramref name="owned"/> says this installation moved there (Astra review, finding 3): only regular files directly in that
    /// folder, reached without following a link, whose names carry the time they were moved there and the seal <see cref="MoveVerified"/>
    /// gave them once the moved file proved to be the one checked, and whose identity and content stamp, read again in the private purge
    /// folder right before the unlink, still match that seal and are claimed by <paramref name="owned"/> (given the identity and the
    /// file's own name). Entries an interrupted purge left in that private folder are taken first, with the same checks (finding 13).
    /// Anything else past its time — a file a move rejected and could not put back, a sealed entry replaced or written since, an
    /// entry another installation's records claim, any name the quarantine did not make — is kept and counted as left; nothing else
    /// is touched, and a folder with no quarantine is left as it is.
    /// </summary>
    public QuarantinePurge PurgeQuarantine(string canonicalRoot, DateTime olderThan, Func<string, string, string, bool> owned)
    {
        if (!OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(canonicalRoot)) return default;
        var segments = canonicalRoot.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(segment => segment is "." or "..")) return default;
        var directory = NativeMethods.Open("/", DirectoryFlags, 0);
        if (directory < 0) return default;
        int purged = 0, left = 0, failed = 0;
        try
        {
            foreach (var segment in segments.Append(QuarantineFolderName))
            {
                var next = NativeMethods.OpenAt(directory, segment, DirectoryFlags, 0);
                NativeMethods.Close(directory);
                directory = next;
                if (directory < 0) return default;
            }

            // Each candidate is first moved into a private folder of the quarantine's own (Codex round 3 delta, #1): the seal and the
            // owner are checked there and the unlink acts there, so nothing that takes the entry's name in the quarantine meanwhile (a
            // restore, an organizer) can be deleted in its place. An entry that no longer matches is moved back, or kept there when its
            // name was taken; nothing in that folder is ever deleted unchecked.
            var staging = OpenQuarantine(directory, PurgeFolderName);
            if (staging < 0) return new(0, 0, 1);
            using var stagingHandle = new SafeFileHandle(staging, true);

            // The quarantine's own names, read before the private folder is emptied: an entry moved back from it below is counted
            // there once, not again here (Astra re-review, P3 12).
            var quarantined = Names(directory);

            // What a purge stopped between its move and its unlink left in the private folder, or a failed unlink (TVR12, e5c9651).
            foreach (var name in Names(staging))
            {
                if (Sealed(name) is { } movedAt && movedAt < olderThan && Purgeable(staging, name, owned, out _))
                {
                    if (NativeMethods.UnlinkAt(staging, name, 0) == 0) purged++;
                    else failed++;
                }
                else
                {
                    // Back where an administrator sees it, when its name is free there; either way it is kept.
                    NativeMethods.RenameAt2(staging, name, directory, name, RenameNoReplace);
                    left++;
                }
            }

            foreach (var name in quarantined)
            {
                if (name == PurgeFolderName) continue;
                var stamp = Stamp(name);
                if (stamp is { } at && at >= olderThan) continue;
                if (stamp is null || Sealed(name) is null || !MatchesSeal(directory, name))
                {
                    left++;
                    continue;
                }

                if (NativeMethods.RenameAt2(directory, name, staging, name, RenameNoReplace) != 0)
                {
                    left++;
                    continue;
                }

                if (Purgeable(staging, name, owned, out _))
                {
                    if (NativeMethods.UnlinkAt(staging, name, 0) == 0) purged++;
                    else failed++;
                }
                else
                {
                    NativeMethods.RenameAt2(staging, name, directory, name, RenameNoReplace);
                    left++;
                }
            }

            return new(purged, left, failed);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new(purged, left, failed + 1);
        }
        finally
        {
            if (directory >= 0) NativeMethods.Close(directory);
        }
    }

    /// <summary>
    /// Deletes one entry of the quarantine folder of <paramref name="canonicalRoot"/> at once, whatever its age: the entry a removal
    /// just recorded as <paramref name="entryId"/>, for an administrator who asked for the file to be deleted and not held. The same
    /// checks as <see cref="PurgeQuarantine"/>, in the same private folder: a sealed, regular file, unchanged since its move, that
    /// <paramref name="owned"/> claims. No other entry is read, moved or deleted. The check and the unlink are two steps, so both folders
    /// must be this process's own and writable by nobody else, or another writer could put its file at the name between them (Astra review
    /// of disk space, P1 3). When it cannot be deleted it stays in, or goes back to, the quarantine for the ordinary purge.
    /// </summary>
    /// <returns>How many hardlinks the file had just before its unlink, or null when nothing was deleted.</returns>
    public uint? PurgeQuarantineEntry(string canonicalRoot, string entryId, Func<string, string, string, bool> owned)
    {
        if (!OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(canonicalRoot) || !IsQuarantineEntryId(entryId)) return null;
        var segments = canonicalRoot.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(segment => segment is "." or "..")) return null;
        var directory = NativeMethods.Open("/", DirectoryFlags, 0);
        if (directory < 0) return null;
        try
        {
            foreach (var segment in segments.Append(QuarantineFolderName))
            {
                var next = NativeMethods.OpenAt(directory, segment, DirectoryFlags, 0);
                NativeMethods.Close(directory);
                directory = next;
                if (directory < 0) return null;
            }

            if (Names(directory).Where(name => name.StartsWith(entryId, StringComparison.Ordinal) && Sealed(name) is not null).ToArray() is not [var entry])
                return null;
            var staging = OpenQuarantine(directory, PurgeFolderName);
            if (staging < 0) return null;
            using var stagingHandle = new SafeFileHandle(staging, true);
            if (!IsPrivate(directory) || !IsPrivate(staging)) return null;
            if (NativeMethods.RenameAt2(directory, entry, staging, entry, RenameNoReplace) != 0) return null;
            if (Purgeable(staging, entry, owned, out var links) && NativeMethods.UnlinkAt(staging, entry, 0) == 0) return links;
            NativeMethods.RenameAt2(staging, entry, directory, entry, RenameNoReplace);
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            if (directory >= 0) NativeMethods.Close(directory);
        }
    }

    /// <summary>
    /// The name a file of this name gets after the quarantine's sealed prefix (<see cref="QuarantineEntryName"/>): the name itself, or
    /// <c>file</c> and its extension when the whole name would pass 255 bytes. What <see cref="PurgeQuarantine"/> hands its owner check.
    /// </summary>
    public static string QuarantinedName(string fileName) =>
        System.Text.Encoding.UTF8.GetByteCount(fileName) + SealedPrefixLength <= 255 ? fileName
            : "file" + (Path.GetExtension(fileName) is { Length: <= 16 } extension ? extension : string.Empty);

    private static string[] Names(int directory) =>
        Directory.EnumerateFileSystemEntries($"/proc/self/fd/{directory}").Select(Path.GetFileName).OfType<string>().ToArray();

    /// <summary>The time a quarantine name says its file was moved there, sealed or not; null for a name the quarantine did not make.</summary>
    private static DateTime? Stamp(string name) =>
        name.Length >= QuarantinePrefixLength && DateTime.TryParseExact(name[..16], QuarantineStampFormat, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var movedAt)
            ? movedAt : null;

    /// <summary>The move time of a sealed quarantine name, or null when the name carries no seal.</summary>
    private static DateTime? Sealed(string name) =>
        name.Length > SealedPrefixLength && name[QuarantinePrefixLength] == '=' && name[SealedPrefixLength - 1] == '-' ? Stamp(name) : null;

    /// <summary>
    /// Whether a staged entry is, as read now without following a link, a regular file matching its seal that <paramref name="owned"/>
    /// claims, given the entry's unique prefix (<see cref="NewQuarantineEntryId"/>), its identity and the file's own name.
    /// <paramref name="links"/> is how many hardlinks the file has.
    /// </summary>
    private static bool Purgeable(int directory, string name, Func<string, string, string, bool> owned, out uint links) =>
        TryReadIdentity(directory, name, out var identity, out var contentStamp, out var regular, out links) && regular &&
        string.Equals(QuarantineSeal(identity + "|" + contentStamp), name[(QuarantinePrefixLength + 1)..(SealedPrefixLength - 1)], StringComparison.Ordinal) &&
        owned(name[..QuarantinePrefixLength], identity, name[SealedPrefixLength..]);

    /// <summary>
    /// A new quarantine entry id: the time and the random part every quarantine name starts with (<c>yyyyMMddTHHmmssZ-</c> and 12 hex
    /// digits). A removal chooses it and records it before its move, which names the entry with it.
    /// </summary>
    public static string NewQuarantineEntryId() =>
        DateTime.UtcNow.ToString(QuarantineStampFormat, System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..12];

    /// <summary>Whether a value is a quarantine entry id as <see cref="NewQuarantineEntryId"/> makes one.</summary>
    public static bool IsQuarantineEntryId(string? value) =>
        value is { Length: QuarantinePrefixLength } && Stamp(value) is not null && value[16] == '-' &&
        value[17..].All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private const string QuarantineStampFormat = "yyyyMMdd'T'HHmmss'Z'";
    private const int RenameNoReplace = 1;
    private const int ErrorCrossDevice = 18;

    /// <summary>Opens the quarantine folder in a folder held by descriptor, making it (0700) when missing, never through a link; -1 when it cannot.</summary>
    private static int OpenQuarantine(int directory, string name = QuarantineFolderName)
    {
        var quarantine = NativeMethods.OpenAt(directory, name, DirectoryFlags, 0);
        if (quarantine >= 0 || Marshal.GetLastPInvokeError() != ErrorNoEntry) return quarantine;
        if (NativeMethods.MakeDirectoryAt(directory, name, 0x1c0) != 0 && Marshal.GetLastPInvokeError() != ErrorExists) return -1;
        return NativeMethods.OpenAt(directory, name, DirectoryFlags, 0);
    }

    /// <summary>Whether a folder held by descriptor belongs to this process's user and nobody else may write to it.</summary>
    private static bool IsPrivate(int directory)
    {
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            // struct statx: the mask at 0, the owner at 20 and the mode at 28.
            return NativeMethods.Statx(directory, string.Empty, AtEmptyPath, StatxBasicStats, buffer) == 0 &&
                (unchecked((uint)Marshal.ReadInt32(buffer, 0)) & StatxBasicStats) == StatxBasicStats &&
                unchecked((uint)Marshal.ReadInt32(buffer, 20)) == NativeMethods.EffectiveUser() &&
                (Marshal.ReadInt16(buffer, 28) & GroupOrOthersWrite) == 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // S_IWGRP | S_IWOTH; with an access list the group bits are the most any of its entries gives.
    private const int GroupOrOthersWrite = 0x12;

    /// <summary>The private folder inside a quarantine an entry is moved into before the purge checks and deletes it.</summary>
    private const string PurgeFolderName = ".purging";

    /// <summary>Length of the time-and-unique part every quarantine name starts with (<c>yyyyMMddTHHmmssZ-</c> and 12 hex digits).</summary>
    private const int QuarantinePrefixLength = 29;

    /// <summary>Length of a sealed name's prefix: the time-and-unique part, <c>=</c>, the 16-digit seal and <c>-</c>.</summary>
    private const int SealedPrefixLength = QuarantinePrefixLength + 18;

    /// <summary>
    /// The name a file gets in the quarantine: the time it was moved, a unique part, then (only once the move is verified) <c>=</c>
    /// and the seal of the verified file, then its own name (shortened when too long). <paramref name="pending"/> is the unsealed
    /// name the move used, whose time and unique part the sealed name keeps.
    /// </summary>
    private static string QuarantineEntryName(string name, string? pending = null, string? seal = null)
    {
        var prefix = (pending?[..QuarantinePrefixLength] ?? NewQuarantineEntryId()) + (seal is null ? "-" : "=" + seal + "-");
        var full = prefix + name;
        return System.Text.Encoding.UTF8.GetByteCount(full) <= 255 ? full
            : prefix + "file" + (Path.GetExtension(name) is { Length: <= 16 } extension ? extension : string.Empty);
    }

    /// <summary>The seal of a verified quarantined file: 16 hex digits of the SHA-256 of its identity and content stamp.</summary>
    private static string QuarantineSeal(string identityAndContent) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identityAndContent)))[..16];

    /// <summary>Whether a sealed quarantine entry is, as read now without following a link, a regular file that matches its seal.</summary>
    private static bool MatchesSeal(int directory, string name) =>
        TryReadIdentity(directory, name, out var identity, out var contentStamp, out var regular, out _) && regular &&
        string.Equals(QuarantineSeal(identity + "|" + contentStamp), name[(QuarantinePrefixLength + 1)..(SealedPrefixLength - 1)], StringComparison.Ordinal);

    /// <summary>
    /// The one move into a quarantine both removals use: the entry <paramref name="name"/> in <paramref name="from"/> must be a regular
    /// file whose write state is still <paramref name="expectedWriteState"/>; it is renamed into <paramref name="quarantine"/> under a
    /// new name; the moved entry must then be that file (identity, size and modification time; the status change time moves with the
    /// rename) and, when <paramref name="sameContent"/> is given, hold the same bytes. Otherwise it is moved back without replacing
    /// anything, or left in the quarantine when its name was taken again. Nothing is deleted.
    /// </summary>
    private static PinnedUnlinkResult MoveVerified(int from, string name, int quarantine, string expectedWriteState,
        Func<int, string, bool>? sameContent, string? entryId = null)
    {
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            for (var offset = 0; offset < 256; offset += sizeof(long)) Marshal.WriteInt64(buffer, offset, 0);
            if (NativeMethods.Statx(from, name, AtSymlinkNoFollow, StatxBasicStats | StatxBirthTime, buffer) != 0)
                return PinnedUnlinkResult.Replaced("The media file is gone or unreadable at the move.");
            var regular = (unchecked((ushort)Marshal.ReadInt16(buffer, 28)) & 0xF000) == 0x8000;
            var state = WriteState(buffer);
            if (!regular || !string.Equals(state, expectedWriteState, StringComparison.Ordinal))
                return PinnedUnlinkResult.Replaced(regular && expectedWriteState.StartsWith(Identity(buffer) + "|", StringComparison.Ordinal)
                    ? "The media file was written to since it was checked."
                    : "A different file now has the media file's name.");

            var target = QuarantineEntryName(name, entryId);
            if (NativeMethods.RenameAt(from, name, quarantine, target) != 0)
            {
                var error = Marshal.GetLastPInvokeError();
                return error switch
                {
                    ErrorNoEntry => PinnedUnlinkResult.Replaced("The media file was gone at the move."),
                    ErrorCrossDevice => PinnedUnlinkResult.Failed("The quarantine folder is on another filesystem than the file; nothing was moved."),
                    _ => PinnedUnlinkResult.Failed($"Moving the file into the quarantine failed ({error}).")
                };
            }

            for (var offset = 0; offset < 256; offset += sizeof(long)) Marshal.WriteInt64(buffer, offset, 0);
            var verified = expectedWriteState[..expectedWriteState.LastIndexOf("|c", StringComparison.Ordinal)];
            var moved = NativeMethods.Statx(quarantine, target, AtSymlinkNoFollow, StatxBasicStats | StatxBirthTime, buffer) == 0 &&
                (unchecked((ushort)Marshal.ReadInt16(buffer, 28)) & 0xF000) == 0x8000 &&
                string.Equals(Identity(buffer) + "|" + ContentStamp(buffer), verified, StringComparison.Ordinal) &&
                (sameContent?.Invoke(quarantine, target) ?? true);
            if (moved)
            {
                // Only a verified entry is sealed, and only a sealed entry is ever purged; when the seal cannot be added the file
                // stays in the quarantine unsealed, kept until someone removes it.
                NativeMethods.RenameAt2(quarantine, target, quarantine, QuarantineEntryName(name, target, QuarantineSeal(verified)), RenameNoReplace);
                return PinnedUnlinkResult.Unlinked;
            }

            return NativeMethods.RenameAt2(quarantine, target, from, name, RenameNoReplace) == 0
                ? PinnedUnlinkResult.Replaced("A different file took the media file's name just before the move; it was moved back.")
                : PinnedUnlinkResult.Failed($"A different file took the media file's name just before the move and stays in the quarantine as {target}; nothing was deleted.");
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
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
        private readonly PinnedFolder? root;
        private int descriptor;
        private int quarantine = -1;

        internal PinnedFolder(int descriptor, PinnedFolder? root = null)
        {
            this.descriptor = descriptor;
            this.root = root;
        }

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
            if (next >= 0) return new PinnedFolder(next, root ?? this);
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
        /// Moves the file <paramref name="name"/> in this folder into the quarantine of the pinned library location (prod safety fixes
        /// review, P1 5) when it is a marked file: opened without following a link and without blocking, on that one handle a regular
        /// file with one link, at most <paramref name="maxBytes"/>, starting with <paramref name="head"/>. Its whole contents are read
        /// through that handle, the handle is read again (a write meanwhile keeps it), and the move then checks that the name is still
        /// that file, unwritten. After the move the moved file must be that file with those same bytes, or it is moved back. Nothing
        /// is ever deleted. Nothing that cannot be read is called kept: a read that fails is <see cref="MarkedRemoval.Failed"/>.
        /// </summary>
        public MarkedRemoval QuarantineMarked(string name, ReadOnlySpan<byte> head, long maxBytes)
        {
            if (!IsName(name)) return MarkedRemoval.Kept;
            var file = NativeMethods.OpenAt(descriptor, name, MarkedFileFlags, 0);
            if (file < 0) return Marshal.GetLastPInvokeError() is ErrorNoEntry or ErrorLoop ? MarkedRemoval.Kept : MarkedRemoval.Failed;
            byte[] content;
            string identity;
            using (var handle = new SafeFileHandle(file, true))
            {
                switch (ReadMarked(handle, head, maxBytes, true, out identity))
                {
                    case null: return MarkedRemoval.Failed;
                    case false: return MarkedRemoval.Kept;
                }

                if (ReadAll(handle, maxBytes) is not { } read) return MarkedRemoval.Failed;
                content = read;
                var buffer = Marshal.AllocHGlobal(256);
                try
                {
                    // The open file is read again after its contents were: a write meanwhile changed it, and it is kept.
                    for (var offset = 0; offset < 256; offset += sizeof(long)) Marshal.WriteInt64(buffer, offset, 0);
                    if (NativeMethods.Statx((int)handle.DangerousGetHandle(), string.Empty, AtEmptyPath | AtSymlinkNoFollow,
                            StatxBasicStats | StatxBirthTime, buffer) != 0)
                        return MarkedRemoval.Failed;
                    if (!string.Equals(WriteState(buffer), identity, StringComparison.Ordinal)) return MarkedRemoval.Kept;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }

            var quarantineDescriptor = (root ?? this).QuarantineDescriptor();
            if (quarantineDescriptor < 0) return MarkedRemoval.Failed;
            var result = MoveVerified(descriptor, name, quarantineDescriptor, identity, (folder, target) =>
            {
                var moved = NativeMethods.OpenAt(folder, target, MarkedFileFlags, 0);
                if (moved < 0) return false;
                using var movedHandle = new SafeFileHandle(moved, true);
                return ReadAll(movedHandle, maxBytes) is { } bytes && bytes.AsSpan().SequenceEqual(content);
            });
            return result.Removed ? MarkedRemoval.Removed : result.IsReplacement ? MarkedRemoval.Kept : MarkedRemoval.Failed;
        }

        /// <summary>The quarantine folder of this pinned location, opened (and made) once; -1 when it cannot be.</summary>
        private int QuarantineDescriptor()
        {
            if (descriptor < 0) return -1;
            if (quarantine < 0) quarantine = OpenQuarantine(descriptor);
            return quarantine;
        }

        private static byte[]? ReadAll(SafeFileHandle handle, long maxBytes)
        {
            try
            {
                var buffer = new byte[maxBytes + 1];
                var total = 0;
                while (total < buffer.Length)
                {
                    var count = RandomAccess.Read(handle, buffer.AsSpan(total), total);
                    if (count == 0) break;
                    total += count;
                }

                return total > maxBytes ? null : buffer[..total];
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return null;
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (quarantine >= 0) NativeMethods.Close(quarantine);
            quarantine = -1;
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

    private static bool TryReadIdentity(int directory, string name, out string identity, out string contentStamp, out bool isRegular, out uint links)
    {
        identity = string.Empty;
        contentStamp = string.Empty;
        isRegular = false;
        links = 0;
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
            links = unchecked((uint)Marshal.ReadInt32(buffer, 16));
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

        [LibraryImport("libc", EntryPoint = "geteuid")]
        internal static partial uint EffectiveUser();

        [LibraryImport("libc", EntryPoint = "link", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        internal static partial int Link(string existing, string created);

        [LibraryImport("libc", EntryPoint = "statvfs", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        internal static partial int StatVfs(string path, IntPtr buffer);


        [LibraryImport("libc", EntryPoint = "mkdir", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        internal static partial int MakeDirectory(string path, uint mode);

        [LibraryImport("libc", EntryPoint = "mkdirat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        internal static partial int MakeDirectoryAt(int directoryFileDescriptor, string path, uint mode);

        [LibraryImport("libc", EntryPoint = "renameat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        internal static partial int RenameAt(int fromDirectory, string from, int toDirectory, string to);

        [LibraryImport("libc", EntryPoint = "renameat2", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        internal static partial int RenameAt2(int fromDirectory, string from, int toDirectory, string to, uint flags);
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

/// <summary>What one purge of a quarantine folder did (<see cref="UnixFileInspector.PurgeQuarantine"/>).</summary>
/// <param name="Purged">Entries deleted: sealed, past their time, unchanged and claimed by this installation's records.</param>
/// <param name="Left">Entries past their time (or of unknown time) kept because they cannot be proved this installation's, unchanged
/// files: another installation's, unsealed, replaced since, or not made by the quarantine.</param>
/// <param name="Failed">Unlinks that failed, and a purge folder that could not be opened; tried again at the next purge.</param>
public readonly record struct QuarantinePurge(int Purged, int Left, int Failed)
{
    /// <summary>Adds two outcomes.</summary>
    public static QuarantinePurge operator +(QuarantinePurge first, QuarantinePurge second) =>
        new(first.Purged + second.Purged, first.Left + second.Left, first.Failed + second.Failed);
}

/// <summary>The outcome of a pinned move into the quarantine (<see cref="UnixFileInspector.QuarantinePinned"/>).</summary>
/// <param name="Removed">True when the verified file was moved into the quarantine and checked there as that file.</param>
/// <param name="IsReplacement">True when the path now leads to a different file or directory chain.</param>
/// <param name="Detail">Why nothing was removed.</param>
public readonly record struct PinnedUnlinkResult(bool Removed, bool IsReplacement, string? Detail)
{
    /// <summary>The verified file left the library: moved into the quarantine, from which it is deleted later.</summary>
    public static PinnedUnlinkResult Unlinked => new(true, false, null);

    /// <summary>The path leads somewhere else now; nothing was removed.</summary>
    public static PinnedUnlinkResult Replaced(string detail) => new(false, true, detail);

    /// <summary>The move could not be attempted or failed; nothing was deleted (see the detail for where the file is).</summary>
    public static PinnedUnlinkResult Failed(string detail) => new(false, false, detail);
}

/// <summary>The outcome of moving a marked file into the quarantine (<see cref="UnixFileInspector.PinnedFolder.QuarantineMarked"/>).</summary>
public enum MarkedRemoval
{
    /// <summary>The marked file was moved into the library location's quarantine.</summary>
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

    /// <summary>
    /// Gets <see cref="FileFingerprint"/> plus the status change time, which every write and every new link moves and nobody can
    /// set back: what <see cref="UnixFileInspector.QuarantinePinned"/> checks just before it moves the file.
    /// </summary>
    public string WriteStamp { get; init; } = string.Empty;
}
