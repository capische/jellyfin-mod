using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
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

/// <summary>A provider named "TheIntroDB" that writes one fixed intro, 2-7 s, for every movie and episode.</summary>
public sealed class StandInProvider : IMediaSegmentProvider
{
    /// <inheritdoc />
    public string Name => "TheIntroDB";

    /// <inheritdoc />
    public ValueTask<bool> Supports(BaseItem item) => ValueTask.FromResult(item is Video { IsVirtualItem: false, ExtraType: null });

    /// <inheritdoc />
    public Task<IReadOnlyList<MediaSegmentDto>> GetMediaSegments(MediaSegmentGenerationRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<MediaSegmentDto>>([new MediaSegmentDto
        {
            Id = Guid.NewGuid(), ItemId = request.ItemId, Type = MediaSegmentType.Intro,
            StartTicks = TimeSpan.FromSeconds(2).Ticks, EndTicks = TimeSpan.FromSeconds(7).Ticks
        }]);

    /// <inheritdoc />
    public Task CleanupExtractedData(Guid itemId, CancellationToken cancellationToken) => Task.CompletedTask;
}
