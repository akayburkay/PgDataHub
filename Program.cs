using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.ResponseCompression;
using Npgsql;
using PgDataHub.Auth;
using PgDataHub.Config;
using PgDataHub.Features;
using PgDataHub.Functions;
using PgDataHub.Metadata;
using PgDataHub;
using System.IO.Compression;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.Logging.EventLog;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Http.Timeouts;
using System.Net;
using System.Security.Cryptography.X509Certificates;

if (args.Length == 1 && args[0] == "--hash-admin-password")
{
    var password = Console.ReadLine() ?? throw new InvalidOperationException("Administrator password is required.");
    Console.WriteLine(AdminPassword.Hash(password));
    return;
}
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddWindowsService();

// Windows' default EventLog provider can throw when the process runs under a
// locked-down service identity. Logging must never take the API down.
if (OperatingSystem.IsWindows())
    builder.Logging.AddFilter<EventLogLoggerProvider>(level => false);

builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.Limits.MaxRequestBodySize = 1024 * 1024;
    var servicePort = builder.Configuration.GetValue<int?>("Service:Port");
    if (servicePort is { } port)
    {
        if (port is < 1 or > 65535) throw new InvalidOperationException("Invalid service port.");
        var thumbprint = builder.Configuration["Service:CertThumbprint"] ?? throw new InvalidOperationException("Service certificate is required.");
        using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly);
        var certificate = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false)
            .OfType<X509Certificate2>().FirstOrDefault(c => c.HasPrivateKey)
            ?? throw new InvalidOperationException("Service certificate with private key was not found.");
        options.ListenLocalhost(port, listen => listen.UseHttps(certificate));
    }
});

// PgDataHub admin sessions are server-side random tokens and do not rely on
// Data Protection. Avoid an implicit per-user key repository that can fail for
// restricted Windows service accounts.
builder.Services.AddDataProtection();
builder.Services.Configure<KeyManagementOptions>(options =>
    options.XmlRepository = new InMemoryXmlRepository());

var packagedConfig = Path.Combine(AppContext.BaseDirectory, "data", "pgdatahub.ini");
var configPath = Environment.GetEnvironmentVariable("PGDATAHUB_CONFIG_PATH") ??
    (File.Exists(packagedConfig) ? packagedConfig : "pgdatahub.ini");
var config = PgDataHubConfig.Load(configPath);
DockerConfigBootstrap.Apply(config);

if (config.Server.RequestTimeoutSeconds <= 0)
    throw new InvalidOperationException("server.requestTimeoutSeconds must be greater than zero.");
if (config.Server.ShutdownTimeoutSeconds <= 0)
    throw new InvalidOperationException("server.shutdownTimeoutSeconds must be greater than zero.");

builder.Services.Configure<HostOptions>(options =>
    options.ShutdownTimeout = TimeSpan.FromSeconds(config.Server.ShutdownTimeoutSeconds));
builder.Services.AddRequestTimeouts(options =>
    options.DefaultPolicy = new RequestTimeoutPolicy
    {
        Timeout = TimeSpan.FromSeconds(config.Server.RequestTimeoutSeconds),
        TimeoutStatusCode = StatusCodes.Status504GatewayTimeout
    });

Db.Initialize(config.Database);

builder.Services.AddSingleton(config);

builder.Services.AddSingleton<MetadataService>();
builder.Services.AddSingleton<ConfigService>();

builder.Services.AddSingleton<FeatureQueryBuilder>();

builder.Services.AddScoped<FeatureService>();
builder.Services.AddScoped<CollectionAccessService>();
builder.Services.AddScoped<FunctionService>();
builder.Services.AddHostedService<MetadataListenerService>();

builder.Services.AddSingleton<AuthService>();
builder.Services.AddSingleton<AdminSessionService>();

var authn = builder.Services.AddAuthentication("PgDataHub");
authn.AddPolicyScheme("PgDataHub", displayName: null, options =>
{
    options.ForwardDefaultSelector = ctx =>
    {
        var bearer = ctx.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);
        return bearer && config.Auth.Jwt.Enabled
            ? JwtBearerDefaults.AuthenticationScheme
            : ApiKeyAuthenticationHandler.SchemeName;
    };
});
authn.AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationHandler.SchemeName, null);
authn.AddJwtBearer(options =>
{
    options.MapInboundClaims = false;
    options.Authority = config.Auth.Jwt.Authority;
    options.Audience = config.Auth.Jwt.Audience;
    options.TokenValidationParameters.RoleClaimType = config.Auth.Jwt.RoleClaim;
});
builder.Services.AddAuthorization(options =>
    options.FallbackPolicy = new AuthorizationPolicyBuilder()
        .RequireAssertion(context => !config.Auth.Enabled || context.User.Identity?.IsAuthenticated == true)
        .Build());

builder.Services.AddControllers();
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = Math.Max(1, builder.Configuration.GetValue("ReverseProxy:ForwardLimit", 1));
    foreach (var address in builder.Configuration.GetSection("ReverseProxy:KnownProxies").Get<string[]>() ?? [])
        options.KnownProxies.Add(IPAddress.Parse(address));
    foreach (var network in builder.Configuration.GetSection("ReverseProxy:KnownNetworks").Get<string[]>() ?? [])
        options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
});
builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
{
    var origins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
    if (origins.Length == 0)
        policy.AllowAnyOrigin().WithMethods("GET", "HEAD", "OPTIONS");
    else
        policy.WithOrigins(origins).AllowAnyMethod();
    policy.AllowAnyHeader().WithExposedHeaders("Content-Crs", "Server-Timing",
        "X-Page-Limit", "X-Page-Offset", "X-Total-Count");
}));
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(_ =>
        RateLimitPartition.GetConcurrencyLimiter("application", _ => new ConcurrencyLimiterOptions
        {
            PermitLimit = builder.Configuration.GetValue("Limits:ConcurrentRequests", 100),
            QueueLimit = 0
        }));
    options.AddPolicy("admin-login", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 5, Window = TimeSpan.FromMinutes(1), QueueLimit = 0,
            AutoReplenishment = true
        }));
});

builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;

    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();

    options.MimeTypes =
        ResponseCompressionDefaults.MimeTypes.Concat(
        [
            "application/json",
            "application/geo+json"
        ]);
});

builder.Services.Configure<BrotliCompressionProviderOptions>(options =>
{
    options.Level = CompressionLevel.Fastest;
});

builder.Services.Configure<GzipCompressionProviderOptions>(options =>
{
    options.Level = CompressionLevel.Fastest;
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();
var serverTimingEnabled = builder.Configuration.GetValue("Diagnostics:ServerTiming", false);

app.UseForwardedHeaders();
if (!string.IsNullOrEmpty(config.Server.BasePath))
    app.UsePathBase(config.Server.BasePath);
app.UseExceptionHandler();
app.UseRequestTimeouts();
app.UseStatusCodePages(async statusContext =>
{
    var response = statusContext.HttpContext.Response;
    if (response.ContentLength is > 0 || !string.IsNullOrEmpty(response.ContentType)) return;
    var status = response.StatusCode;
    var title = status switch
    {
        401 => "Authentication required", 403 => "Forbidden", 404 => "Resource not found",
        429 => "Too many requests", _ => "Request failed"
    };
    await response.WriteAsJsonAsync(new Microsoft.AspNetCore.Mvc.ProblemDetails
    {
        Status = status, Title = title,
        Detail = status == 401 ? "Valid credentials are required."
               : status == 403 ? "You do not have permission to access this resource."
               : status == 429 ? "Too many requests. Try again later."
               : "The request could not be completed.",
        Instance = statusContext.HttpContext.Request.Path,
        Extensions = { ["errorId"] = statusContext.HttpContext.TraceIdentifier }
    });
});
app.UseResponseCompression();
app.UseRouting();
app.UseCors();
app.UseRateLimiter();
if (serverTimingEnabled) app.Use(async (context, next) =>
{
    RequestTiming.Begin(context);
    context.Response.OnStarting(() =>
    {
        context.Response.Headers["Server-Timing"] = RequestTiming.Format(context);
        return Task.CompletedTask;
    });
    await next();
});
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    if (context.Request.Path.StartsWithSegments("/admin"))
    {
        context.Response.Headers["X-Frame-Options"] = "DENY";
        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.Headers["Content-Security-Policy"] =
            "default-src 'self'; style-src 'self' 'unsafe-inline'; script-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    }
    await next();
});

// Guard static admin files before StaticFiles can bypass MVC authorization.
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? "";
    var management = context.Request.Path.StartsWithSegments("/admin") ||
        context.Request.Path.StartsWithSegments("/auth/roles") ||
        context.Request.Path.StartsWithSegments("/auth/apikeys");
    if (management && !app.Environment.IsDevelopment() && !context.Request.IsHttps)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.StatusCode =
            path.Equals("/admin/login.html", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/admin/session", StringComparison.OrdinalIgnoreCase) && HttpMethods.IsPost(context.Request.Method)
                ? StatusCodes.Status400BadRequest : StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsJsonAsync(new { error = "HTTPS is required for administrator access." });
        return;
    }
    if (context.Request.Path.StartsWithSegments("/admin"))
    {
        context.Response.Headers.CacheControl = "no-store";
        var loginAsset = path.Equals("/admin/login.html", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/admin/login.js", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/admin/i18n.js", StringComparison.OrdinalIgnoreCase);
        var sessionEndpoint = path.Equals("/admin/session", StringComparison.OrdinalIgnoreCase);
        if (!loginAsset && !sessionEndpoint &&
            !context.RequestServices.GetRequiredService<AdminSessionService>().Validate(context, false))
        {
            if ((HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)) &&
                (path.Equals("/admin", StringComparison.OrdinalIgnoreCase) ||
                 path.Equals("/admin/", StringComparison.OrdinalIgnoreCase) ||
                 path.Equals("/admin/index.html", StringComparison.OrdinalIgnoreCase)))
                context.Response.Redirect(context.Request.PathBase + "/admin/login.html");
            else
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new { error = "Admin login required." });
            }
            return;
        }
    }
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();

// The UI is static; the dynamic specification below retains API/session authorization.
app.UseSwaggerUI(options => options.SwaggerEndpoint("../api", "PgDataHub dynamic API"));

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

app.Run();
