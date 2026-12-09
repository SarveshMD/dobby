using Dobby.Data;
using Dobby.DTOs;
using Dobby.Services;
using Dobby.Models;
using Dobby.Extensions;
using Dobby.Filters;

using StackExchange.Redis;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Dobby.Endpoints;

public static class UrlEndpoints
{
    private static readonly ActivitySource ActivitySource = new("Dobby.Redirects");

    private static readonly Meter RedirectMeter = new("Dobby.Redirects");
    private static readonly Meter UrlMeter = new("Dobby.Urls");

    private static readonly Counter<long> RedirectCounter = RedirectMeter.CreateCounter<long>(
        "dobby.redirect.requests",
        unit: "{requests}",
        description: "Total redirect requests by outcome and cache status"
    );

    private static readonly Counter<long> RedisErrorCounter = RedirectMeter.CreateCounter<long>(
        "dobby.redis.errors",
        unit: "{errors}",
        description: "Redis cache errors during redirect"
    );

    private static readonly Counter<long> UrlsCreatedCounter = UrlMeter.CreateCounter<long>(
        "dobby.urls.created",
        unit: "{urls}",
        description: "Total shortened URLs created"
    );

    private static readonly Counter<long> UrlsDeletedCounter = UrlMeter.CreateCounter<long>(
        "dobby.urls.deleted",
        unit: "{urls}",
        description: "Total shortened URls deleted"
    );

    public static IEndpointRouteBuilder MapUrlEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/urls")
            .WithTags("Urls")
            .AddEndpointFilter<TelemetryEndpointFilter>();

        group.MapPost("", PostUrlAsync)
            .ProducesValidationProblem()
            .Produces<ResponseUrlItemDto>(StatusCodes.Status201Created);

        group.MapGet("/my", GetMyUrlsAsync)
            .RequireAuthorization()
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces<IEnumerable<ResponseUrlItemDto>>(StatusCodes.Status200OK);

        group.MapGet("/{urlIdString}", GetUrlAsync)
            .RequireAuthorization()
            .ProducesValidationProblem()
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status200OK);

        group.MapDelete("/{urlIdString}", DeleteUrlAsync)
            .RequireAuthorization()
            .ProducesValidationProblem()
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status204NoContent);

        routes.MapGet("/{shortUrl}", RedirectAsync)
            .WithTags("Redirect")
            .ProducesValidationProblem()
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status302Found);

        return routes;
    }

    private static async Task<IResult> PostUrlAsync(
        UrlDbContext db,
        CreateUrlItemDto dto,
        CancellationToken ct,
        IValidator<CreateUrlItemDto> validator,
        IUrlShortenerService urlShortener,
        ClaimsPrincipal user
    )
    {
        var validationResult = await validator.ValidateAsync(dto, ct);

        if (!validationResult.IsValid)
        {
            return Results.ValidationProblem(validationResult.ToDictionary());
        }

        Guid? userId = null;

        if (user.Identity?.IsAuthenticated == true)
        {
            userId = user.GetUserId();
        }

        var urlItem = new UrlItem(
            dto.OriginalUrl,
            userId
        );

        db.UrlItems.Add(urlItem);
        await db.SaveChangesAsync(ct);

        string encodedUrl = urlShortener.Encode(urlItem.Id);

        var res = ResponseUrlItemDto.FromEntityAndShortUrl(urlItem, encodedUrl);

        UrlsCreatedCounter.Add(1,
            new TagList { { "authenticated", userId is not null } }
        );

        return Results.Created($"/{encodedUrl}", res);
    }

    private static async Task<IResult> GetMyUrlsAsync(
        UrlDbContext db,
        ClaimsPrincipal principal,
        IUrlShortenerService urlShortenerService,
        CancellationToken ct
    )
    {
        var userId = principal.GetUserId();
        var user = await db.Users
            .AnyAsync(user => user.Id == userId, ct);

        if (!user)
        {
            return Results.Unauthorized();
        }

        var urlItems = await db.UrlItems
            .Where(x => x.UserId == userId)
            .ToListAsync(ct);

        var res = urlItems
            .OrderBy(x => x.CreatedAt)
            .Select(x =>
                ResponseUrlItemDto.FromEntityAndShortUrl(
                    x,
                    urlShortenerService.Encode(x.Id)
                )
            );

        return Results.Ok(res);
    }

    private static async Task<IResult> GetUrlAsync(
        string urlIdString,
        IValidator<UrlIdDto> validator,
        UrlDbContext db,
        ClaimsPrincipal principal,
        IUrlShortenerService urlShortenerService,
        CancellationToken ct
    )
    {
        var userId = principal.GetUserId();
        var user = await db.Users
            .AnyAsync(u => u.Id == userId, ct);

        if (!user)
        {
            return Results.Unauthorized();
        }

        var validationResult = await validator.ValidateAsync(new UrlIdDto(urlIdString), ct);

        if (!validationResult.IsValid)
        {
            return Results.ValidationProblem(validationResult.ToDictionary());
        }

        int urlId = int.Parse(urlIdString);

        var urlItem = await db.UrlItems
            .Where(x => x.UserId == userId)
            .FirstOrDefaultAsync(x => x.Id == urlId, ct);

        if (urlItem is null)
        {
            return Results.NotFound(new
            {
                message = "UrlItem with the given UrlId was not found",
                urlId
            });
        }

        string shortUrl = urlShortenerService.Encode(urlId);

        var res = ResponseUrlItemDto.FromEntityAndShortUrl(urlItem, shortUrl);

        return Results.Ok(res);
    }

    private static async Task<IResult> DeleteUrlAsync(
        string urlIdString,
        ClaimsPrincipal principal,
        UrlDbContext db,
        IValidator<UrlIdDto> validator,
        IUrlShortenerService urlShortener,
        IDatabase redisDb,
        ILogger<Program> logger,
        CancellationToken ct
    )
    {
        var userId = principal.GetUserId();
        var user = await db.Users
            .AnyAsync(x => x.Id == userId, ct);

        if (!user)
        {
            return Results.Unauthorized();
        }

        var validationResult = await validator.ValidateAsync(new UrlIdDto(urlIdString), ct);

        if (!validationResult.IsValid)
        {
            return Results.ValidationProblem(validationResult.ToDictionary());
        }

        int urlId = int.Parse(urlIdString);

        var urlItem = await db.UrlItems
            .Where(x => x.UserId == userId)
            .FirstOrDefaultAsync(x => x.Id == urlId, ct);

        if (urlItem is null)
        {
            return Results.NotFound(new
            {
                message = "UrlItem with the given UrlId was not found",
                urlId
            });
        }

        db.UrlItems.Remove(urlItem);
        await db.SaveChangesAsync(ct);

        string shortUrl = urlShortener.Encode(urlId);

        try
        {
            await redisDb.KeyDeleteAsync($"url:{shortUrl}");
        }
        catch (RedisException ex)
        {
            RedisErrorCounter.Add(1,
                new TagList { { "operation", "delete" } }
            );
            logger.LogWarning(ex, "Redis cache DELETE operation failed for shortUrl: {ShortUrl}.", shortUrl);
        }

        UrlsDeletedCounter.Add(1);

        return Results.NoContent();
    }

    private static async Task<IResult> RedirectAsync(
        string shortUrl,
        UrlDbContext db,
        IValidator<GetShortUrlRequest> validator,
        IUrlShortenerService urlShortener,
        IDatabase redisDb,
        ILogger<Program> logger,
        CancellationToken ct
    )
    {
        var rootActivity = Activity.Current;

        var validationResult = await validator.ValidateAsync(new GetShortUrlRequest(shortUrl), ct);

        if (!validationResult.IsValid)
        {
            rootActivity?.SetTag("dobby.redirect.outcome", "invalid");
            RedirectCounter.Add(1,
                new TagList { { "outcome", "invalid" }, { "cache", "none" } }
            );

            return Results.ValidationProblem(validationResult.ToDictionary());
        }

        bool redisConnected = redisDb.Multiplexer.IsConnected;
        string cacheKey = $"url:{shortUrl}";
        string cacheStatus = "miss";

        if (redisConnected)
        {
            var redisRes = RedisValue.Null;

            try
            {
                redisRes = await redisDb.StringGetAsync(cacheKey);
            }
            catch (RedisException ex)
            {
                cacheStatus = "error";
                RedisErrorCounter.Add(1,
                    new TagList { { "operation", "get" } }
                );

                logger.LogWarning(ex, "Redis cache GET operation failed for shortUrl: {ShortUrl}. Falling back to DB.", shortUrl);
            }

            if (!redisRes.IsNullOrEmpty)
            {
                cacheStatus = "hit";
                rootActivity?.SetTag("dobby.cache.status", cacheStatus);
                rootActivity?.SetTag("dobby.redirect.outcome", "redirected");
                RedirectCounter.Add(1,
                    new TagList { { "outcome", "redirected" }, { "cache", "hit" } }
                );

                return Results.Redirect(redisRes.ToString());
            }
        }
        else
        {
            cacheStatus = "disconnected";
        }

        rootActivity?.SetTag("dobby.cache.status", cacheStatus);

        int key;

        using (var decodeActivity = ActivitySource.StartActivity("url_shortener.decode"))
        {
            key = urlShortener.Decode(shortUrl);
            decodeActivity?.SetTag("dobby.url.id", key);
        }

        var urlItem = await db.UrlItems
            .FirstOrDefaultAsync(item => item.Id == key, ct);

        if (urlItem is null)
        {
            rootActivity?.SetTag("dobby.redirect.outcome", "not_found");

            RedirectCounter.Add(1,
                new TagList { { "outcome", "not_found" }, { "cache", cacheStatus } }
            );

            return Results.NotFound(new
            {
                message = "Short URL was not found",
                shortUrl
            });
        }

        if (cacheStatus == "miss")
        {
            try
            {
                await redisDb.StringSetAsync(cacheKey, urlItem.OriginalUrl, TimeSpan.FromHours(24));
            }
            catch (RedisException ex)
            {
                RedisErrorCounter.Add(1,
                    new TagList { { "operation", "set" } }
                );
                logger.LogWarning(ex, "Redis cache SET operation failed for shortUrl: {ShortUrl}", shortUrl);
            }
        }

        rootActivity?.SetTag("dobby.redirect.outcome", "redirected");

        RedirectCounter.Add(1,
            new TagList { { "outcome", "redirected" }, { "cache", cacheStatus } }
        );

        return Results.Redirect(urlItem.OriginalUrl);
    }
}
