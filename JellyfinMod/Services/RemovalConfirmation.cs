using System.Security.Cryptography;
using System.Text;
using JellyfinMod.Services.Import;

namespace JellyfinMod.Services;

/// <summary>
/// What the Free Up Space page showed about one file, in one opaque value its Remove sends back: which file it is, whether no other copy
/// stays, and which torrent goes with it. Each part is made again right before the step it is about, and a difference refuses that step,
/// so the page asks again (Codex review 2026-12-23).
/// </summary>
/// <param name="File">Names the file (<see cref="FileOf"/>).</param>
/// <param name="LastCopy">Whether removing the row leaves the movie, or the season, without any file.</param>
/// <param name="Torrent">Names the torrent that goes with it (<see cref="TorrentOf"/>); null when none does.</param>
internal sealed record RemovalConfirmation(string File, bool LastCopy, string? Torrent)
{
    private const string Last = "last";
    private const string More = "more";

    /// <summary>The file: its path, the content reconciliation recorded for it and, for an episode's, which episode it was shown as: a binding
    /// keeps its id and file when it is moved to another one (Astra review of ip.50, P1 1).</summary>
    public static string FileOf(string? path, string? fingerprint, Guid? episodeId) => Hash(path + "\0" + fingerprint + (episodeId is { } id ? "\0" + id.ToString("N") : null));

    /// <summary>The torrent: every file it would delete, where, which and with what content, and what is known of its goal.</summary>
    public static string TorrentOf(SeedingTorrent torrent) => Hash((torrent.BeforeGoal switch { true => "before", false => "met", null => "unknown" }) +
        string.Concat(torrent.Data.Select(file => "\n" + file.Path + "\0" + file.PhysicalIdentity + "\0" + file.ContentStamp).Order(StringComparer.Ordinal)));

    /// <summary>The one downloaded file that is emptied while its torrent seeds on: where, which and with what content.</summary>
    public static string TrimOf(VerifiedTorrentFile file) => Hash("trim\n" + file.Path + "\0" + file.PhysicalIdentity + "\0" + file.ContentStamp);

    /// <summary>What a request sent back, or null when it is none of these.</summary>
    public static RemovalConfirmation? Parse(string? value) => value?.Split('.') is [{ Length: > 0 } file, Last or More, var torrent] parts
        ? new(file, parts[1] == Last, torrent.Length == 0 ? null : torrent) : null;

    /// <inheritdoc/>
    public override string ToString() => $"{File}.{(LastCopy ? Last : More)}.{Torrent}";

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
