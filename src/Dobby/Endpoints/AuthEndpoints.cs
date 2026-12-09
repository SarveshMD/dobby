using Dobby.DTOs;
using Dobby.Services;
using Dobby.Data;
using Dobby.Models;
using Dobby.Filters;

using FluentValidation;
using Microsoft.EntityFrameworkCore;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Dobby.Endpoints;

public static class AuthEndpoints
{
    private static readonly ActivitySource AuthActivitySource = new("Dobby.Auth");

    private static readonly Meter AuthMeter = new("Dobby.Auth");

    private static readonly Counter<long> LoginCounter = AuthMeter.CreateCounter<long>(
        "dobby.auth.logins",
        unit: "{attempts}",
        description: "Login attempts by outcome"
    );

    private static readonly Counter<long> RegisterCounter = AuthMeter.CreateCounter<long>(
        "dobby.auth.registrations",
        unit: "{attempts}",
        description: "Registration attempts by outcome"
    );

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/auth")
            .WithTags("Auth")
            .AddEndpointFilter<TelemetryEndpointFilter>();

        group.MapPost("/register", RegisterAsync)
            .ProducesValidationProblem()
            .Produces(StatusCodes.Status409Conflict)
            .Produces<AuthResponseDto>(StatusCodes.Status201Created);

        group.MapPost("/login", LoginAsync)
            .ProducesValidationProblem()
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces<AuthResponseDto>(StatusCodes.Status200OK);

        return routes;
    }

    private static async Task<IResult> RegisterAsync(
        RegisterRequestDto dto,
        ITokenService tokenService,
        UrlDbContext db,
        IValidator<RegisterRequestDto> validator,
        CancellationToken ct
    )
    {
        var validationResult = await validator.ValidateAsync(dto, ct);

        if (!validationResult.IsValid)
        {
            RegisterCounter.Add(1,
                new TagList { { "outcome", "validation_error" } }
            );
            return Results.ValidationProblem(validationResult.ToDictionary());
        }

        var usernameExists = await db.Users
            .AnyAsync(user => user.Username == dto.Username, ct);

        if (usernameExists)
        {
            RegisterCounter.Add(1,
                new TagList { { "outcome", "conflict" } }
            );
            return Results.Conflict("Username is taken");
        }

        string passwordHash;
        using (AuthActivitySource.StartActivity("auth.bcrypt_hash"))
        {
            passwordHash = BCrypt.Net.BCrypt.HashPassword(dto.Password);
        }

        var user = new User(
            dto.Username,
            passwordHash
        );

        db.Users.Add(user);
        await db.SaveChangesAsync(ct);

        string token = tokenService.GenerateToken(user);

        RegisterCounter.Add(1,
            new TagList { { "outcome", "created" } }
        );

        return Results.Created($"/users/{user.Id}", new AuthResponseDto
        (
            Message: "Registration Successful",
            Id: user.Id,
            Username: user.Username,
            Token: token
        ));
    }

    private static async Task<IResult> LoginAsync(
            LoginRequestDto dto,
            IValidator<LoginRequestDto> validator,
            ITokenService tokenService,
            UrlDbContext db,
            CancellationToken ct
        )
    {
        var validationResult = await validator.ValidateAsync(dto, ct);

        if (!validationResult.IsValid)
        {
            LoginCounter.Add(1,
                new TagList { { "outcome", "validation_error" } }
            );
            return Results.ValidationProblem(validationResult.ToDictionary());
        }

        var user = await db.Users
            .FirstOrDefaultAsync(user => user.Username == dto.Username, ct);

        if (user is null)
        {
            LoginCounter.Add(1,
                new TagList { { "outcome", "user_not_found" } }
            );
            return Results.Unauthorized();
        }

        bool isPasswordValid;
        using (AuthActivitySource.StartActivity("auth.bcrypt_verify"))
        {
            isPasswordValid = BCrypt.Net.BCrypt.Verify(dto.Password, user.PasswordHash);
        }

        if (!isPasswordValid)
        {
            LoginCounter.Add(1,
                new TagList { { "outcome", "invalid_password" } }
            );
            return Results.Unauthorized();
        }

        string token = tokenService.GenerateToken(user);

        LoginCounter.Add(1,
            new TagList { { "outcome", "success" } }
        );

        return Results.Ok(new AuthResponseDto
        (
            Message: "Login Successful",
            Id: user.Id,
            Username: user.Username,
            Token: token
        ));
    }
}
