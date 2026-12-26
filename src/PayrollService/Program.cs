using HrPlatform.Payroll;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi.Models;
using Prometheus;

// Payroll microservice: owns the salary rules. Stateless; called by the HR API with an OAuth2 client token
// (scope "payroll.calculate") that it validates against the HR API's public keys (JWKS) - it holds no secrets.
var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;
builder.WebHost.UseUrls($"http://0.0.0.0:{Environment.GetEnvironmentVariable("PORT") ?? "5090"}");

builder.Services.Configure<PayrollPolicy>(config.GetSection("PayrollPolicy"));

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Authority = config["Auth:Authority"] ?? "http://hr-api:5088";        // discovery + JWKS
        options.RequireHttpsMetadata = config.GetValue("Auth:RequireHttpsMetadata", true);
        options.Audience = config["Auth:Audience"] ?? "hr-platform";
        options.MapInboundClaims = false;
        options.TokenValidationParameters.ValidIssuer = config["Auth:Issuer"] ?? "hr-platform";
        options.TokenValidationParameters.NameClaimType = "sub";
    });
builder.Services.AddAuthorization(options => options.AddPolicy("payroll.calculate", policy => policy
    .RequireAuthenticatedUser()
    .RequireClaim("token_use", "client")
    .RequireAssertion(c => c.User.FindAll("scope").SelectMany(s => s.Value.Split(' ')).Contains("payroll.calculate"))));

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o =>
{
    o.SwaggerDoc("v1", new OpenApiInfo { Title = "Payroll Service", Version = "v1", Description = "Salary calculation rules (versioned policy)." });
    o.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer", BearerFormat = "JWT" });
    o.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        [new OpenApiSecurityScheme { Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" } }] = [],
    });
});

var app = builder.Build();
// Prometheus: counts and times every request, and shows the numbers on /metrics. The gateway has no route to
// /metrics, so only the monitoring containers on the internal network can read it (see deploy/monitoring).
Prometheus.Metrics.SuppressDefaultMetrics(new Prometheus.SuppressDefaultMetricOptions { SuppressEventCounters = true, SuppressMeters = true });
app.UseHttpMetrics();
app.MapMetrics().AllowAnonymous();
app.UseSwagger(o => o.RouteTemplate = "payroll-service/swagger/{documentName}/swagger.json");
app.UseSwaggerUI(o =>
{
    o.RoutePrefix = "payroll-service/swagger";
    o.SwaggerEndpoint("/payroll-service/swagger/v1/swagger.json", "Payroll Service v1");
});
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new { status = "ok", service = "payroll-service" })).ExcludeFromDescription();

app.MapGet("/api/v1/payroll/policy", (IOptions<PayrollPolicy> policy) => Results.Ok(policy.Value))
    .WithSummary("The salary policy currently in force.")
    .RequireAuthorization("payroll.calculate");

app.MapPost("/api/v1/payroll/calculate", (PayrollCalculationRequest request, IOptions<PayrollPolicy> policy, ILogger<Program> logger, HttpContext http) =>
    {
        var errors = PayrollCalculator.Validate(request);
        if (errors.Count > 0) return Results.ValidationProblem(new Dictionary<string, string[]> { ["request"] = errors.ToArray() });

        var results = request.Lines.Select(line => PayrollCalculator.Calculate(line, policy.Value)).ToList();
        logger.LogInformation("Calculated {Count} payroll lines for {Start}..{End} with policy {Policy} for client {Client} (correlation {Correlation})",
            results.Count, request.PeriodStart, request.PeriodEnd, policy.Value.Version,
            http.User.FindFirst("client_id")?.Value, http.Request.Headers["X-Correlation-ID"].ToString());
        return Results.Ok(new PayrollCalculationResponse(policy.Value.Version, results));
    })
    .WithSummary("Calculate allowance, overtime pay, deductions, tax and net salary for each line.")
    .RequireAuthorization("payroll.calculate");

app.Run();

public partial class Program;
