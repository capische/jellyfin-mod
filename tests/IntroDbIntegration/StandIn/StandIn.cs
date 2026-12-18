using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model;
using MediaBrowser.Model.MediaSegments;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace TheIntroDbStandIn;

/// <summary>The stand-in plugin: the stock TheIntroDB plugin's id, nothing else of it.</summary>
public sealed class StandInPlugin(IApplicationPaths paths, IXmlSerializer xml) : BasePlugin<BasePluginConfiguration>(paths, xml)
{
    /// <inheritdoc />
    public override string Name => "TheIntroDB";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse("c9e41b95-63e4-45e2-9db6-b83df21ae5e7");
}

/// <summary>Registers the stand-in provider.</summary>
public sealed class StandInRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost) =>
        services.AddSingleton<IMediaSegmentProvider, StandInProvider>();
}

/// <summary>
/// A provider named "TheIntroDB" that writes one fixed intro, 2-7 s, for every movie and episode, and for an episode 1 a second
/// intro at 300-360 s, as the stock plugin saved a recap typed as an intro (idb.r1).
/// </summary>
public sealed class StandInProvider : IMediaSegmentProvider
{
    /// <inheritdoc />
    public string Name => "TheIntroDB";

    /// <inheritdoc />
    public ValueTask<bool> Supports(BaseItem item) => ValueTask.FromResult(item is Video { IsVirtualItem: false, ExtraType: null });

    /// <inheritdoc />
    public Task<IReadOnlyList<MediaSegmentDto>> GetMediaSegments(MediaSegmentGenerationRequest request, CancellationToken cancellationToken)
    {
        List<MediaSegmentDto> rows = [Intro(request.ItemId, 2, 7)];
        if (BaseItem.LibraryManager.GetItemById(request.ItemId) is Episode { IndexNumber: 1 }) rows.Add(Intro(request.ItemId, 300, 360));
        return Task.FromResult<IReadOnlyList<MediaSegmentDto>>(rows);
    }

    private static MediaSegmentDto Intro(Guid itemId, int start, int end) => new()
    {
        Id = Guid.NewGuid(), ItemId = itemId, Type = MediaSegmentType.Intro,
        StartTicks = TimeSpan.FromSeconds(start).Ticks, EndTicks = TimeSpan.FromSeconds(end).Ticks
    };

    /// <inheritdoc />
    public Task CleanupExtractedData(Guid itemId, CancellationToken cancellationToken) => Task.CompletedTask;
}
