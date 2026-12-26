using System.Text;
using HrPlatform.Notifications;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.OpenApi.Models;
using Prometheus;

// Notification microservice: listens to HR events on RabbitMQ, stores in-app notifications in its own database
// and sends email. People read their notifications with the same JWT they got from the HR API.
AppContext.SetSwitch("Switch.Microsoft.Data.SqlClient.SuppressInsecureTLSWarning", true);
var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;
builder.WebHost.UseUrls($"http://0.0.0.0:{Environment.GetEnvironmentVariable("PORT") ?? "5092"}");

builder.Services.AddSingleton<NotificationStore>();
builder.Services.AddSingleton<EmailSender>();
builder.Services.AddHttpClient(HrDirectoryClient.HttpClientName, client =>
    {
        client.BaseAddress = new Uri((config["HrApi:BaseUrl"] ?? "http://hr-api:5088").TrimEnd('/') + "/");
        client.DefaultRequestHeaders.UserAgent.ParseAdd("notification-service/1.0");
    })
    .AddStandardResilienceHandler();
builder.Services.AddSingleton<HrDirectoryClient>();   // singleton: caches the OAuth2 client token
builder.Services.AddHostedService<EventConsumer>();

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Authority = config["Auth:Authority"] ?? "http://hr-api:5088";
        options.RequireHttpsMetadata = config.GetValue("Auth:RequireHttpsMetadata", true);
        options.Audience = config["Auth:Audience"] ?? "hr-platform";
        options.MapInboundClaims = false;
        options.TokenValidationParameters.ValidIssuer = config["Auth:Issuer"] ?? "hr-platform";
        options.TokenValidationParameters.NameClaimType = "sub";
    });
builder.Services.AddAuthorization(options => options.AddPolicy("employee", policy => policy
    .RequireAuthenticatedUser()
    .RequireClaim("token_use", "user")
    .RequireClaim("emp")));

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o =>
{
    o.SwaggerDoc("v1", new OpenApiInfo { Title = "Notification Service", Version = "v1" });
    o.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer", BearerFormat = "JWT" });
    o.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        [new OpenApiSecurityScheme { Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" } }] = [],
    });
});

var app = builder.Build();

// The service owns its database; create it on first start (retry while SQL Server boots).
for (var attempt = 1; ; attempt++)
{
    try
    {
        app.Services.GetRequiredService<NotificationStore>().EnsureCreated();
        break;
    }
    catch (Exception exception) when (attempt < 30)
    {
        app.Logger.LogWarning("Database not ready ({Message}); retrying", exception.Message);
        Thread.Sleep(TimeSpan.FromSeconds(2));
    }
}

// Prometheus: counts and times every request, and shows the numbers on /metrics. The gateway has no route to
// /metrics, so only the monitoring containers on the internal network can read it (see deploy/monitoring).
Prometheus.Metrics.SuppressDefaultMetrics(new Prometheus.SuppressDefaultMetricOptions { SuppressEventCounters = true, SuppressMeters = true });
app.UseHttpMetrics();
app.MapMetrics().AllowAnonymous();
app.UseSwagger(o => o.RouteTemplate = "notification-service/swagger/{documentName}/swagger.json");
app.UseSwaggerUI(o =>
{
    o.RoutePrefix = "notification-service/swagger";
    o.SwaggerEndpoint("/notification-service/swagger/v1/swagger.json", "Notification Service v1");
});
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new
{
    status = EventConsumer.Connected ? "ok" : "degraded",
    service = "notification-service",
    messaging = EventConsumer.Connected ? "up" : "down",
})).ExcludeFromDescription();

app.MapGet("/api/notifications", (HttpContext http, NotificationStore store, int? take) =>
    {
        var employeeId = int.Parse(http.User.FindFirst("emp")!.Value);
        var (items, unread) = store.ForEmployee(employeeId, Math.Clamp(take ?? 20, 1, 100));
        return Results.Ok(new { unread, items });
    })
    .WithSummary("My notifications (newest first) and the unread count.")
    .RequireAuthorization("employee");

app.MapPost("/api/notifications/{id:long}/read", (long id, HttpContext http, NotificationStore store) =>
        store.MarkRead(id, int.Parse(http.User.FindFirst("emp")!.Value)) ? Results.NoContent() : Results.NotFound())
    .WithSummary("Mark one of my notifications as read.")
    .RequireAuthorization("employee");

app.Run();

public partial class Program;
