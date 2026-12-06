using JellyfinMod.Services.Trakt;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace JellyfinMod.Api.Filters;

/// <summary>
/// Keeps the stock Trakt plugin's settings leaving the plugin's placeholders out where they change (prod safety fixes review, P1 4;
/// see <see cref="TraktPlaceholderGuard"/>): a settings save for it has the exclusion added to its body before Jellyfin reads and
/// installs it, and after that save or any request to the Trakt plugin's own endpoints (a user connecting or leaving) the
/// settings it runs with are checked in place.
/// </summary>
public sealed class TraktExclusionFilter(TraktStockPlugin trakt, TraktPlaceholderGuard guard) : IAsyncActionFilter
{
    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (context.ActionDescriptor is not ControllerActionDescriptor action)
        {
            await next().ConfigureAwait(false);
            return;
        }

        var save = action.ControllerName == "Plugins" && action.ActionName == "UpdatePluginConfiguration" &&
            context.ActionArguments.TryGetValue("pluginId", out var id) && id is Guid pluginId && pluginId == TraktStockPlugin.PluginId;
        var own = action.ControllerName == "Trakt" && action.ControllerTypeInfo.Assembly != typeof(TraktExclusionFilter).Assembly;
        if (!save && !own)
        {
            await next().ConfigureAwait(false);
            return;
        }

        if (save) await trakt.ExcludeInSaveAsync(context.HttpContext.Request, context.HttpContext.RequestAborted).ConfigureAwait(false);
        await next().ConfigureAwait(false);
        guard.Enforce();
    }
}
