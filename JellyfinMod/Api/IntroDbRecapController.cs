using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Database.Implementations.Enums;
using JellyfinMod.Api.Contracts;
using JellyfinMod.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Api;

/// <summary>
/// The player's recap name (idb.r1, the user 2026-12-18): <c>previouslyOn</c> when the episode's own text subtitles say
/// "Previously on" around its Recap segment, so the countdown reads *Skipping Previously On* rather than *Skipping Recap*.
/// English only; read on demand through Jellyfin's own subtitle reader (external files and embedded text streams, which
/// Jellyfin extracts once and keeps), so nothing is stored and a subtitle added later counts. Any signed-in user, for an item
/// he or she can see.
/// </summary>
[ApiController, Authorize, Route("JellyfinMod/IntroDb")]
public sealed partial class IntroDbRecapController(
    LibraryAccess access,
    ILibraryManager library,
    IMediaSegmentManager segments,
    IMediaSourceManager mediaSources,
    ISubtitleEncoder subtitles,
    ILogger<IntroDbRecapController> logger) : ControllerBase
{
    /// <summary>
    /// TheIntroDB's recap often starts after its first lines (Tulsa King S4E6: the recap's dialogue at 4.4 s, the segment at
    /// 11.8 s), so the subtitles are read from this long before the segment's start.
    /// </summary>
    private static readonly long LeadTicks = TimeSpan.FromSeconds(15).Ticks;

    /// <summary>Whether the item's Recap segment is announced as "Previously on" in its English (or untagged) text subtitles.</summary>
    /// <response code="200">False when the item has no Recap segment, no such subtitles, or they do not say so.</response>
    /// <response code="404">The item does not exist or the user cannot see it.</response>
    [HttpGet("Items/{itemId:guid}/Recap")]
    public async Task<ActionResult<IntroDbRecapDto>> Recap([FromRoute] Guid itemId, CancellationToken cancellationToken)
    {
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        if (library.GetItemById<BaseItem>(itemId, user) is not Video item) return NotFound();
        var recap = (await segments.GetSegmentsAsync(item, [MediaSegmentType.Recap], library.GetLibraryOptions(item)))
            .OrderBy(segment => segment.StartTicks).FirstOrDefault();
        if (recap is null) return new IntroDbRecapDto(false);

        var sources = mediaSources.GetStaticMediaSources(item, false);
        var source = sources.FirstOrDefault(candidate => Guid.TryParse(candidate.Id, out var id) && id == item.Id) ?? sources.FirstOrDefault();
        if (source is null) return new IntroDbRecapDto(false);
        var streams = source.MediaStreams
            .Where(stream => stream.Type == MediaStreamType.Subtitle && stream.IsTextSubtitleStream && English(stream.Language))
            .OrderByDescending(stream => stream.IsExternal).ToList();
        foreach (var stream in streams)
        {
            try
            {
                // JSON is never a file's own format, so Jellyfin always converts and cuts the cues to the window.
                await using var text = await subtitles.GetSubtitles(item, source.Id, stream.Index, "json", Math.Max(0, recap.StartTicks - LeadTicks),
                    recap.EndTicks, true, cancellationToken);
                using var cues = await JsonDocument.ParseAsync(text, cancellationToken: cancellationToken);
                // Every stream counts until one says so: a forced or partial English track (Reacher S4E4's first) has no recap lines.
                // The cues are read as one text in time order, so a line split across two cues ("Previously" / "on Peep Show")
                // still says it (hard-coded audit, finding 34).
                var spoken = string.Join(' ', cues.RootElement.GetProperty("TrackEvents").EnumerateArray()
                    .OrderBy(cue => cue.TryGetProperty("StartPositionTicks", out var start) && start.TryGetInt64(out var ticks) ? ticks : 0)
                    .Select(cue => Tags().Replace(cue.GetProperty("Text").GetString() ?? string.Empty, " ")));
                if (PreviouslyOn().IsMatch(spoken)) return new IntroDbRecapDto(true);
            }
            catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
            {
                logger.LogDebug("Reading subtitle stream {Index} of {ItemId} for its recap failed: {ErrorType}", stream.Index, item.Id, error.GetType().Name);
            }
        }

        return new IntroDbRecapDto(false);
    }

    private static bool English(string? language) => string.IsNullOrWhiteSpace(language) ||
        language.Trim().ToLowerInvariant() is "en" or "eng" or "english" or "und" || language.StartsWith("en-", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"\bpreviously\s+on\b", RegexOptions.IgnoreCase)]
    private static partial Regex PreviouslyOn();

    /// <summary>Markup inside a cue: <c>&lt;i&gt;</c>, ASS overrides <c>{\i1}</c> and the ASS line break <c>\N</c>.</summary>
    [GeneratedRegex(@"<[^>]*>|\{[^}]*\}|\\[Nn]")]
    private static partial Regex Tags();
}
