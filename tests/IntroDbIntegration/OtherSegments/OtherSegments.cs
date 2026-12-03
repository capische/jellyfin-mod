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

namespace JellyfinModTestSegments;

/// <summary>The fixture plugin.</summary>
public sealed class TestSegmentsPlugin(IApplicationPaths paths, IXmlSerializer xml) : BasePlugin<BasePluginConfiguration>(paths, xml)
{
    /// <inheritdoc />
    public override string Name => "JellyfinMod Test Segments";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse("5e0c1d2e-3f40-4a51-8b62-7c83d94ea5f6");
}

/// <summary>Registers the fixture provider.</summary>
public sealed class TestSegmentsRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost) =>
        services.AddSingleton<IMediaSegmentProvider, TestSegmentsProvider>();
}

/// <summary>A provider named "JellyfinMod Test Segments" that writes one fixed intro, 1-9 s, for every movie and episode.</summary>
public sealed class TestSegmentsProvider : IMediaSegmentProvider
{
    /// <inheritdoc />
    public string Name => "JellyfinMod Test Segments";

    /// <inheritdoc />
    public ValueTask<bool> Supports(BaseItem item) => ValueTask.FromResult(item is Video { IsVirtualItem: false, ExtraType: null });

    /// <inheritdoc />
    public Task<IReadOnlyList<MediaSegmentDto>> GetMediaSegments(MediaSegmentGenerationRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<MediaSegmentDto>>([new MediaSegmentDto
        {
            Id = Guid.NewGuid(), ItemId = request.ItemId, Type = MediaSegmentType.Intro,
            StartTicks = TimeSpan.FromSeconds(1).Ticks, EndTicks = TimeSpan.FromSeconds(9).Ticks
        }]);

    /// <inheritdoc />
    public Task CleanupExtractedData(Guid itemId, CancellationToken cancellationToken) => Task.CompletedTask;
}
