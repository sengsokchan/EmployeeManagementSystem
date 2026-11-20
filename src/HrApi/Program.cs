using HrManagementSystem.Api.Middleware;
using HrManagementSystem.Application;
using HrManagementSystem.Application.Services;
using HrManagementSystem.Infrastructure;
using HrManagementSystem.Infrastructure.Persistence;
using HrManagementSystem.Infrastructure.Security;

// Local SQL Server may negotiate TLS < 1.2; Encrypt=False + this switch removes the console warning.
AppContext.SetSwitch("Switch.Microsoft.Data.SqlClient.SuppressInsecureTLSWarning", true);

var builder = WebApplication.CreateBuilder(args);
TokenService.RequireSigningKey(builder.Configuration);

// Cloud Run injects PORT; fall back to the original 5088 locally.
var port = Environment.GetEnvironmentVariable("PORT") is { Length: > 0 } envPort ? envPort : "5088";
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
        options.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
    });

// Only our own front ends may call the API from a browser. Override with
// Cors__AllowedOrigins="https://a.com,https://b.com" (or "*" to allow any origin).
var allowedOrigins = (builder.Configuration["Cors:AllowedOrigins"]
        ?? "https://bopta.dev,https://www.bopta.dev,https://hr-system-prod-999.web.app,https://hr-system-prod-999.firebaseapp.com,http://localhost:4200")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.AllowAnyHeader().AllowAnyMethod();
        if (allowedOrigins.Contains("*")) policy.AllowAnyOrigin();
        else policy.WithOrigins(allowedOrigins);
    });
});

builder.Services.AddSingleton<IBusinessClock, BusinessClock>();
builder.Services.AddSingleton<IPasswordHasher, PasswordHasher>();
builder.Services.AddSingleton<ITokenService, TokenService>();
builder.Services.AddSingleton<IHrRepository, SqlHrRepository>();
builder.Services.AddSingleton<ILeaveDecisionRepository>(sp => (ILeaveDecisionRepository)sp.GetRequiredService<IHrRepository>());
builder.Services.AddSingleton<IAuthService, AuthService>();
builder.Services.AddSingleton<IEmployeeService, EmployeeService>();
builder.Services.AddSingleton<IAttendanceService, AttendanceService>();
builder.Services.AddSingleton<ILeaveService, LeaveService>();
builder.Services.AddSingleton<IPayrollService, PayrollService>();
builder.Services.AddSingleton<IDashboardService, DashboardService>();
builder.Services.AddSingleton<IRoleService, RoleService>();
builder.Services.AddSingleton<IReferenceDataService, ReferenceDataService>();

var app = builder.Build();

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
    app.MapGet(path, () => Results.Ok(new { status = "ok" }));
}
app.UseMiddleware<TokenAuthenticationMiddleware>();
app.MapControllers();

app.Run();
