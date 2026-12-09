using Dobby.Data;
using Dobby.Services;
using Dobby.Endpoints;

using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Scalar.AspNetCore;
using System.Text;
using StackExchange.Redis;
using Npgsql;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using OpenTelemetry.Metrics;
using OpenTelemetry.Logs;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
if (builder.Environment.IsDevelopment())
{
    builder.Services.AddOpenApi();
}

builder.Services.AddValidatorsFromAssemblyContaining<Program>();

builder.Services.AddDbContext<UrlDbContext>(optionsBuilder =>
{
    var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
        ?? throw new InvalidOperationException("Default database connection string is missing from configuration");

    optionsBuilder
        .UseNpgsql(connectionString)
        .UseSnakeCaseNamingConvention();

    if (builder.Environment.IsDevelopment())
    {
        optionsBuilder.EnableSensitiveDataLogging();
    }
});

builder.Services.AddSingleton<IUrlShortenerService, UrlShortener>(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();

    var secretKeyString = config["UrlShortener:SecretKey"]
        ?? throw new InvalidOperationException("Skip32 secret key is missing from configuration");

    return new UrlShortener(secretKeyString);
});

builder.Services.AddSingleton<ITokenService, TokenService>();

builder.Services.AddSingleton<IConnectionMultiplexer>(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var connectionString = config["Redis:ConnectionString"]
        ?? throw new InvalidOperationException("Redis connection string is not configured");

    var options = ConfigurationOptions.Parse(connectionString);
    options.AbortOnConnectFail = false;
    options.ConnectTimeout = 200;
    options.AsyncTimeout = 200;
    options.SyncTimeout = 200;

    return ConnectionMultiplexer.Connect(options);
});

builder.Services.AddScoped<IDatabase>(sp =>
    sp.GetRequiredService<IConnectionMultiplexer>().GetDatabase()
);

var sampleRate = builder.Environment.IsDevelopment() ? 1.0 : 0.1;

builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService("dobby"))
    .WithTracing(tracing =>
    {
        tracing
            .SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(sampleRate)))
            .AddSource("Dobby.Redirects")
            .AddSource("Dobby.Auth")
            .AddAspNetCoreInstrumentation()
            .AddNpgsql()
            .AddRedisInstrumentation()
            .AddOtlpExporter();
    })
    .WithMetrics(metrics =>
    {
        metrics
            .AddMeter("Dobby.Redirects")
            .AddMeter("Dobby.Auth")
            .AddMeter("Dobby.Urls")
            .AddMeter("Npgsql")
            .AddAspNetCoreInstrumentation()
            .AddRuntimeInstrumentation()
            .AddOtlpExporter();
    });

builder.Logging.AddOpenTelemetry(logging =>
{
    logging.IncludeFormattedMessage = true;
    logging.IncludeScopes = true;
    logging.AddOtlpExporter();
});

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    var jwtSettings = builder.Configuration.GetSection("Jwt");
    var secretKey = jwtSettings["Key"]
        ?? throw new InvalidOperationException("JWT Secret Key missing in Config");

    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidIssuer = jwtSettings["Issuer"],

        ValidateAudience = true,
        ValidAudience = jwtSettings["Audience"],

        ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey)),

        ValidateLifetime = true,
        ClockSkew = TimeSpan.Zero
    };
});

builder.Services.AddAuthorization();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
}

app.UseAuthentication();
app.UseAuthorization();

if (!app.Environment.IsEnvironment("Testing"))
{
    app.UseHttpsRedirection();
}

app.MapGet("/", () => "What a beautiful place... to be with friends")
.Produces(StatusCodes.Status200OK);

app.MapAuthEndpoints();
app.MapUrlEndpoints();

app.Run();

public partial class Program { }
