using System.Reflection;
using HrManagementSystem.Api.Controllers;
using HrManagementSystem.Api.Soap;
using HrManagementSystem.Infrastructure.Messaging;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Data.SqlClient;
using Microsoft.OpenApi.Models;
using SoapCore;
using Prometheus;

// Local SQL Server may negotiate TLS < 1.2; Encrypt=False + this switch removes the console warning.
AppContext.SetSwitch("Switch.Microsoft.Data.SqlClient.SuppressInsecureTLSWarning", true);

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;
JwtKeyProvider.EnsureConfigured(config);

// Cloud Run injects PORT; fall back to the original 5088 locally.
var port = Environment.GetEnvironmentVariable("PORT") is { Length: > 0 } envPort ? envPort : "5088";
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

builder.AddAccessLog();

builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
        options.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
    });

// Only our own front ends may call the API from a browser. Override with
// Cors__AllowedOrigins="https://a.com,https://b.com" (or "*" to allow any origin).
var allowedOrigins = (config["Cors:AllowedOrigins"]
        ?? "https://bopta.dev,https://www.bopta.dev,https://hr-system-prod-999.web.app,https://hr-system-prod-999.firebaseapp.com,http://localhost:4200")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
{
    policy.AllowAnyHeader().AllowAnyMethod();
    if (allowedOrigins.Contains("*")) policy.AllowAnyOrigin();
    else policy.WithOrigins(allowedOrigins);
}));

// ---------------------------------------------------------------- application services
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<IBusinessClock, BusinessClock>();
builder.Services.AddSingleton<IPasswordHasher, PasswordHasher>();
builder.Services.AddSingleton<JwtKeyProvider>();
builder.Services.AddSingleton<JwtTokenService>();
builder.Services.AddSingleton<ITokenService>(sp => sp.GetRequiredService<JwtTokenService>());
builder.Services.AddSingleton<IHrRepository, SqlHrRepository>();
builder.Services.AddSingleton<ILeaveDecisionRepository>(sp => (ILeaveDecisionRepository)sp.GetRequiredService<IHrRepository>());
builder.Services.AddSingleton<IPlatformRepository, PlatformRepository>();
builder.Services.AddSingleton<RefreshTokenService>();
builder.Services.AddSingleton<ClientCredentialService>();
builder.Services.AddSingleton<IEventPublisher, OutboxEventPublisher>();
builder.Services.AddHostedService<OutboxDispatcher>();
builder.Services.AddSingleton<IAuthService, AuthService>();
builder.Services.AddSingleton<IEmployeeService, EmployeeService>();
builder.Services.AddSingleton<IAttendanceService, AttendanceService>();
builder.Services.AddSingleton<ILeaveService, LeaveService>();
builder.Services.AddSingleton<IPayrollService, PayrollService>();
builder.Services.AddSingleton<IDashboardService, DashboardService>();
builder.Services.AddSingleton<IRoleService, RoleService>();
builder.Services.AddSingleton<IReferenceDataService, ReferenceDataService>();

// Payroll maths runs in the Payroll microservice when Payroll:ServiceUrl is set, otherwise in-process.
if (config["Payroll:ServiceUrl"] is { Length: > 0 } payrollUrl)
{
    builder.Services.AddHttpClient<IPayrollCalculator, RemotePayrollCalculator>(client =>
            client.BaseAddress = new Uri(payrollUrl.TrimEnd('/') + "/"))
        .AddStandardResilienceHandler(options =>
        {
            // Someone is waiting on screen: give up within ~10 s instead of the 30 s default.
            options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(4);
            options.Retry.MaxRetryAttempts = 2;
            options.Retry.Delay = TimeSpan.FromMilliseconds(500);
            options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(10);
            options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(20);   // must be >= 2x attempt timeout
        });   // retries with backoff, per-attempt timeout, circuit breaker
}
else
{
    builder.Services.AddSingleton<IPayrollCalculator, LocalPayrollCalculator>();
}

builder.Services.AddSoapCore();
builder.Services.AddSingleton<IHrSoapService, HrSoapService>();

// ---------------------------------------------------------------- authentication & authorization
// Bearer = JWT (users and OAuth2 clients); Basic = API client id/secret for systems that cannot do OAuth2.
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;
        options.Events = new JwtBearerEvents
        {
            // A valid signature is not enough for people: the account must still be active, the security stamp
            // unchanged (password reset / deactivation) and the session not idle.
            OnTokenValidated = context =>
            {
                var user = ClaimsUser.ToUserContext(context.Principal!);
                if (user is null) return Task.CompletedTask;   // client token: scopes are checked by policies
                var idleMinutes = int.TryParse(config["Auth:IdleMinutes"], out var minutes) && minutes > 0 ? minutes : 15;
                var repository = context.HttpContext.RequestServices.GetRequiredService<IHrRepository>();
                if (repository.AuthorizeSession(user.UserId, user.SecurityStamp, idleMinutes) != SessionCheckResult.Allowed)
                {
                    AccessLog.SetWho(context.HttpContext, user.Email, "session ended");
                    context.Fail("Session is no longer valid.");
                }

                return Task.CompletedTask;
            },
        };
    })
    .AddScheme<AuthenticationSchemeOptions, BasicAuthenticationHandler>(BasicAuthenticationHandler.SchemeName, null);
builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<JwtTokenService>((options, jwt) => options.TokenValidationParameters = jwt.ValidationParameters);

builder.Services.AddAuthorization(options =>
{
    foreach (var (policy, scope) in new[]
             {
                 (AuthPolicies.EmployeesRead, "hr.employees.read"),
                 (AuthPolicies.PayrollRead, "hr.payroll.read"),
                 (AuthPolicies.Soap, "hr.soap"),
             })
    {
        options.AddPolicy(policy, p => p
            .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme, BasicAuthenticationHandler.SchemeName)
            .RequireAuthenticatedUser()
            .RequireAssertion(c => ClaimsUser.IsClient(c.User) && ClaimsUser.HasScope(c.User, scope)));
    }
});

builder.Services.AddUserRateLimit(config);

// Behind the API gateway the client IP/host arrive in X-Forwarded-* headers. Only trust them when enabled
// (the gateway is the only way in on that network).
var trustForwardedHeaders = config.GetValue("ForwardedHeaders:Enabled", false);
if (trustForwardedHeaders)
{
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
        options.KnownNetworks.Clear();
        options.KnownProxies.Clear();
        options.ForwardLimit = 1;
    });
}

// ---------------------------------------------------------------- OpenAPI (Swagger)
var swaggerEnabled = config.GetValue("Swagger:Enabled", builder.Environment.IsDevelopment());
if (swaggerEnabled)
{
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen(options =>
    {
        options.SwaggerDoc("v1", new OpenApiInfo
        {
            Title = "HR Platform API",
            Version = "v1",
            Description = "HR system REST API: people sign in with JWT + refresh tokens; systems use OAuth2 client credentials " +
                          "or HTTP Basic. SOAP endpoint: /soap/HrService.asmx (WSDL: ?wsdl).",
        });
        options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "JWT",
            Description = "Access token from POST /api/auth/login (people) or /connect/token (systems).",
        });
        options.AddSecurityDefinition("OAuth2", new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.OAuth2,
            Flows = new OpenApiOAuthFlows
            {
                ClientCredentials = new OpenApiOAuthFlow
                {
                    TokenUrl = new Uri("/connect/token", UriKind.Relative),
                    Scopes = OAuthController.Scopes.ToDictionary(s => s.Key, s => s.Value),
                },
            },
        });
        options.AddSecurityDefinition("Basic", new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "basic" });
        options.AddSecurityRequirement(new OpenApiSecurityRequirement
        {
            [new OpenApiSecurityScheme { Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" } }] = [],
            [new OpenApiSecurityScheme { Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "OAuth2" } }] = OAuthController.Scopes.Keys.ToList(),
            [new OpenApiSecurityScheme { Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Basic" } }] = [],
        });
        var xml = Path.Combine(AppContext.BaseDirectory, $"{Assembly.GetExecutingAssembly().GetName().Name}.xml");
        if (File.Exists(xml)) options.IncludeXmlComments(xml);
    });
}

var app = builder.Build();
var startupLog = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");

// ---------------------------------------------------------------- database migrations + API client bootstrap
if (config.GetValue("Database:ApplyMigrations", false))
{
    DatabaseMigrator.Apply(config.GetConnectionString("DefaultConnection")!, startupLog);
}

try
{
    var platform = app.Services.GetRequiredService<IPlatformRepository>();
    if (platform.StoredProceduresAvailable)
    {
        ApiClientSeeder.Seed(config, platform, app.Services.GetRequiredService<IPasswordHasher>(), startupLog);
    }
    else
    {
        startupLog.LogInformation("Platform tables not found: refresh tokens, OAuth2 clients and events are disabled until migrations run.");
    }
}
catch (SqlException exception)
{
    startupLog.LogWarning("Database not reachable at startup ({Message}); platform features start disabled.", exception.Message);
}

if (trustForwardedHeaders) app.UseForwardedHeaders();

// Prometheus: counts and times every request, and shows the numbers on /metrics. The gateway has no route to
// /metrics, so only the monitoring containers on the internal network can read it (see deploy/monitoring).
Prometheus.Metrics.SuppressDefaultMetrics(new Prometheus.SuppressDefaultMetricOptions { SuppressEventCounters = true, SuppressMeters = true });
app.UseHttpMetrics();
app.MapMetrics().AllowAnonymous();
app.UseAccessLog();

// Last-resort handler for errors outside the controllers' own try/catch: log it, return generic JSON.
app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
{
    var error = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
    if (error is not null)
    {
        context.RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger("HrManagementSystem.Api")
            .LogError(error, "Unhandled error on {Method} {Path}", context.Request.Method, context.Request.Path);
    }

    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
    await context.Response.WriteAsJsonAsync(new { message = "Something went wrong. Please try again or contact HR Admin." });
}));

app.UseCors();

// Cloud Run reserves paths ending in "z" (e.g. /healthz), so expose /health and /api/health
// (the latter is also reachable through the bopta.dev Firebase rewrite). /healthz kept for local use.
foreach (var path in new[] { "/health", "/api/health", "/healthz" })
{
    app.MapGet(path, () => Results.Ok(new { status = "ok" })).ExcludeFromDescription();
}

// Readiness: the database (and RabbitMQ when messaging is on) must be reachable.
app.MapGet("/health/ready", () =>
{
    var messaging = config.GetValue("Messaging:Enabled", false) ? (OutboxDispatcher.Connected ? "up" : "down") : "disabled";
    try
    {
        using var connection = new SqlConnection(config.GetConnectionString("DefaultConnection"));
        connection.Open();
    }
    catch (SqlException)
    {
        return Results.Json(new { status = "unhealthy", database = "down", messaging }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    return Results.Ok(new { status = messaging == "down" ? "degraded" : "ok", database = "up", messaging });
}).ExcludeFromDescription();

// System integrations must identify themselves (User-Agent such as "core-banking/4.2"): it is logged and
// shown in incident investigations. Browsers always send one.
app.UseWhen(
    context => context.Request.Path.StartsWithSegments("/api/partner") || context.Request.Path.StartsWithSegments("/soap"),
    branch => branch.Use(async (context, next) =>
    {
        if (string.IsNullOrWhiteSpace(context.Request.Headers.UserAgent))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "user_agent_required", message = "Send a User-Agent header that names your system, e.g. \"payroll-sync/1.0\"." });
            return;
        }

        await next(context);
    }));

app.UseAuthentication();
app.UseRateLimiter();   // per user, so it must come after authentication
app.UseAuthorization();

// SOAP calls (not the WSDL) need Basic or Bearer client credentials with the hr.soap scope.
app.UseWhen(
    context => context.Request.Path.StartsWithSegments("/soap") && !HttpMethods.IsGet(context.Request.Method),
    branch => branch.Use(async (context, next) =>
    {
        var result = await context.AuthenticateAsync(BasicAuthenticationHandler.SchemeName);
        if (!result.Succeeded) result = await context.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);
        if (!result.Succeeded)
        {
            await context.ChallengeAsync(BasicAuthenticationHandler.SchemeName);
            return;
        }

        if (!ClaimsUser.IsClient(result.Principal!) || !ClaimsUser.HasScope(result.Principal!, "hr.soap"))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        context.User = result.Principal!;
        await next(context);
    }));
((IApplicationBuilder)app).UseSoapEndpoint<IHrSoapService>("/soap/HrService.asmx", new SoapEncoderOptions(), SoapSerializer.DataContractSerializer);

if (swaggerEnabled)
{
    app.UseSwagger();
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/swagger/v1/swagger.json", "HR Platform API v1");
        options.DocumentTitle = "HR Platform API";
    });
}

app.MapControllers();

app.Run();

/// <summary>Exposed for integration tests (WebApplicationFactory).</summary>
public partial class Program;
