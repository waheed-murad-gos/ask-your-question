using System.Threading.RateLimiting;
using Azure.Core;
using Azure.Identity;
using GosKnowledge;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
var connection = builder.Configuration.GetConnectionString("Knowledge");
builder.Services.AddDbContext<KnowledgeDb>(options => options.UseSqlServer(connection));
builder.Services.AddIdentity<IdentityUser, IdentityRole>(options =>
{
    options.Password.RequiredLength = 14;
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
}).AddEntityFrameworkStores<KnowledgeDb>();
builder.Services.ConfigureApplicationCookie(options =>
{
    options.Cookie.Name = "GoSKnowledge.Admin";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    options.ExpireTimeSpan = TimeSpan.FromMinutes(30);
    options.SlidingExpiration = false;
    options.Events.OnRedirectToLogin = context => { context.Response.StatusCode = 401; return Task.CompletedTask; };
    options.Events.OnRedirectToAccessDenied = context => { context.Response.StatusCode = 403; return Task.CompletedTask; };
});
builder.Services.AddAuthorizationBuilder().AddPolicy("Admin", policy => policy.RequireRole("Admin"));
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-CSRF-Token";
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
});
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = Uploads.MaxBytes);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = Uploads.MaxBytes + 65536);
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    foreach (var (name, limit, window) in new[] { ("login", 10, 300), ("ask", 8, 60), ("upload", 12, 60) })
    {
        options.AddPolicy(name, context => RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = TimeSpan.FromSeconds(window) }));
    }
});
builder.Services.AddProblemDetails();
var tenantId = builder.Configuration["Azure:TenantId"] is { Length: > 0 } tenant ? tenant : null;
// Local development signs in with Azure CLI only, so a VM's managed identity or another IDE account is never picked up.
builder.Services.AddSingleton<TokenCredential>(builder.Environment.IsDevelopment()
    ? new AzureCliCredential(new AzureCliCredentialOptions { TenantId = tenantId })
    : new DefaultAzureCredential(new DefaultAzureCredentialOptions { TenantId = tenantId }));
builder.Services.AddSingleton<IDocumentStore, BlobDocumentStore>();
builder.Services.AddHttpClient<IFoundryIq, FoundryIq>().ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient<IAgent, FoundryAgent>().ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient<IIndexerTrigger, SearchIndexerTrigger>(http => http.Timeout = TimeSpan.FromSeconds(10))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddScoped<Answers>();

var app = builder.Build();
if (args is ["create-admin", var username])
{
    await AdminSetup.CreateAsync(app.Services, username);
    return;
}

if (!app.Environment.IsEnvironment("Testing"))
{
    AzureSettings.Validate(app.Configuration);
    if (string.IsNullOrWhiteSpace(connection))
        throw new InvalidOperationException("Set ConnectionStrings:Knowledge before starting the application.");
}

app.UseExceptionHandler();
if (!app.Environment.IsDevelopment() && !app.Environment.IsEnvironment("Testing"))
    app.UseHsts();
app.Use(async (context, next) =>
{
    context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    if (context.Request.Path.StartsWithSegments("/api"))
        context.Response.Headers.CacheControl = "no-store";
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseAntiforgery();

var api = app.MapGroup("/api");
api.MapGet("/categories", async (KnowledgeDb db, CancellationToken ct) =>
    await db.Categories.AsNoTracking().OrderBy(x => x.Name).Select(x => new CategoryDto(x.Id, x.Name)).ToListAsync(ct));
api.MapPost("/ask", async (AskRequest request, Answers answers, CancellationToken ct) =>
    await answers.AskAsync(request, ct)).RequireRateLimiting("ask").WithMetadata(new RequestSizeLimitAttribute(8192));

var session = api.MapGroup("/session");
session.MapGet("/", (HttpContext context, IAntiforgery antiforgery) => Results.Ok(new
{
    authenticated = context.User.IsInRole("Admin"),
    csrfToken = antiforgery.GetAndStoreTokens(context).RequestToken
}));
session.MapPost("/login", AdminEndpoints.LoginAsync)
    .RequireRateLimiting("login").WithMetadata(new RequestSizeLimitAttribute(8192)).AddEndpointFilter<RequireCsrf>();

var admin = api.MapGroup("/admin").RequireAuthorization("Admin").AddEndpointFilter<RequireCsrf>();
admin.MapPost("/logout", async (SignInManager<IdentityUser> signIn) =>
{
    await signIn.SignOutAsync();
    return Results.NoContent();
});
admin.MapPost("/categories", AdminEndpoints.AddCategoryAsync).WithMetadata(new RequestSizeLimitAttribute(4096));
admin.MapDelete("/categories/{id:guid}", AdminEndpoints.DeleteCategoryAsync);
admin.MapPost("/documents", Uploads.UploadAsync).RequireRateLimiting("upload");
// Read-only, so it sits outside the CSRF-filtered group.
api.MapGet("/admin/library", AdminEndpoints.LibraryAsync).RequireAuthorization("Admin");

api.MapFallback(() => Results.NotFound());
app.MapFallbackToFile("index.html");
app.Run();

public partial class Program;
