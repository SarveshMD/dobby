using System.Diagnostics;

using Dobby.Extensions;

namespace Dobby.Filters;

public class TelemetryEndpointFilter(ILogger<TelemetryEndpointFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(
        EndpointFilterInvocationContext context,
        EndpointFilterDelegate next
    )
    {
        var activity = Activity.Current;
        var user = context.HttpContext.User;
        bool isAuthenticated = user.Identity?.IsAuthenticated == true;

        activity?.SetTag("dobby.auth.authenticated", isAuthenticated);

        if (!isAuthenticated)
        {
            return await next(context);
        }

        string userId = user.GetUserId().ToString();
        activity?.SetTag("enduser.id", userId);

        using (logger.BeginScope(new Dictionary<string, object>
        {
            ["UserId"] = userId
        }))
        {
            return await next(context);
        }
    }
}
