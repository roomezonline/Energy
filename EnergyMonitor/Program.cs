using System.Text;
using System.Threading.RateLimiting;
using EnergyMonitor.Application.Energy;
using EnergyMonitor.Application.Interfaces;
using EnergyMonitor.Application.Services;
using EnergyMonitor.Data;
using EnergyMonitor.Logging;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using EnergyMonitor.Domain.Interfaces;
using EnergyMonitor.Infrastructure.Repositories;
using EnergyMonitor.Infrastructure.Security;
using EnergyMonitor.Infrastructure.Services;
using EnergyMonitor.Middleware;
using EnergyMonitor.Security;
using EnergyMonitor.Services;
using OldDbContext = EnergyMonitor.Data.AppDbContext;
using ICurrentUserService = EnergyMonitor.Services.ICurrentUserService;
using CurrentUserService = EnergyMonitor.Services.CurrentUserService;
using IPdfReportService = EnergyMonitor.Services.IPdfReportService;
using PdfReportService = EnergyMonitor.Services.PdfReportService;
using QuestPDF.Drawing;
using QuestPDF.Infrastructure;
using NewDbContext = EnergyMonitor.Infrastructure.Data.AppDbContext;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

// Thread-pool warm-up.
//
// The default minimum worker count is the CPU count, and above that minimum the pool injects
// at most one new thread roughly every 500 ms. That is fine for a panel and wrong for a fleet:
// after a network blip several hundred meters reconnect inside the same second, and every one
// of those requests needs a thread while it waits on TLS, auth and SQL. The pool then spends
// tens of seconds ramping up, requests queue behind it, the device's own HTTP timeout fires and
// the operator sees a "hung" server whose CPU is idle.
//
// Raising the *minimum* (the maximum is untouched, so the pool still throttles growth under
// load) removes that ramp-up. 200 covers ~500-1000 meters publishing every 15 s; a bigger
// deployment raises Runtime:MinWorkerThreads in configuration, without a rebuild.
{
    var minWorkers = Math.Clamp(builder.Configuration.GetValue("Runtime:MinWorkerThreads", 200), 8, 4000);
    var minIo = Math.Clamp(builder.Configuration.GetValue("Runtime:MinIoThreads", 200), 8, 4000);
    ThreadPool.GetMinThreads(out var currentWorkers, out var currentIo);
    ThreadPool.SetMinThreads(Math.Max(currentWorkers, minWorkers), Math.Max(currentIo, minIo));
}

builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information);

// Rolling file log. Console output is lost on a hosted IIS/public host, which made every
// incident ("the meter stopped storing at 03:10") impossible to reconstruct.
{
    var logDirectory = builder.Configuration["Logging:Directory"];
    if (string.IsNullOrWhiteSpace(logDirectory))
        logDirectory = Path.Combine(builder.Environment.ContentRootPath, "Logs");
    var retainDays = builder.Configuration.GetValue("Logging:RetainDays", 30);
    // Only file-log in a real deployment: the test/DesignTime host has no ContentRoot.
    if (!string.IsNullOrWhiteSpace(logDirectory))
        builder.Logging.AddProvider(new FileLoggerProvider(logDirectory, retainDays));
}

var conn = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is required");

// Pool sizing for a fleet, not a panel.
//
// The ADO.NET default is 100 connections. Every publish checks out a connection for its
// reads/writes, and (when Ingestion:CrossInstanceLock is on) a second one for the
// per-device SQL application lock; alarm evaluation takes a third short-lived context.
// 100 is plenty for a handful of meters and far too few for a few hundred reconnecting at
// once: the pool then queues requests, and the queue looks exactly like a hung server
// (30 s "Timeout expired ... pool" errors) even though the database is healthy.
//
// 200 is a deliberate middle ground: enough headroom for a burst, still well below the
// connection limit of a normal SQL Server instance. It is a configuration value, so a
// larger deployment can raise it (and the server's max worker/connection settings) without
// a rebuild. Values already present in the connection string always win.
{
    var csb = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(conn);
    if (!csb.ContainsKey("Max Pool Size"))
        csb.MaxPoolSize = Math.Clamp(builder.Configuration.GetValue("Database:MaxPoolSize", 200), 10, 1000);
    if (!csb.ContainsKey("Min Pool Size"))
        csb.MinPoolSize = Math.Clamp(builder.Configuration.GetValue("Database:MinPoolSize", 5), 0, 100);
    if (!csb.ContainsKey("Connect Timeout"))
        csb.ConnectTimeout = Math.Clamp(builder.Configuration.GetValue("Database:ConnectTimeoutSeconds", 15), 5, 120);
    conn = csb.ConnectionString;
}

// Old DbContext (primary — migrations, controllers, services)
//
// The SQL Server is reached over the public internet, so a pooled connection can be
// dropped mid-query ("physical connection is not usable", SqlException.Number = -1,
// class 20). EF's default transient list does not include -1, so a perfectly valid
// read/write surfaces as HTTP 500. Retrying those is safe here because every write we
// care about is idempotent at the database level (unique (DeviceId, Timestamp) indexes,
// invoice idempotency keys), and it is the difference between "page broken" and
// "page worked".
var transientErrorNumbers = new[] { -1 };
builder.Services.AddDbContext<OldDbContext>(opts =>
    opts.UseSqlServer(conn, sqlOpts => sqlOpts.EnableRetryOnFailure(
        maxRetryCount: 4,
        maxRetryDelay: TimeSpan.FromSeconds(8),
        errorNumbersToAdd: transientErrorNumbers)));

// New DbContext (read-only for new repositories — no migrations)
builder.Services.AddDbContext<NewDbContext>(opts =>
    opts.UseSqlServer(conn, sqlOpts => sqlOpts.EnableRetryOnFailure(
            maxRetryCount: 4,
            maxRetryDelay: TimeSpan.FromSeconds(8),
            errorNumbersToAdd: transientErrorNumbers)
        .UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery)),
    contextLifetime: ServiceLifetime.Scoped,
    optionsLifetime: ServiceLifetime.Scoped);

// Current user service
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<IRolePermissionProvider, RolePermissionProvider>();
builder.Services.AddScoped<ICurrentUserService, CurrentUserService>();
builder.Services.AddScoped<ICenterAccess, CenterAccess>();
builder.Services.AddScoped<FirmwareService>();
builder.Services.AddHostedService<FirmwareUpdateMonitor>();

// PDF report service
QuestPDF.Settings.License = LicenseType.Community;
var fontPath = Path.Combine(AppContext.BaseDirectory, "Fonts");
if (Directory.Exists(fontPath))
{
    QuestPDF.Settings.EnableCaching = true;
    var fontFiles = new[] { "vazirmatn-300.ttf", "vazirmatn-400.ttf", "vazirmatn-600.ttf", "vazirmatn-700.ttf", "vazirmatn-900.ttf" };
    foreach (var f in fontFiles)
        FontManager.RegisterFont(File.OpenRead(Path.Combine(fontPath, f)));
}
builder.Services.AddScoped<IPdfReportService, PdfReportService>();

// JWT Authentication
var jwtKey = builder.Configuration["Jwt:SecretKey"];
if (string.IsNullOrEmpty(jwtKey))
    throw new InvalidOperationException("Jwt:SecretKey is required in configuration. Set it in appsettings.json or via JWT_SECRET environment variable.");
var jwtIssuer = builder.Configuration["Jwt:Issuer"] ?? "EnergyMonitor";
var jwtAudience = builder.Configuration["Jwt:Audience"] ?? "EnergyMonitor";

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(opts =>
    {
        opts.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = builder.Configuration["Jwt:Issuer"] != null,
            ValidateAudience = builder.Configuration["Jwt:Audience"] != null,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtIssuer,
            ValidAudience = jwtAudience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)),
            ClockSkew = TimeSpan.Zero
        };
    });
builder.Services.AddAuthorization(options =>
{
    // One policy per permission code. Endpoints then read as
    //   [Authorize(Policy = PermissionCodes.DeviceManage)]
    // which is impossible to typo silently: an unknown policy name fails closed at startup.
    foreach (var code in EnergyMonitor.Domain.Security.PermissionCatalog.AllCodes)
    {
        options.AddPolicy(code, policy => policy
            .RequireAuthenticatedUser()
            .AddRequirements(new PermissionRequirement(code)));
    }
});
builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, PermissionAuthorizationHandler>();

// New DI — Repositories
builder.Services.AddScoped<ICenterRepository, CenterRepository>();
builder.Services.AddScoped<IUserRepository, UserRepository>();
builder.Services.AddScoped<IDeviceRepository, DeviceRepository>();
builder.Services.AddScoped<ISnapshotRepository, SnapshotRepository>();
builder.Services.AddScoped<IInvoiceRepository, InvoiceRepository>();
builder.Services.AddScoped<ICalibrationLogRepository, CalibrationLogRepository>();
builder.Services.AddScoped<ITariffRepository, TariffRepository>();
builder.Services.AddScoped<IRepository<EnergyMonitor.Domain.Entities.EnergyLimit>, Repository<EnergyMonitor.Domain.Entities.EnergyLimit>>();

builder.Services.AddScoped<IUnitOfWork, UnitOfWork>();

// New DI — Services

builder.Services.AddScoped<IAuthenticationService, AuthenticationService>();
builder.Services.AddScoped<IEnergySnapshotReader, EnergySnapshotReader>();
builder.Services.AddScoped<IBillingService, BillingService>();
builder.Services.AddScoped<IConsumptionService, ConsumptionService>();
builder.Services.AddScoped<IInvoiceService, InvoiceService>();
builder.Services.AddScoped<IEnergyReconciliationService, EnergyReconciliationService>();
builder.Services.AddScoped<IBillingEvidenceVerifier, BillingEvidenceVerifier>();
builder.Services.AddScoped<SnapshotIntegrityService>();
builder.Services.AddScoped<SnapshotRetentionService>();

// New DI — Cross-cutting
builder.Services.AddSingleton(new JwtTokenGenerator(jwtKey, jwtIssuer, jwtAudience));
builder.Services.AddScoped<ITokenGenerator>(sp => sp.GetRequiredService<JwtTokenGenerator>());
builder.Services.AddScoped<IPasswordHasher, PasswordHasher>();
builder.Services.AddScoped<ITimeProvider, IranTimeProvider>();

// Old DI
builder.Services.AddControllers()
    .AddJsonOptions(opts =>
    {
        opts.JsonSerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles;
        opts.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
    });
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddScoped<AlarmService>();
builder.Services.Configure<IngestionSecurityOptions>(
    builder.Configuration.GetSection(IngestionSecurityOptions.SectionName));
builder.Services.AddScoped<DeviceAuthService>();
builder.Services.AddHostedService<AlarmCleanupService>();
builder.Services.AddHostedService<ConsumptionMonitorService>();
builder.Services.AddHostedService<DeviceSilenceMonitor>();

builder.Services.AddResponseCompression(opts =>
{
    opts.EnableForHttps = true;
    opts.MimeTypes = new[] { "application/octet-stream", "application/wasm", "application/x-dotnet" };
});

// CORS is an allow-list, not "any origin". The API carries bearer tokens and billing
// operations; letting any web page call it is a needless exposure. The Blazor client is
// served from the same origin, so it is unaffected. Extra origins (a LAN test URL, a second
// host name) are added in configuration without a rebuild.
var corsOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
    ?? Array.Empty<string>();
if (corsOrigins.Length == 0)
{
    corsOrigins = new[]
    {
        "https://energy.aysad.ir",
        "http://localhost:5204",
        "http://192.168.1.125:5204"
    };
}
builder.Services.AddCors(opts => opts.AddPolicy("Panel", p => p
    .WithOrigins(corsOrigins)
    .AllowAnyMethod()
    .AllowAnyHeader()));

// Ingestion protection:
//   * per-device token bucket, applied inside the controller after authentication (see
//     DeviceRateLimiter). This is the real guard: it is keyed on authenticated device ids,
//     so an attacker cannot grow it, and it allows ~15x the normal cadence.
//   * the per-IP window below is OPTIONAL and OFF by default (Ingestion:IpRateLimitPerMinute).
//     It used to be a hard 300/min, which is only ~75 meters publishing every 15 s. A site
//     with 500 meters behind one NAT/CGNAT address - the normal case on mobile and many ISP
//     links - would have had most of its own fleet rejected by its own server. Turn it on
//     only when the app is directly reachable and needs a flood guard, and size it above
//     (devices x publishes per minute).
//   * everything else (the panel, static files) is explicitly not limited.
var ingestIpLimitPerMinute = builder.Configuration.GetValue("Ingestion:IpRateLimitPerMinute", 0);

builder.Services.AddRateLimiter(opts =>
{
    opts.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    opts.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
    {
        if (ingestIpLimitPerMinute <= 0 || !ctx.Request.Path.StartsWithSegments("/api/ingestion"))
            return RateLimitPartition.GetNoLimiter("unlimited");

        var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter("ingest-ip:" + ip, _ =>
            new FixedWindowRateLimiterOptions
            {
                PermitLimit = ingestIpLimitPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });
    });

    opts.OnRejected = async (context, ct) =>
    {
        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.HttpContext.Response.Headers.RetryAfter = "6";
        await context.HttpContext.Response.WriteAsJsonAsync(new
        {
            error = "Busy",
            code = "rate_limited",
            retryAfterSeconds = 6
        }, ct);
    };
});

builder.Services.AddSingleton<DeviceRateLimiter>();
builder.Services.AddSingleton<DeviceConfigCache>();
builder.Services.AddSingleton<IngestionMetrics>();
builder.Services.AddHealthChecks();

// Behind the hosting proxy, without this the app sees every request from 127.0.0.1 over
// http: the per-IP rate limiter would treat the whole fleet as one client, and redirects
// would point at http on an https site. The default trust list (loopback only) is kept
// unless the proxy is on another machine, which is opt-in and explicit.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = builder.Configuration.GetValue("Security:ForwardedHeadersLimit", 2);

    if (builder.Configuration.GetValue("Security:TrustForwardedHeaders", false))
    {
        // Trust whatever the immediate proxy sends. Only enable this when the app is not
        // directly reachable, otherwise a client can spoof X-Forwarded-For and dodge the
        // per-IP limiter.
        options.KnownNetworks.Clear();
        options.KnownProxies.Clear();
    }
});

// Off by default: the current deployment terminates TLS at the hosting proxy and may not
// send X-Forwarded-Proto, in which case a redirect loop would take the site down. Enable
// with Security:RequireHttps=true once the proxy is confirmed to forward the scheme.
var requireHttps = builder.Configuration.GetValue("Security:RequireHttps", false);
if (requireHttps)
{
    builder.Services.AddHsts(options =>
    {
        options.MaxAge = TimeSpan.FromDays(180);
        options.IncludeSubDomains = false;
        options.Preload = false;
    });
}

var app = builder.Build();

// Fail closed outside Development: "signed" data whose key is the public development key is
// worse than unsigned data, because it looks trustworthy. See AnchorKeyPolicy.
var anchorKeyProblem = AnchorKeyPolicy.Validate(builder.Configuration["Integrity:AnchorSigningKey"]);
if (anchorKeyProblem is not null)
{
    if (app.Environment.IsDevelopment())
        app.Logger.LogWarning("Integrity: {Problem}", anchorKeyProblem);
    else
        throw new InvalidOperationException(anchorKeyProblem);
}

// Operability warning: without per-device keys every known+active DeviceId is trusted.
// This is the deliberate migration state (fleet has no keys in NVS yet); it must be
// loud in the log so nobody mistakes it for full device authentication.
if (!builder.Configuration.GetValue<bool>("Ingestion:RequireDeviceAuth"))
{
    app.Logger.LogWarning(
        "Ingestion: RequireDeviceAuth=false — devices are accepted on DeviceId alone. " +
        "Provision keys via POST /api/v2/devices/api-keys/bulk, then set RequireDeviceAuth=true.");
}

// Zero-touch enrolment needs a strong, stable secret: it is the HMAC key behind both
// the enrolment tokens and the derived device keys. A missing or short secret must not
// silently disable enrolment (devices would then never get a key) and must never be a
// guessable string. Fail closed outside Development.
{
    var opts = builder.Configuration.GetSection(IngestionSecurityOptions.SectionName)
        .Get<IngestionSecurityOptions>() ?? new IngestionSecurityOptions();
    string? secretProblem = null;
    if (opts.AutoProvisionKeys)
    {
        if (string.IsNullOrWhiteSpace(opts.EnrollmentSecret))
            secretProblem = "Ingestion:AutoProvisionKeys=true but Ingestion:EnrollmentSecret is empty.";
        else if (opts.EnrollmentSecret.Trim().Length < 32)
            secretProblem = "Ingestion:EnrollmentSecret must be at least 32 characters.";
        else if (opts.AutoProvisionUntilUtc is { } until && until <= DateTime.UtcNow)
            app.Logger.LogWarning(
                "Ingestion: enrolment window already closed at {Until:o}; unprovisioned devices cannot enrol.",
                until);
        else
            app.Logger.LogInformation(
                "Ingestion: zero-touch enrolment is OPEN (AutoProvisionKeys=true, until {Until}).",
                opts.AutoProvisionUntilUtc?.ToString("o") ?? "no deadline");
    }
    else
    {
        app.Logger.LogInformation("Ingestion: zero-touch enrolment is CLOSED (AutoProvisionKeys=false).");
    }

    if (secretProblem is not null)
    {
        if (app.Environment.IsDevelopment())
            app.Logger.LogWarning("Ingestion: {Problem}", secretProblem);
        else
            throw new InvalidOperationException(secretProblem);
    }
}

// Secret reuse check. The values this deployment used before the 2026 rotation were visible
// in a console log and in a published archive; if any of them is still configured, every
// signed token and every stored anchor is forgeable by whoever saw them. Startup stays up
// (a metering site must not go dark over configuration) but the condition is loud in the
// log and in /health so it cannot be forgotten.
var secretFindings = SecretHygiene.Inspect(builder.Configuration);
foreach (var finding in secretFindings)
{
    app.Logger.LogError(
        "SECURITY: {Secret} still uses a previously exposed value ({Exposure}, fingerprint {Fingerprint}). Rotate it — see docs/secrets-rotation.md.",
        finding.Secret, finding.Exposure, finding.Fingerprint);
}
if (secretFindings.Count > 0)
    app.Logger.LogError(
        "SECURITY: {Count} secret(s) need rotation. /health reports status=degraded until they are replaced.",
        secretFindings.Count);

// Must run before anything reads the client address or scheme (rate limiter, auth audit).
app.UseForwardedHeaders();

// Exception handling middleware
app.UseMiddleware<ExceptionHandlingMiddleware>();

// Database setup
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();
    var newDb = scope.ServiceProvider.GetRequiredService<NewDbContext>();
    newDb.Database.EnsureCreated();

    var logger = scope.ServiceProvider.GetRequiredService<ILogger<object>>();

    // Add new columns if missing (for existing DB)
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Centers') AND name = 'LastTotalPower')
BEGIN
    ALTER TABLE Centers ADD LastTotalPower float NULL;
    ALTER TABLE Centers ADD LastTotalEnergyKWh float NULL;
    ALTER TABLE Centers ADD LastVoltage float NULL;
    ALTER TABLE Centers ADD LastCurrent float NULL;
    ALTER TABLE Centers ADD LastFrequency float NULL;
    ALTER TABLE Centers ADD LastDataTimestamp datetime2 NULL;
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: Centers columns"); }

    // Create DeviceConfigs table + add IsSavingEnabled column
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('DeviceConfigs') AND type = 'U')
BEGIN
    CREATE TABLE DeviceConfigs (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        DeviceId nvarchar(450) NOT NULL,
        OverVoltageThreshold float NOT NULL DEFAULT 260,
        UnderVoltageThreshold float NOT NULL DEFAULT 195,
        OverCurrentThreshold float NOT NULL DEFAULT 20,
        PhaseImbalanceThreshold float NOT NULL DEFAULT 15,
        LowPFThreshold float NOT NULL DEFAULT 0.80,
        FreqMinThreshold float NOT NULL DEFAULT 49.5,
        FreqMaxThreshold float NOT NULL DEFAULT 50.5,
        HighPowerThreshold float NOT NULL DEFAULT 5000,
        TemperatureThreshold float NOT NULL DEFAULT 40,
        TempOffsetC decimal(10,2) NOT NULL DEFAULT 0,
        PublishIntervalMs int NOT NULL DEFAULT 15000,
        IsSavingEnabled bit NOT NULL DEFAULT 1,
        AlarmSoundEnabled bit NOT NULL DEFAULT 1,
        AlarmOverVoltageEnabled bit NOT NULL DEFAULT 1,
        AlarmUnderVoltageEnabled bit NOT NULL DEFAULT 1,
        AlarmOverCurrentEnabled bit NOT NULL DEFAULT 1,
        AlarmPhaseImbalanceEnabled bit NOT NULL DEFAULT 1,
        AlarmLowPfEnabled bit NOT NULL DEFAULT 1,
        AlarmFrequencyEnabled bit NOT NULL DEFAULT 1,
        AlarmHighPowerEnabled bit NOT NULL DEFAULT 1,
        AlarmTemperatureEnabled bit NOT NULL DEFAULT 1,
        AlarmPhaseLossEnabled bit NOT NULL DEFAULT 1,
        AlarmRevision int NOT NULL DEFAULT 1,
        UpdatedAt datetime2 NOT NULL DEFAULT GETUTCDATE()
    );
    CREATE UNIQUE INDEX IX_DeviceConfigs_DeviceId ON DeviceConfigs (DeviceId);
END
ELSE IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('DeviceConfigs') AND name = 'IsSavingEnabled')
BEGIN
    ALTER TABLE DeviceConfigs ADD IsSavingEnabled bit NOT NULL DEFAULT 1;
END
ELSE IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('DeviceConfigs') AND name = 'AlarmSoundEnabled')
BEGIN
    ALTER TABLE DeviceConfigs ADD AlarmSoundEnabled bit NOT NULL DEFAULT 1;
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: IsSavingEnabled column"); }

    // Add TemperatureThreshold column to DeviceConfigs if missing
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('DeviceConfigs') AND name = 'TemperatureThreshold')
BEGIN
    ALTER TABLE DeviceConfigs ADD TemperatureThreshold float NOT NULL DEFAULT 40;
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: TemperatureThreshold column"); }

    // Centralised alarm rules: per-alarm enable switches + revision on DeviceConfigs,
    // and the applied/clear handshake columns on Devices.
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('DeviceConfigs') AND name = 'AlarmOverVoltageEnabled')
    ALTER TABLE DeviceConfigs ADD AlarmOverVoltageEnabled bit NOT NULL DEFAULT 1 WITH VALUES;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('DeviceConfigs') AND name = 'AlarmUnderVoltageEnabled')
    ALTER TABLE DeviceConfigs ADD AlarmUnderVoltageEnabled bit NOT NULL DEFAULT 1 WITH VALUES;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('DeviceConfigs') AND name = 'AlarmOverCurrentEnabled')
    ALTER TABLE DeviceConfigs ADD AlarmOverCurrentEnabled bit NOT NULL DEFAULT 1 WITH VALUES;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('DeviceConfigs') AND name = 'AlarmPhaseImbalanceEnabled')
    ALTER TABLE DeviceConfigs ADD AlarmPhaseImbalanceEnabled bit NOT NULL DEFAULT 1 WITH VALUES;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('DeviceConfigs') AND name = 'AlarmLowPfEnabled')
    ALTER TABLE DeviceConfigs ADD AlarmLowPfEnabled bit NOT NULL DEFAULT 1 WITH VALUES;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('DeviceConfigs') AND name = 'AlarmFrequencyEnabled')
    ALTER TABLE DeviceConfigs ADD AlarmFrequencyEnabled bit NOT NULL DEFAULT 1 WITH VALUES;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('DeviceConfigs') AND name = 'AlarmHighPowerEnabled')
    ALTER TABLE DeviceConfigs ADD AlarmHighPowerEnabled bit NOT NULL DEFAULT 1 WITH VALUES;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('DeviceConfigs') AND name = 'AlarmTemperatureEnabled')
    ALTER TABLE DeviceConfigs ADD AlarmTemperatureEnabled bit NOT NULL DEFAULT 1 WITH VALUES;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('DeviceConfigs') AND name = 'AlarmPhaseLossEnabled')
    ALTER TABLE DeviceConfigs ADD AlarmPhaseLossEnabled bit NOT NULL DEFAULT 1 WITH VALUES;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('DeviceConfigs') AND name = 'AlarmRevision')
    ALTER TABLE DeviceConfigs ADD AlarmRevision int NOT NULL DEFAULT 1 WITH VALUES;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('DeviceConfigs') AND name = 'TempOffsetC')
    ALTER TABLE DeviceConfigs ADD TempOffsetC decimal(10,2) NOT NULL DEFAULT 0 WITH VALUES;");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: alarm columns on DeviceConfigs"); }

    // Create Devices table if missing
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('Devices') AND type = 'U')
BEGIN
    CREATE TABLE Devices (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        DeviceId nvarchar(450) NOT NULL,
        DisplayName nvarchar(max) NOT NULL DEFAULT N'',
        MacAddress nvarchar(max) NULL,
        CenterId uniqueidentifier NOT NULL DEFAULT '215f4a2a-5ef2-4ef8-97e9-f717adc7f845',
        IsActive bit NOT NULL DEFAULT 1,
        Location nvarchar(max) NULL,
        LastSeenAt datetime2 NULL,
        CreatedAt datetime2 NOT NULL DEFAULT GETUTCDATE()
    );
    CREATE UNIQUE INDEX IX_Devices_DeviceId ON Devices (DeviceId);
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: Devices table"); }

    // Alarm revision/clear handshake columns on Devices. Must run after the table exists so
    // a fresh install gets them too (an ALTER on a missing table would be swallowed).
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'AlarmAppliedRevision')
    ALTER TABLE Devices ADD AlarmAppliedRevision int NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'AlarmAppliedAt')
    ALTER TABLE Devices ADD AlarmAppliedAt datetime2 NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'AlarmClearEpoch')
    ALTER TABLE Devices ADD AlarmClearEpoch int NOT NULL DEFAULT 0 WITH VALUES;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'AlarmClearApplied')
    ALTER TABLE Devices ADD AlarmClearApplied int NULL;");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: alarm handshake columns on Devices"); }

    // Add Phase connection status columns to Devices if missing
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'PhaseAConnected')
BEGIN
    ALTER TABLE Devices ADD PhaseAConnected bit NOT NULL DEFAULT 1;
    ALTER TABLE Devices ADD PhaseBConnected bit NOT NULL DEFAULT 1;
    ALTER TABLE Devices ADD PhaseCConnected bit NOT NULL DEFAULT 1;
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: Phase connection columns"); }

    // Add ResetPending columns (one-shot device data-reset flag) to Devices
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'ResetPending')
BEGIN
    ALTER TABLE Devices ADD ResetPending bit NOT NULL DEFAULT 0;
    ALTER TABLE Devices ADD ResetRequestedAt datetime2 NULL;
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: ResetPending column"); }

    // Firmware OTA: last version the meter reported, plus the release/job tables.
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'FirmwareVersion')
BEGIN
    ALTER TABLE Devices ADD FirmwareVersion nvarchar(32) NULL;
    ALTER TABLE Devices ADD FirmwareReportedAt datetime2 NULL;
    ALTER TABLE Devices ADD FirmwareUpdatedAt datetime2 NULL;
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: firmware columns on Devices"); }

    // Manual multiplicative calibration: one factor set per phase. New rows (and every
    // existing device after this migration) default to a NEUTRAL 1.0000, so an
    // uncalibrated meter reports the raw PZEM value instead of silently multiplying it by
    // a leftover factory constant. Revision starts at 1 so the first publish after the
    // 9.18 firmware receives the factor set without an operator touching the device.
    try
    {
        var factorColumns = new[]
        {
            "VA", "IA", "PA", "PfA", "EA", "OA",
            "VB", "IB", "PB", "PfB", "EB", "OB",
            "VC", "IC", "PC", "PfC", "EC", "OC"
        };

        foreach (var col in factorColumns)
        {
            // Offsets are additive amps and default to 0; every gain defaults to 1.
            var isOffset = col.Length == 2 && col[0] == 'O';
            // Column names come from the fixed array above (never user input), so plain
            // concatenation is safe here and keeps the SQL-injection analyzer quiet.
            var sql = "\nIF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'Cal"
                      + col + "')\n    ALTER TABLE Devices ADD Cal" + col
                      + " decimal(9,4) NOT NULL DEFAULT " + (isOffset ? "0" : "1") + " WITH VALUES;";
            db.Database.ExecuteSqlRaw(sql);
        }

        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'CalEnabled')
    ALTER TABLE Devices ADD CalEnabled bit NOT NULL DEFAULT 1 WITH VALUES;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'CalRevision')
    ALTER TABLE Devices ADD CalRevision int NOT NULL DEFAULT 1 WITH VALUES;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'CalAppliedRevision')
    ALTER TABLE Devices ADD CalAppliedRevision int NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'CalAppliedAt')
    ALTER TABLE Devices ADD CalAppliedAt datetime2 NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'CalUpdatedAt')
    ALTER TABLE Devices ADD CalUpdatedAt datetime2 NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'CalUpdatedBy')
    ALTER TABLE Devices ADD CalUpdatedBy nvarchar(256) NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'CalNote')
    ALTER TABLE Devices ADD CalNote nvarchar(500) NULL;");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: calibration columns on Devices"); }

    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('FirmwareReleases') AND type = 'U')
BEGIN
    CREATE TABLE FirmwareReleases (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        Model nvarchar(60) NOT NULL DEFAULT 'energy_monitor',
        Version nvarchar(32) NOT NULL,
        FileName nvarchar(200) NOT NULL DEFAULT N'',
        FilePath nvarchar(400) NOT NULL DEFAULT N'',
        SizeBytes bigint NOT NULL DEFAULT 0,
        Sha256 nvarchar(64) NOT NULL DEFAULT N'',
        ReleaseNotes nvarchar(max) NULL,
        IsActive bit NOT NULL DEFAULT 0,
        CreatedAt datetime2 NOT NULL DEFAULT GETUTCDATE(),
        CreatedBy nvarchar(max) NULL,
        ActivatedAt datetime2 NULL
    );
    CREATE UNIQUE INDEX IX_FirmwareReleases_Model_Version ON FirmwareReleases (Model, Version);
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: FirmwareReleases table"); }

    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('FirmwareUpdateJobs') AND type = 'U')
BEGIN
    CREATE TABLE FirmwareUpdateJobs (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        DeviceGuid uniqueidentifier NOT NULL,
        DeviceId nvarchar(100) NOT NULL,
        CenterId uniqueidentifier NOT NULL,
        ReleaseId uniqueidentifier NOT NULL,
        FromVersion nvarchar(32) NOT NULL DEFAULT N'',
        TargetVersion nvarchar(32) NOT NULL DEFAULT N'',
        Status nvarchar(20) NOT NULL DEFAULT N'Pending',
        CreatedAt datetime2 NOT NULL DEFAULT GETUTCDATE(),
        CreatedBy nvarchar(max) NULL,
        DeliveredAt datetime2 NULL,
        CompletedAt datetime2 NULL,
        LastReportAt datetime2 NULL,
        Attempts int NOT NULL DEFAULT 0,
        Error nvarchar(500) NULL,
        Message nvarchar(200) NULL
    );
    CREATE INDEX IX_FirmwareUpdateJobs_DeviceId_Status ON FirmwareUpdateJobs (DeviceId, Status);
    CREATE INDEX IX_FirmwareUpdateJobs_CreatedAt ON FirmwareUpdateJobs (CreatedAt);
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: FirmwareUpdateJobs table"); }

    // Board types: the fleet is no longer limited to the two boards that used to be
    // hard-coded in FirmwareService. A SuperAdmin defines each board once, device creation
    // picks one, and a release is bound to exactly one board. Code is kept equal to the
    // legacy FirmwareReleases.Model so existing rows and the unique (Model, Version) index
    // keep working without a data rewrite.
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('BoardTypes') AND type = 'U')
BEGIN
    CREATE TABLE BoardTypes (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        Code nvarchar(60) NOT NULL,
        Name nvarchar(120) NOT NULL,
        HardwareTag nvarchar(32) NOT NULL,
        VersionFile nvarchar(64) NOT NULL,
        StableBin nvarchar(128) NOT NULL,
        DefaultPhaseCount int NOT NULL DEFAULT 3,
        IsActive bit NOT NULL DEFAULT 1,
        SortOrder int NOT NULL DEFAULT 0,
        Notes nvarchar(500) NULL,
        CreatedAt datetime2 NOT NULL DEFAULT GETUTCDATE(),
        CreatedBy nvarchar(256) NULL
    );
    CREATE UNIQUE INDEX IX_BoardTypes_Code ON BoardTypes (Code);
    CREATE UNIQUE INDEX IX_BoardTypes_HardwareTag ON BoardTypes (HardwareTag);
END");

        // Seed the two boards that already exist in production. Fixed ids keep this
        // migration idempotent across restarts.
        //
        // The classic build predates HW_TAG, so it cannot report a tag. Its upload check
        // instead matches the uppercase "ESP32" literal that is compiled into every classic
        // image (\"Energy Monitor - ESP32 Client\"). The D1 image also contains that literal,
        // but the foreign-tag check below rejects it because the D1 tag is longer and present.
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM BoardTypes WHERE Code = 'energy_monitor')
    INSERT INTO BoardTypes (Id, Code, Name, HardwareTag, VersionFile, StableBin, SortOrder)
    VALUES ('11111111-1111-1111-1111-111111111111', 'energy_monitor',
            N'ESP32 (برد اصلی)', 'ESP32', 'version.txt', 'energy_monitor.ino.bin', 1);

IF NOT EXISTS (SELECT 1 FROM BoardTypes WHERE Code = 'energy_monitor_d1')
    INSERT INTO BoardTypes (Id, Code, Name, HardwareTag, VersionFile, StableBin, SortOrder)
    VALUES ('22222222-2222-2222-2222-222222222222', 'energy_monitor_d1',
            N'Wemos D1 mini ESP32', 'd1mini32', 'version_d1.txt', 'energy_monitor_d1.ino.bin', 2);

-- Correct the earlier lowercase default without touching an admin-edited value.
UPDATE BoardTypes SET HardwareTag = 'ESP32'
WHERE Code = 'energy_monitor' AND HardwareTag = 'esp32';");

        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'BoardTypeId')
    ALTER TABLE Devices ADD BoardTypeId uniqueidentifier NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('FirmwareReleases') AND name = 'BoardTypeId')
    ALTER TABLE FirmwareReleases ADD BoardTypeId uniqueidentifier NULL;");

        // Indexes in a separate batch: SQL Server compiles a batch as a unit, so a
        // CREATE INDEX that names a column added earlier in the same batch can fail.
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Devices_BoardTypeId' AND object_id = OBJECT_ID('Devices'))
    CREATE INDEX IX_Devices_BoardTypeId ON Devices (BoardTypeId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_FirmwareReleases_BoardTypeId' AND object_id = OBJECT_ID('FirmwareReleases'))
    CREATE INDEX IX_FirmwareReleases_BoardTypeId ON FirmwareReleases (BoardTypeId);");

        // Releases: Model is the authoritative legacy key.
        db.Database.ExecuteSqlRaw(@"
UPDATE r SET BoardTypeId = b.Id
FROM FirmwareReleases r
JOIN BoardTypes b ON b.Code = r.Model
WHERE r.BoardTypeId IS NULL;");

        // Devices: the tag the hardware actually reported wins. Anything that never
        // reported a tag is a classic board, which is the same default the old
        // FirmwareChannel.ForHardwareTag used - so no meter becomes un-updatable.
        db.Database.ExecuteSqlRaw(@"
UPDATE d SET BoardTypeId = b.Id
FROM Devices d
JOIN BoardTypes b ON b.HardwareTag = d.HardwareTag
WHERE d.BoardTypeId IS NULL;

UPDATE Devices
SET BoardTypeId = '11111111-1111-1111-1111-111111111111'
WHERE BoardTypeId IS NULL;");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: BoardTypes table and device/release links"); }

    // Add PhaseCount column (1=single-phase, 3=three-phase)
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'PhaseCount')
BEGIN
    ALTER TABLE Devices ADD PhaseCount int NOT NULL DEFAULT 3;
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: PhaseCount column"); }

    // Add EnergyA/B/C columns if missing
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('EnergySnapshots') AND name = 'EnergyA')
BEGIN
    ALTER TABLE EnergySnapshots ADD EnergyA float NOT NULL DEFAULT 0;
    ALTER TABLE EnergySnapshots ADD EnergyB float NOT NULL DEFAULT 0;
    ALTER TABLE EnergySnapshots ADD EnergyC float NOT NULL DEFAULT 0;
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: EnergyA/B/C columns"); }

    // Add Temperature column to EnergySnapshots if missing
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('EnergySnapshots') AND name = 'Temperature')
BEGIN
    ALTER TABLE EnergySnapshots ADD Temperature float NOT NULL DEFAULT 0;
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: Temperature column"); }

    // Add PersianTimestamp column to EnergySnapshots if missing
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('EnergySnapshots') AND name = 'PersianTimestamp')
    ALTER TABLE EnergySnapshots ADD PersianTimestamp nvarchar(max) NOT NULL DEFAULT '';");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: EnergySnapshots PersianTimestamp column"); }

    // Tamper-evident snapshot chain (see SnapshotChainEngine). Nullable so legacy rows stay
    // valid and are reported as "unchained" instead of being silently treated as sealed.
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('EnergySnapshots') AND name = 'PrevHash')
    ALTER TABLE EnergySnapshots ADD PrevHash nvarchar(64) NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('EnergySnapshots') AND name = 'RecordHash')
    ALTER TABLE EnergySnapshots ADD RecordHash nvarchar(64) NULL;");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: EnergySnapshots chain columns"); }

    // Single-source measurement columns (apparent VA, reactive VAr, total PF).
    // They are stored exactly as the device measured them so the dashboard/report/mobile
    // never rebuild S and Q from V/I/P again. Default 0 keeps legacy rows readable.
    //
    // The type MUST be decimal, matching the C# properties. An earlier version of this
    // migration created them as `float`; EF then asked SqlDataReader for a Decimal and got
    // a Double, which threw InvalidCastException on *every* read and turned
    // /api/dashboard/fulldata/<id> into a 500 ("device looks offline" while publishes were
    // fine). New installs get decimal straight away; existing databases are repaired below.
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('EnergySnapshots') AND name = 'ApparentA')
BEGIN
    ALTER TABLE EnergySnapshots ADD ApparentA decimal(18,4) NOT NULL DEFAULT 0;
    ALTER TABLE EnergySnapshots ADD ReactiveA decimal(18,4) NOT NULL DEFAULT 0;
    ALTER TABLE EnergySnapshots ADD ApparentB decimal(18,4) NOT NULL DEFAULT 0;
    ALTER TABLE EnergySnapshots ADD ReactiveB decimal(18,4) NOT NULL DEFAULT 0;
    ALTER TABLE EnergySnapshots ADD ApparentC decimal(18,4) NOT NULL DEFAULT 0;
    ALTER TABLE EnergySnapshots ADD ReactiveC decimal(18,4) NOT NULL DEFAULT 0;
    ALTER TABLE EnergySnapshots ADD ApparentTotal decimal(18,4) NOT NULL DEFAULT 0;
    ALTER TABLE EnergySnapshots ADD ReactiveTotal decimal(18,4) NOT NULL DEFAULT 0;
    ALTER TABLE EnergySnapshots ADD PfTotal decimal(18,4) NOT NULL DEFAULT 0;
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: EnergySnapshots S/Q columns"); }

    // Repair databases created by the float version of the migration above. Idempotent:
    // the block only runs while at least one of the nine columns is still float/real.
    // The DEFAULT constraint must be dropped before ALTER COLUMN (SQL Server 5074/4922)
    // and re-added afterwards, so the statement is built dynamically per column.
    try
    {
        db.Database.ExecuteSqlRaw(@"
DECLARE @drop nvarchar(max) = N'', @alter nvarchar(max) = N'', @add nvarchar(max) = N'';
SELECT @drop  = @drop  + N'ALTER TABLE dbo.EnergySnapshots DROP CONSTRAINT ' + QUOTENAME(dc.name) + N';' + CHAR(10),
       @alter = @alter + N'ALTER TABLE dbo.EnergySnapshots ALTER COLUMN ' + QUOTENAME(c.name) + N' decimal(18,4) NOT NULL;' + CHAR(10),
       @add   = @add   + N'ALTER TABLE dbo.EnergySnapshots ADD CONSTRAINT DF_EnergySnapshots_' + c.name + N' DEFAULT 0 FOR ' + QUOTENAME(c.name) + N';' + CHAR(10)
FROM sys.columns c
JOIN sys.types t ON t.user_type_id = c.user_type_id
LEFT JOIN sys.default_constraints dc
       ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id
WHERE c.object_id = OBJECT_ID('dbo.EnergySnapshots')
  AND c.name IN ('ApparentA','ReactiveA','ApparentB','ReactiveB','ApparentC',
                 'ReactiveC','ApparentTotal','ReactiveTotal','PfTotal')
  AND t.name IN ('float','real');
IF @alter <> N''
BEGIN
    IF @drop <> N'' EXEC sp_executesql @drop;
    EXEC sp_executesql @alter;
    IF @add <> N'' EXEC sp_executesql @add;
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: EnergySnapshots S/Q column type repair"); }

    // One-time backfill for rows stored before firmware 9.10 sent S/Q. The WHERE clause
    // makes it self-disabling: rows already carrying a value are never touched again, so
    // device-measured numbers are never overwritten by a derived one.
    try
    {
        var backfilled = db.Database.ExecuteSqlRaw(@"
UPDATE EnergySnapshots
SET ApparentA = VoltageA * CurrentA,
    ApparentB = VoltageB * CurrentB,
    ApparentC = VoltageC * CurrentC,
    ApparentTotal = VoltageA * CurrentA + VoltageB * CurrentB + VoltageC * CurrentC,
    ReactiveA = CASE WHEN VoltageA * CurrentA > PowerA
                     THEN SQRT((VoltageA * CurrentA) * (VoltageA * CurrentA) - PowerA * PowerA) ELSE 0 END,
    ReactiveB = CASE WHEN VoltageB * CurrentB > PowerB
                     THEN SQRT((VoltageB * CurrentB) * (VoltageB * CurrentB) - PowerB * PowerB) ELSE 0 END,
    ReactiveC = CASE WHEN VoltageC * CurrentC > PowerC
                     THEN SQRT((VoltageC * CurrentC) * (VoltageC * CurrentC) - PowerC * PowerC) ELSE 0 END,
    PfTotal = CASE WHEN (VoltageA * CurrentA + VoltageB * CurrentB + VoltageC * CurrentC) > 0
                   THEN CASE WHEN TotalPower / (VoltageA * CurrentA + VoltageB * CurrentB + VoltageC * CurrentC) > 1
                             THEN 1 ELSE TotalPower / (VoltageA * CurrentA + VoltageB * CurrentB + VoltageC * CurrentC) END
                   ELSE 0 END
WHERE ApparentA = 0 AND ApparentB = 0 AND ApparentC = 0
  AND (CurrentA > 0 OR CurrentB > 0 OR CurrentC > 0)");
        if (backfilled > 0)
            logger.LogInformation("Migration: backfilled S/Q/PF for {Count} legacy snapshot rows", backfilled);
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: EnergySnapshots S/Q backfill"); }

    // Signed external anchors of the chain head (see ChainAnchorEngine). Append-only.
    // Schema is explicit: the app's login has a non-dbo default schema, so an unqualified
    // CREATE TABLE would silently land outside dbo and break resets/backups that assume dbo.
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('dbo.EnergyChainAnchors') AND type = 'U')
BEGIN
    CREATE TABLE dbo.EnergyChainAnchors (
        Id int IDENTITY(1,1) NOT NULL PRIMARY KEY,
        DeviceId nvarchar(100) NOT NULL,
        HeadHash nvarchar(64) NOT NULL,
        HeadTicks bigint NOT NULL,
        [RowCount] int NOT NULL,
        CreatedAtUtc datetime2 NOT NULL,
        Signature nvarchar(64) NOT NULL,
        Note nvarchar(400) NULL
    );
    CREATE INDEX IX_EnergyChainAnchors_DeviceId_CreatedAtUtc
        ON dbo.EnergyChainAnchors (DeviceId, CreatedAtUtc);
END
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.EnergyChainAnchors') AND name = 'Note')
    ALTER TABLE dbo.EnergyChainAnchors ADD Note nvarchar(400) NULL;");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: EnergyChainAnchors table"); }

    // Signed retention roots (see RetentionRootEngine). Append-only: one row per prune per device.
    // Explicit dbo schema for the same reason as the anchor table above.
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('dbo.EnergySnapshotRetentionRoots') AND type = 'U')
BEGIN
    CREATE TABLE dbo.EnergySnapshotRetentionRoots (
        Id int IDENTITY(1,1) NOT NULL PRIMARY KEY,
        DeviceId nvarchar(100) NOT NULL,
        FirstRetainedTicks bigint NOT NULL,
        FirstRetainedPrevHash nvarchar(64) NULL,
        PrunedRows int NOT NULL,
        PrunedThroughTicks bigint NOT NULL,
        PrunedThroughHash nvarchar(64) NULL,
        CreatedAtUtc datetime2 NOT NULL,
        Signature nvarchar(64) NOT NULL,
        Note nvarchar(400) NULL
    );
    CREATE INDEX IX_EnergySnapshotRetentionRoots_DeviceId_CreatedAtUtc
        ON dbo.EnergySnapshotRetentionRoots (DeviceId, CreatedAtUtc);
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: EnergySnapshotRetentionRoots table"); }

    // Create EnergyConsumptions table if missing
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('EnergyConsumptions') AND type = 'U')
BEGIN
    CREATE TABLE EnergyConsumptions (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        DeviceId nvarchar(450) NOT NULL,
        Timestamp datetime2 NOT NULL,
        DeltaA float NOT NULL DEFAULT 0,
        PeakCurrentA float NOT NULL DEFAULT 0,
        PeakPowerA float NOT NULL DEFAULT 0,
        DeltaB float NOT NULL DEFAULT 0,
        PeakCurrentB float NOT NULL DEFAULT 0,
        PeakPowerB float NOT NULL DEFAULT 0,
        DeltaC float NOT NULL DEFAULT 0,
        PeakCurrentC float NOT NULL DEFAULT 0,
        PeakPowerC float NOT NULL DEFAULT 0,
        IsBackfill bit NOT NULL DEFAULT 0
    );
    CREATE UNIQUE INDEX IX_EnergyConsumptions_DeviceId_Timestamp ON EnergyConsumptions (DeviceId, Timestamp);
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: EnergyConsumptions table"); }

    // Ensure query index exists even if table was created outside this block.
    // Covered (INCLUDE) so the dashboard/report SUMs never touch the clustered table.
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('EnergyConsumptions') AND name = 'IX_EnergyConsumptions_DeviceId_Timestamp')
    CREATE NONCLUSTERED INDEX IX_EnergyConsumptions_DeviceId_Timestamp ON EnergyConsumptions (DeviceId, Timestamp) INCLUDE (DeltaA, DeltaB, DeltaC);");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: EnergyConsumptions index"); }

    // Legacy retries inserted the same (DeviceId, Timestamp) twice. Billing already
    // collapses them, but the dashboard and reports summed the table directly, so the
    // live screen could show more energy than the invoice. Delete the extra copies once
    // (keep the lowest Id, exactly the row billing kept) and then make the database refuse
    // new ones: ingestion is serialised per device and only accepts strictly newer
    // timestamps, so a genuine duplicate can only be a retry.
    try
    {
        var removed = db.Database.ExecuteSqlRaw(@"
;WITH dup AS (
    SELECT Id, ROW_NUMBER() OVER (PARTITION BY DeviceId, [Timestamp] ORDER BY Id) AS rn
    FROM dbo.EnergyConsumptions
)
DELETE FROM dup WHERE rn > 1;");
        if (removed > 0)
            logger.LogWarning("Migration: removed {Count} duplicate EnergyConsumptions rows", removed);
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: EnergyConsumptions duplicate cleanup"); }

    try
    {
        // The unique index is the guarantee that every reader (dashboard, reports, mobile,
        // billing) totals the same rows. If the cleanup above could not run, creating it
        // fails and the covered non-unique index above keeps the queries fast.
        db.Database.ExecuteSqlRaw(@"
IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('EnergyConsumptions') AND name = 'IX_EnergyConsumptions_DeviceId_Timestamp' AND is_unique = 0)
    DROP INDEX IX_EnergyConsumptions_DeviceId_Timestamp ON EnergyConsumptions;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('EnergyConsumptions') AND name = 'IX_EnergyConsumptions_DeviceId_Timestamp')
    CREATE UNIQUE NONCLUSTERED INDEX IX_EnergyConsumptions_DeviceId_Timestamp ON EnergyConsumptions (DeviceId, Timestamp) INCLUDE (DeltaA, DeltaB, DeltaC);");
    }
    catch (Exception ex)
    {
        logger.LogWarning(ex, "Migration: EnergyConsumptions unique index");
        try
        {
            db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('EnergyConsumptions') AND name = 'IX_EnergyConsumptions_DeviceId_Timestamp')
    CREATE NONCLUSTERED INDEX IX_EnergyConsumptions_DeviceId_Timestamp ON EnergyConsumptions (DeviceId, Timestamp) INCLUDE (DeltaA, DeltaB, DeltaC);");
        }
        catch { }
    }

    // Add IsBackfill column if missing
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('EnergyConsumptions') AND name = 'IsBackfill')
    ALTER TABLE EnergyConsumptions ADD IsBackfill bit NOT NULL DEFAULT 0;");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: IsBackfill column"); }

    // Add PersianTimestamp column to EnergyConsumptions if missing
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('EnergyConsumptions') AND name = 'PersianTimestamp')
    ALTER TABLE EnergyConsumptions ADD PersianTimestamp nvarchar(max) NOT NULL DEFAULT '';");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: EnergyConsumptions PersianTimestamp column"); }

    // Recovered-data episodes: one row per gap whose energy arrived late (outage / no
    // internet). Written by ingestion, read by the dashboard card. Kept in its own table
    // so the card is an O(1) lookup instead of a month-long snapshot scan.
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('EnergyBackfillEpisodes') AND type = 'U')
BEGIN
    CREATE TABLE EnergyBackfillEpisodes (
        Id int IDENTITY(1,1) NOT NULL PRIMARY KEY,
        DeviceId nvarchar(100) NOT NULL,
        FromUtc datetime2 NOT NULL,
        ToUtc datetime2 NOT NULL,
        KWhA decimal(18,4) NOT NULL DEFAULT 0,
        KWhB decimal(18,4) NOT NULL DEFAULT 0,
        KWhC decimal(18,4) NOT NULL DEFAULT 0,
        DetectedAtUtc datetime2 NOT NULL,
        Source nvarchar(16) NOT NULL DEFAULT 'cumulative'
    );
    CREATE UNIQUE INDEX IX_EnergyBackfillEpisodes_DeviceId_ToUtc
        ON EnergyBackfillEpisodes (DeviceId, ToUtc);
    CREATE INDEX IX_EnergyBackfillEpisodes_DetectedAtUtc
        ON EnergyBackfillEpisodes (DetectedAtUtc);
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: EnergyBackfillEpisodes table"); }

    // Create EnergyLimits table if missing
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('EnergyLimits') AND type = 'U')
BEGIN
    CREATE TABLE EnergyLimits (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        CenterId uniqueidentifier NOT NULL,
        LimitType nvarchar(50) NOT NULL,
        PeriodType nvarchar(50) NOT NULL,
        MaxValue float NOT NULL DEFAULT 0,
        AlertThresholdPercent float NOT NULL DEFAULT 80,
        IsActive bit NOT NULL DEFAULT 1
    );
    CREATE INDEX IX_EnergyLimits_CenterId ON EnergyLimits (CenterId);
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: EnergyLimits table"); }

    // Create EnergySnapshots table if missing
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('EnergySnapshots') AND type = 'U')
BEGIN
    CREATE TABLE EnergySnapshots (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        DeviceId nvarchar(450) NOT NULL,
        Timestamp datetime2 NOT NULL,
        VoltageA float NOT NULL DEFAULT 0,
        CurrentA float NOT NULL DEFAULT 0,
        PowerA float NOT NULL DEFAULT 0,
        PfA float NOT NULL DEFAULT 0,
        VoltageB float NOT NULL DEFAULT 0,
        CurrentB float NOT NULL DEFAULT 0,
        PowerB float NOT NULL DEFAULT 0,
        PfB float NOT NULL DEFAULT 0,
        VoltageC float NOT NULL DEFAULT 0,
        CurrentC float NOT NULL DEFAULT 0,
        PowerC float NOT NULL DEFAULT 0,
        PfC float NOT NULL DEFAULT 0,
        Frequency float NOT NULL DEFAULT 0,
        TotalPower float NOT NULL DEFAULT 0,
        TotalEnergyKWh float NOT NULL DEFAULT 0,
        OverVoltage bit NOT NULL DEFAULT 0,
        OverCurrent bit NOT NULL DEFAULT 0,
        PhaseImbalance bit NOT NULL DEFAULT 0
    );
    CREATE UNIQUE INDEX IX_EnergySnapshots_DeviceId_Timestamp ON EnergySnapshots (DeviceId, Timestamp);
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: EnergySnapshots table"); }

    // Ingestion reads "latest snapshot for this device" on every payload and the
    // reconciliation/reporting paths range-scan by device+time. Keep a non-unique index
    // for existing databases too (legacy duplicates would block a unique index).
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('EnergySnapshots') AND name = 'IX_EnergySnapshots_DeviceId_Timestamp')
    CREATE NONCLUSTERED INDEX IX_EnergySnapshots_DeviceId_Timestamp ON EnergySnapshots (DeviceId, [Timestamp])
    INCLUDE (EnergyA, EnergyB, EnergyC);");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: EnergySnapshots index"); }

    // Remove old Tehran center, keep only Ramhormoz
    try
    {
        db.Database.ExecuteSqlRaw(@"
DELETE FROM AlarmLogs WHERE CenterId = '00000000-0000-0000-0000-000000000001';
DELETE FROM Users WHERE CenterId = '00000000-0000-0000-0000-000000000001';
DELETE FROM Centers WHERE Id = '00000000-0000-0000-0000-000000000001';
UPDATE Centers SET Code = 'AYSAD-001'
WHERE Id = '215f4a2a-5ef2-4ef8-97e9-f717adc7f845';");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: Cleanup old center"); }

    // Add ImageFileName column to Centers if missing
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Centers') AND name = 'ImageFileName')
    ALTER TABLE Centers ADD ImageFileName nvarchar(max) NULL;");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: ImageFileName column"); }

    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Centers') AND name = 'TariffId')
    ALTER TABLE Centers ADD TariffId uniqueidentifier NULL;");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: TariffId column"); }

    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Centers') AND name = 'CreatedAt')
    ALTER TABLE Centers ADD CreatedAt datetime2 NOT NULL DEFAULT GETUTCDATE();");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: Centers CreatedAt column"); }

    // Add ResolvedAt + DeviceId columns + DeviceId index to AlarmLogs if missing
    try { db.Database.ExecuteSqlRaw("IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('AlarmLogs') AND name = 'ResolvedAt') ALTER TABLE AlarmLogs ADD ResolvedAt datetime2 NULL"); } catch (Exception ex) { logger.LogWarning(ex, "Migration: ResolvedAt"); }
    try { db.Database.ExecuteSqlRaw("IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('AlarmLogs') AND name = 'DeviceId') ALTER TABLE AlarmLogs ADD DeviceId nvarchar(450) NULL"); logger.LogInformation("Migration: DeviceId column OK"); } catch (Exception ex) { logger.LogWarning(ex, "Migration: DeviceId column"); }
    try { db.Database.ExecuteSqlRaw("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('AlarmLogs') AND name = 'IX_AlarmLogs_DeviceId') CREATE INDEX IX_AlarmLogs_DeviceId ON AlarmLogs (DeviceId) WHERE DeviceId IS NOT NULL"); } catch (Exception ex) { logger.LogWarning(ex, "Migration: DeviceId index"); }

    // Hardware tag reported by the device ("d1mini32" for the Wemos D1 mini build). The
    // firmware page uses it to choose the right OTA channel per device; classic firmware that
    // predates the field sends nothing, which correctly means "classic board".
    try { db.Database.ExecuteSqlRaw("IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'HardwareTag') ALTER TABLE Devices ADD HardwareTag nvarchar(32) NULL"); } catch (Exception ex) { logger.LogWarning(ex, "Migration: Devices HardwareTag column"); }

    // Two background sweeps read only *open* alarms every 15-60 s:
    //   * AlarmCleanupService   -> WHERE IsResolved = 0 AND OccurredAt < ...
    //   * DeviceSilenceMonitor  -> WHERE IsResolved = 0 AND Title = 'قطع ارسال داده'
    // AlarmLogs grows for the life of the deployment, so a scan of the whole table every few
    // seconds becomes the most expensive query in the process. A filtered index holds only the
    // open rows (usually a few dozen), which keeps both sweeps flat regardless of history size.
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('AlarmLogs') AND name = 'IX_AlarmLogs_Open')
    CREATE NONCLUSTERED INDEX IX_AlarmLogs_Open ON AlarmLogs (OccurredAt)
    INCLUDE (CenterId, DeviceId, Title)
    WHERE IsResolved = 0;");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: AlarmLogs open index"); }

    // Create NewsArticles table if missing
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('NewsArticles') AND type = 'U')
BEGIN
    CREATE TABLE NewsArticles (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        Title nvarchar(max) NOT NULL DEFAULT N'',
        Summary nvarchar(max) NOT NULL DEFAULT N'',
        FullText nvarchar(max) NULL,
        ImageFileName nvarchar(max) NULL,
        IsActive bit NOT NULL DEFAULT 1,
        SortOrder int NOT NULL DEFAULT 0,
        CreatedAt datetime2 NOT NULL DEFAULT GETUTCDATE(),
        UpdatedAt datetime2 NULL
    );
    CREATE INDEX IX_NewsArticles_SortOrder ON NewsArticles (SortOrder);
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: NewsArticles table"); }

    // Create SliderImages table if missing
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('SliderImages') AND type = 'U')
BEGIN
    CREATE TABLE SliderImages (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        Title nvarchar(max) NULL,
        ImageUrl nvarchar(max) NULL,
        SortOrder int NOT NULL DEFAULT 0,
        IsActive bit NOT NULL DEFAULT 1,
        CreatedAt datetime2 NOT NULL DEFAULT GETUTCDATE()
    );
    CREATE INDEX IX_SliderImages_SortOrder ON SliderImages (SortOrder);
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: SliderImages table"); }

    // Create Tariffs table if missing
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('Tariffs') AND type = 'U')
BEGIN
    CREATE TABLE Tariffs (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        Name nvarchar(max) NOT NULL DEFAULT N'',
        Description nvarchar(max) NULL,
        IsActive bit NOT NULL DEFAULT 1,
        CreatedAt datetime2 NOT NULL DEFAULT GETUTCDATE(),

        SummerOffPeakStart nvarchar(5) NOT NULL DEFAULT '23:00',
        SummerOffPeakEnd nvarchar(5) NOT NULL DEFAULT '06:00',
        SummerMidPeakStart nvarchar(5) NOT NULL DEFAULT '06:00',
        SummerMidPeakEnd nvarchar(5) NOT NULL DEFAULT '12:00',
        SummerPeakStart nvarchar(5) NOT NULL DEFAULT '12:00',
        SummerPeakEnd nvarchar(5) NOT NULL DEFAULT '23:00',

        WinterOffPeakStart nvarchar(5) NOT NULL DEFAULT '23:00',
        WinterOffPeakEnd nvarchar(5) NOT NULL DEFAULT '06:00',
        WinterMidPeakStart nvarchar(5) NOT NULL DEFAULT '06:00',
        WinterMidPeakEnd nvarchar(5) NOT NULL DEFAULT '17:00',
        WinterPeakStart nvarchar(5) NOT NULL DEFAULT '17:00',
        WinterPeakEnd nvarchar(5) NOT NULL DEFAULT '23:00',

        OffPeakRate decimal(18,4) NOT NULL DEFAULT 0,
        MidPeakRate decimal(18,4) NOT NULL DEFAULT 0,
        PeakRate decimal(18,4) NOT NULL DEFAULT 0,

            EffectiveFrom nvarchar(10) NULL,
            EffectiveTo nvarchar(10) NULL,
            MonthlyFixedFee decimal(18,2) NOT NULL DEFAULT 121279,
        ReactivePenaltyThreshold decimal(5,3) NOT NULL DEFAULT 0.9,
        ReactiveBonusThreshold decimal(5,3) NOT NULL DEFAULT 0.95,
        ReactivePenaltyMultiplier decimal(5,2) NOT NULL DEFAULT 3
    );
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: Tariffs table"); }

    // Add EffectiveFrom/EffectiveTo to existing Tariffs table
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Tariffs') AND name = 'EffectiveFrom')
BEGIN
    ALTER TABLE Tariffs ADD EffectiveFrom nvarchar(10) NULL;
    ALTER TABLE Tariffs ADD EffectiveTo nvarchar(10) NULL;
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: EffectiveFrom/To columns"); }

    // Create TariffRates table if missing
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('TariffRates') AND type = 'U')
BEGIN
    CREATE TABLE TariffRates (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        TariffId uniqueidentifier NOT NULL,
        Phase nvarchar(5) NOT NULL DEFAULT N'',
        PeriodType nvarchar(20) NOT NULL DEFAULT N'',
        RatePerKWh decimal(18,4) NOT NULL DEFAULT 0
    );
    CREATE INDEX IX_TariffRates_TariffId ON TariffRates (TariffId);
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: TariffRates table"); }

    // Create Invoices table if missing
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('Invoices') AND type = 'U')
BEGIN
    CREATE TABLE Invoices (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        CenterId uniqueidentifier NOT NULL,
        TariffId uniqueidentifier NOT NULL,
        FromDate nvarchar(10) NOT NULL DEFAULT N'',
        ToDate nvarchar(10) NOT NULL DEFAULT N'',
        Days int NOT NULL DEFAULT 0,
        Months int NOT NULL DEFAULT 0,
        TotalKWh decimal(14,4) NOT NULL DEFAULT 0,
        EnergyCost decimal(18,2) NOT NULL DEFAULT 0,
        MonthlyFixedFeeTotal decimal(18,2) NOT NULL DEFAULT 0,
        ReactivePenalty decimal(18,2) NOT NULL DEFAULT 0,
        SubTotal decimal(18,2) NOT NULL DEFAULT 0,
        TaxAmount decimal(18,2) NOT NULL DEFAULT 0,
        GrandTotal decimal(18,2) NOT NULL DEFAULT 0,
        Status nvarchar(20) NOT NULL DEFAULT N'Draft',
        Notes nvarchar(max) NULL,
        CreatedAt datetime2 NOT NULL DEFAULT GETUTCDATE()
    );
    CREATE INDEX IX_Invoices_CenterId ON Invoices (CenterId);
    CREATE INDEX IX_Invoices_TariffId ON Invoices (TariffId);
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: Invoices table"); }

    // Create InvoiceDetails table if missing
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('InvoiceDetails') AND type = 'U')
BEGIN
    CREATE TABLE InvoiceDetails (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        InvoiceId uniqueidentifier NOT NULL,
        Phase nvarchar(5) NOT NULL DEFAULT N'',
        PeriodType nvarchar(20) NOT NULL DEFAULT N'',
        KWh decimal(14,4) NOT NULL DEFAULT 0,
        RatePerKWh decimal(18,4) NOT NULL DEFAULT 0,
        Amount decimal(18,2) NOT NULL DEFAULT 0,
        Penalty decimal(18,2) NULL
    );
    CREATE INDEX IX_InvoiceDetails_InvoiceId ON InvoiceDetails (InvoiceId);
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: InvoiceDetails table"); }

    // Create PhaseReadings table (new — per-phase PZEM data)
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('PhaseReadings') AND type = 'U')
BEGIN
    CREATE TABLE PhaseReadings (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        SnapshotId uniqueidentifier NOT NULL,
        Phase nvarchar(5) NOT NULL DEFAULT N'',
        EnergyKWh decimal(14,4) NOT NULL DEFAULT 0,
        Power decimal(14,2) NOT NULL DEFAULT 0,
        Voltage decimal(8,2) NOT NULL DEFAULT 0,
        [Current] decimal(10,3) NOT NULL DEFAULT 0,
        Pf decimal(5,4) NOT NULL DEFAULT 0
    );
    CREATE INDEX IX_PhaseReadings_SnapshotId ON PhaseReadings (SnapshotId);
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: PhaseReadings table"); }

    // Create TariffSnapshots table (new — rate versioning at invoice time)
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('TariffSnapshots') AND type = 'U')
BEGIN
    CREATE TABLE TariffSnapshots (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        InvoiceId uniqueidentifier NOT NULL,
        TariffId uniqueidentifier NOT NULL,
        Phase nvarchar(5) NOT NULL DEFAULT N'',
        PeriodType nvarchar(20) NOT NULL DEFAULT N'',
        RatePerKWh decimal(18,4) NOT NULL DEFAULT 0
    );
    CREATE INDEX IX_TariffSnapshots_InvoiceId ON TariffSnapshots (InvoiceId);
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: TariffSnapshots table"); }

    // Create CalibrationLogs table (new — audit trail for calibration changes)
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('CalibrationLogs') AND type = 'U')
BEGIN
    CREATE TABLE CalibrationLogs (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        DeviceId nvarchar(450) NOT NULL,
        Action nvarchar(100) NOT NULL DEFAULT N'',
        OldValueType nvarchar(100) NOT NULL DEFAULT N'',
        OldValue nvarchar(max) NULL,
        NewValue nvarchar(max) NULL,
        PerformedBy nvarchar(200) NOT NULL DEFAULT N'',
        PerformedAt datetime2 NOT NULL DEFAULT GETUTCDATE(),
        Remarks nvarchar(max) NULL
    );
    CREATE INDEX IX_CalibrationLogs_DeviceId ON CalibrationLogs (DeviceId);
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: CalibrationLogs table"); }

    // Drop removed Center columns (DeviceId + data fields migrated to Devices/Snapshots)
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Centers_DeviceId')
    DROP INDEX IX_Centers_DeviceId ON Centers;
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Centers') AND name = 'DeviceId')
    ALTER TABLE Centers DROP COLUMN DeviceId;
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Centers') AND name = 'LastTotalPower')
    ALTER TABLE Centers DROP COLUMN LastTotalPower;
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Centers') AND name = 'LastTotalEnergyKWh')
    ALTER TABLE Centers DROP COLUMN LastTotalEnergyKWh;
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Centers') AND name = 'LastVoltage')
    ALTER TABLE Centers DROP COLUMN LastVoltage;
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Centers') AND name = 'LastCurrent')
    ALTER TABLE Centers DROP COLUMN LastCurrent;
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Centers') AND name = 'LastFrequency')
    ALTER TABLE Centers DROP COLUMN LastFrequency;
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Centers') AND name = 'LastDataTimestamp')
    ALTER TABLE Centers DROP COLUMN LastDataTimestamp;");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: Drop old Center columns"); }

    // Create Regions table
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('Regions') AND type = 'U')
BEGIN
    CREATE TABLE Regions (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        Name nvarchar(200) NOT NULL DEFAULT N'',
        Code nvarchar(20) NOT NULL DEFAULT N'',
        IsActive bit NOT NULL DEFAULT 1,
        CreatedAt datetime2 NOT NULL DEFAULT GETUTCDATE()
    );
    CREATE UNIQUE INDEX IX_Regions_Code ON Regions (Code) WHERE Code != N'';
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: Regions table"); }

    // Create Provinces table
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('Provinces') AND type = 'U')
BEGIN
    CREATE TABLE Provinces (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        Name nvarchar(200) NOT NULL DEFAULT N'',
        Code nvarchar(20) NOT NULL DEFAULT N'',
        RegionId uniqueidentifier NOT NULL,
        IsActive bit NOT NULL DEFAULT 1,
        CreatedAt datetime2 NOT NULL DEFAULT GETUTCDATE()
    );
    CREATE UNIQUE INDEX IX_Provinces_Code ON Provinces (Code) WHERE Code != N'';
    CREATE INDEX IX_Provinces_RegionId ON Provinces (RegionId);
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: Provinces table"); }

    // Create Cities table
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('Cities') AND type = 'U')
BEGIN
    CREATE TABLE Cities (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        Name nvarchar(200) NOT NULL DEFAULT N'',
        Code nvarchar(20) NOT NULL DEFAULT N'',
        ProvinceId uniqueidentifier NOT NULL,
        IsActive bit NOT NULL DEFAULT 1,
        CreatedAt datetime2 NOT NULL DEFAULT GETUTCDATE()
    );
    CREATE UNIQUE INDEX IX_Cities_Code ON Cities (Code) WHERE Code != N'';
    CREATE INDEX IX_Cities_ProvinceId ON Cities (ProvinceId);
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: Cities table"); }

    // Create DeviceGroups table + add columns to Centers/Devices/Users
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('DeviceGroups') AND type = 'U')
BEGIN
    CREATE TABLE DeviceGroups (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        Name nvarchar(200) NOT NULL DEFAULT N'',
        CenterId uniqueidentifier NOT NULL,
        IsActive bit NOT NULL DEFAULT 1,
        CreatedAt datetime2 NOT NULL DEFAULT GETUTCDATE()
    );
    CREATE INDEX IX_DeviceGroups_CenterId ON DeviceGroups (CenterId);
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: DeviceGroups table"); }

    // Add CityId to Centers, RegionId to Users, ApiKeyHash + DeviceGroupId to Devices
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Centers') AND name = 'CityId')
    ALTER TABLE Centers ADD CityId uniqueidentifier NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Users') AND name = 'RegionId')
    ALTER TABLE Users ADD RegionId uniqueidentifier NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'ApiKeyHash')
    ALTER TABLE Devices ADD ApiKeyHash nvarchar(500) NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'DeviceGroupId')
    ALTER TABLE Devices ADD DeviceGroupId uniqueidentifier NULL;");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: CityId/RegionId/ApiKey columns"); }

    // Calibration gate + per-device calibration audit trail.
    // A device starts uncalibrated, so it cannot silently produce billable data after a
    // fresh install or a reset.
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'IsCalibrated')
    ALTER TABLE Devices ADD IsCalibrated bit NOT NULL DEFAULT 0;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'CalibratedAt')
    ALTER TABLE Devices ADD CalibratedAt datetime2 NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'CalibrationValidUntil')
    ALTER TABLE Devices ADD CalibrationValidUntil datetime2 NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'ApiKeyIssuedAt')
    ALTER TABLE Devices ADD ApiKeyIssuedAt datetime2 NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'CalibrationNote')
    ALTER TABLE Devices ADD CalibrationNote nvarchar(1000) NULL;
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('DeviceCalibrationAudits') AND type = 'U')
BEGIN
    CREATE TABLE DeviceCalibrationAudits (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        DeviceId nvarchar(100) NOT NULL,
        Action nvarchar(30) NOT NULL,
        Note nvarchar(1000) NULL,
        PerformedBy nvarchar(200) NOT NULL DEFAULT N'',
        PerformedAt datetime2 NOT NULL DEFAULT GETUTCDATE()
    );
    CREATE INDEX IX_DeviceCalibrationAudits_DeviceId ON DeviceCalibrationAudits (DeviceId, PerformedAt);
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: calibration columns/audit table"); }

    // Zero-touch key enrolment: the key is issued automatically but stays pending until a
    // SuperAdmin approves it. ApiKeyApprovedAt is the single "is this meter trusted" bit.
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'ApiKeyApprovedAt')
    ALTER TABLE Devices ADD ApiKeyApprovedAt datetime2 NULL;
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('DeviceEnrollmentRequests') AND type = 'U')
BEGIN
    CREATE TABLE DeviceEnrollmentRequests (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        DeviceId nvarchar(450) NOT NULL,
        MacAddress nvarchar(64) NULL,
        ExpectedMac nvarchar(64) NULL,
        LastMacSeen nvarchar(64) NULL,
        MacMismatch bit NOT NULL DEFAULT 0,
        RequestedIp nvarchar(64) NULL,
        LastIp nvarchar(64) NULL,
        RequestedAt datetime2 NOT NULL DEFAULT GETUTCDATE(),
        LastSeenAt datetime2 NOT NULL DEFAULT GETUTCDATE(),
        PublishCount int NOT NULL DEFAULT 0,
        VoltageA float NULL,
        CurrentA float NULL,
        PowerA float NULL,
        VoltageB float NULL,
        CurrentB float NULL,
        PowerB float NULL,
        VoltageC float NULL,
        CurrentC float NULL,
        PowerC float NULL,
        Frequency float NULL,
        Temperature float NULL,
        TotalPower float NULL,
        Status nvarchar(20) NOT NULL DEFAULT N'Pending',
        ReviewedAt datetime2 NULL,
        ReviewedBy nvarchar(200) NULL,
        ReviewNote nvarchar(500) NULL
    );
    CREATE UNIQUE INDEX IX_DeviceEnrollmentRequests_DeviceId ON DeviceEnrollmentRequests (DeviceId);
    CREATE INDEX IX_DeviceEnrollmentRequests_Status ON DeviceEnrollmentRequests (Status, RequestedAt);
END
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'ApiKeyRefreshAt')
    ALTER TABLE Devices ADD ApiKeyRefreshAt datetime2 NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'ApiKeyDeliveredAt')
    ALTER TABLE Devices ADD ApiKeyDeliveredAt datetime2 NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'ApiKeyConfirmedAt')
    ALTER TABLE Devices ADD ApiKeyConfirmedAt datetime2 NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Devices') AND name = 'ApiKeyLastError')
    ALTER TABLE Devices ADD ApiKeyLastError nvarchar(80) NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('DeviceEnrollmentRequests') AND name = 'Reason')
    ALTER TABLE DeviceEnrollmentRequests ADD Reason nvarchar(40) NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('DeviceEnrollmentRequests') AND name = 'LastAuthError')
    ALTER TABLE DeviceEnrollmentRequests ADD LastAuthError nvarchar(80) NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('DeviceEnrollmentRequests') AND name = 'KeyIssuedAt')
    ALTER TABLE DeviceEnrollmentRequests ADD KeyIssuedAt datetime2 NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('DeviceEnrollmentRequests') AND name = 'KeyDeliveredAt')
    ALTER TABLE DeviceEnrollmentRequests ADD KeyDeliveredAt datetime2 NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('DeviceEnrollmentRequests') AND name = 'KeyConfirmedAt')
    ALTER TABLE DeviceEnrollmentRequests ADD KeyConfirmedAt datetime2 NULL;");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: enrolment approval columns/table"); }

    // ---------------------------------------------------------------------
    //  Roles & permissions (dynamic RBAC).
    //  Roles are rows, not enum members: a SuperAdmin can add a role and tick
    //  its permissions from /roles without a redeploy. The six built-in rows are
    //  seeded once, and only when they have no permissions yet, so an edit made
    //  in the UI is never overwritten on the next restart.
    // ---------------------------------------------------------------------
    try
    {
        newDb.Database.ExecuteSqlRaw(@"
IF OBJECT_ID('Roles', 'U') IS NULL
BEGIN
    CREATE TABLE Roles (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        Code nvarchar(64) NOT NULL,
        Name nvarchar(100) NOT NULL,
        Description nvarchar(300) NULL,
        Rank int NOT NULL DEFAULT 0,
        IsSystem bit NOT NULL DEFAULT 0,
        IsCenterScoped bit NOT NULL DEFAULT 1,
        CreatedAt datetime2 NOT NULL DEFAULT GETUTCDATE(),
        UpdatedAt datetime2 NULL
    );
    CREATE UNIQUE INDEX IX_Roles_Code ON Roles (Code);
END
IF OBJECT_ID('RolePermissions', 'U') IS NULL
BEGIN
    CREATE TABLE RolePermissions (
        RoleId uniqueidentifier NOT NULL,
        Permission nvarchar(80) NOT NULL,
        CONSTRAINT PK_RolePermissions PRIMARY KEY (RoleId, Permission),
        CONSTRAINT FK_RolePermissions_Roles FOREIGN KEY (RoleId) REFERENCES Roles(Id) ON DELETE CASCADE
    );
END
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Users') AND name = 'RoleCode')
    ALTER TABLE Users ADD RoleCode nvarchar(64) NULL;");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: roles/permissions tables"); }

    try
    {
        var seededRoles = newDb.Roles.Include(r => r.Permissions).ToList();
        foreach (var def in EnergyMonitor.Domain.Security.PermissionCatalog.DefaultRoles)
        {
            var role = seededRoles.FirstOrDefault(r => r.Code == def.Code);
            if (role is null)
            {
                role = new EnergyMonitor.Domain.Entities.Role
                {
                    Code = def.Code,
                    Name = def.Name,
                    Description = def.Description,
                    Rank = def.Rank,
                    IsSystem = true,
                    IsCenterScoped = def.IsCenterScoped
                };
                newDb.Roles.Add(role);
                seededRoles.Add(role);
            }

            // Never touch a role that already has permissions: the UI is the owner.
            if (role.Permissions.Count == 0)
            {
                foreach (var code in def.Permissions.Distinct(StringComparer.Ordinal))
                    role.Permissions.Add(new EnergyMonitor.Domain.Entities.RolePermission
                    {
                        RoleId = role.Id,
                        Permission = code
                    });
            }
        }
        newDb.SaveChanges();

        // Bring legacy rows onto the new field. Only enum-named values are copied so the
        // foreign key can never be violated by an unknown historical string.
        var roleCodes = newDb.Roles.Select(r => r.Code).ToList();
        var pending = newDb.Users.Where(u => u.RoleCode == null || u.RoleCode == "").ToList();
        var changed = 0;
        foreach (var u in pending)
        {
            var legacy = u.Role.ToString();
            if (roleCodes.Contains(legacy))
            {
                u.RoleCode = legacy;
                changed++;
            }
        }
        if (changed > 0) newDb.SaveChanges();

        try
        {
            newDb.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_Users_Roles_RoleCode')
BEGIN
    ALTER TABLE Users ADD CONSTRAINT FK_Users_Roles_RoleCode
        FOREIGN KEY (RoleCode) REFERENCES Roles(Code);
END");
        }
        catch (Exception ex) { logger.LogWarning(ex, "Migration: Users.RoleCode FK"); }

        logger.LogInformation("Roles: {Count} role(s) available, {Users} user(s) linked to a role",
            seededRoles.Count, newDb.Users.Count(u => u.RoleCode != null && u.RoleCode != ""));
    }
    catch (Exception ex) { logger.LogWarning(ex, "Seed: roles/permissions"); }


    // Create TieredRates table + add Demand columns to Tariffs
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('TieredRates') AND type = 'U')
BEGIN
    CREATE TABLE TieredRates (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        TariffId uniqueidentifier NOT NULL,
        PeriodType nvarchar(20) NOT NULL DEFAULT N'',
        TierFrom decimal(18,2) NOT NULL DEFAULT 0,
        TierTo decimal(18,2) NULL,
        RatePerKWh decimal(18,4) NOT NULL DEFAULT 0,
        SortOrder int NOT NULL DEFAULT 0
    );
    CREATE INDEX IX_TieredRates_TariffId ON TieredRates (TariffId);
END
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Tariffs') AND name = 'DemandRate')
BEGIN
    ALTER TABLE Tariffs ADD DemandRate decimal(18,2) NOT NULL DEFAULT 0;
    ALTER TABLE Tariffs ADD DemandChargeEnabled bit NOT NULL DEFAULT 0;
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: TieredRates table + Demand columns"); }

    // Ensure Users table has columns needed by new DbContext
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Users') AND name = 'IsActive')
    ALTER TABLE Users ADD IsActive bit NOT NULL DEFAULT 1;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Users') AND name = 'LastLoginAt')
    ALTER TABLE Users ADD LastLoginAt datetime2 NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Users') AND name = 'CreatedAt')
    ALTER TABLE Users ADD CreatedAt datetime2 NOT NULL DEFAULT GETUTCDATE();");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: Users columns"); }

    // Create ConsumerTypes table + seed default types.
    //
    // The seed INSERT must NOT live inside the CREATE TABLE guard: on this database the
    // table had already been created by EnsureCreated(), so the guard was false forever and
    // the table stayed empty (Automatic mode then silently did nothing). The table creation
    // and the row seeding are therefore two independent, idempotent blocks.
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('ConsumerTypes') AND type = 'U')
BEGIN
    CREATE TABLE ConsumerTypes (
        Code nvarchar(20) NOT NULL PRIMARY KEY,
        Name nvarchar(200) NOT NULL DEFAULT N'',
        Description nvarchar(max) NULL,
        Category nvarchar(20) NOT NULL DEFAULT N'Industrial',
        BillingModel nvarchar(20) NOT NULL DEFAULT N'TOU',
        HasTOU bit NOT NULL DEFAULT 1,
        HasTieredRates bit NOT NULL DEFAULT 0,
        SortOrder int NOT NULL DEFAULT 0,
        IsActive bit NOT NULL DEFAULT 1,
        CreatedAt datetime2 NOT NULL DEFAULT GETUTCDATE()
    );
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: ConsumerTypes table"); }

    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM ConsumerTypes WHERE Code = '1')
    INSERT INTO ConsumerTypes (Code, Name, Category, BillingModel, HasTOU, HasTieredRates, SortOrder) VALUES ('1', N'خانگی', 'Residential', 'Tiered', 0, 1, 1);
IF NOT EXISTS (SELECT 1 FROM ConsumerTypes WHERE Code = '2')
    INSERT INTO ConsumerTypes (Code, Name, Category, BillingModel, HasTOU, HasTieredRates, SortOrder) VALUES ('2', N'تجاری', 'Commercial', 'TOU', 1, 0, 2);
IF NOT EXISTS (SELECT 1 FROM ConsumerTypes WHERE Code = '4-ALEF')
    INSERT INTO ConsumerTypes (Code, Name, Category, BillingModel, HasTOU, HasTieredRates, SortOrder) VALUES ('4-ALEF', N'صنعتی ۴-الف (قدرت زیر ۱MW)', 'Industrial', 'TOU', 1, 0, 3);
IF NOT EXISTS (SELECT 1 FROM ConsumerTypes WHERE Code = '4-BE')
    INSERT INTO ConsumerTypes (Code, Name, Category, BillingModel, HasTOU, HasTieredRates, SortOrder) VALUES ('4-BE', N'صنعتی ۴-ب', 'Industrial', 'TOU', 1, 0, 4);
IF NOT EXISTS (SELECT 1 FROM ConsumerTypes WHERE Code = '4-JIM')
    INSERT INTO ConsumerTypes (Code, Name, Category, BillingModel, HasTOU, HasTieredRates, SortOrder) VALUES ('4-JIM', N'صنعتی ۴-ج', 'Industrial', 'TOU', 1, 0, 5);
IF NOT EXISTS (SELECT 1 FROM ConsumerTypes WHERE Code = '4-DAL')
    INSERT INTO ConsumerTypes (Code, Name, Category, BillingModel, HasTOU, HasTieredRates, SortOrder) VALUES ('4-DAL', N'صنعتی ۴-د (فولاد/مس/پتروشیمی)', 'Industrial', 'TOU', 1, 0, 6);
IF NOT EXISTS (SELECT 1 FROM ConsumerTypes WHERE Code = '4-HE')
    INSERT INTO ConsumerTypes (Code, Name, Category, BillingModel, HasTOU, HasTieredRates, SortOrder) VALUES ('4-HE', N'صنعتی ۴-ه', 'Industrial', 'TOU', 1, 0, 7);
IF NOT EXISTS (SELECT 1 FROM ConsumerTypes WHERE Code = '3')
    INSERT INTO ConsumerTypes (Code, Name, Category, BillingModel, HasTOU, HasTieredRates, SortOrder) VALUES ('3', N'کشاورزی', 'Agricultural', 'TOU', 1, 0, 8);
IF NOT EXISTS (SELECT 1 FROM ConsumerTypes WHERE Code = 'OTHER')
    INSERT INTO ConsumerTypes (Code, Name, Category, BillingModel, HasTOU, HasTieredRates, SortOrder) VALUES ('OTHER', N'سایر', 'Other', 'Flat', 0, 0, 9);");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Seed: ConsumerTypes rows"); }

    // Create YearlyBaseRates table + seed 1405. Same split as above: the INSERT is not
    // allowed to depend on whether the table was created in this run.
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('YearlyBaseRates') AND type = 'U')
BEGIN
    CREATE TABLE YearlyBaseRates (
        [Year] int NOT NULL PRIMARY KEY,
        BaseRatePerKwh decimal(14,2) NOT NULL DEFAULT 0,
        Currency nvarchar(10) NOT NULL DEFAULT N'Rial',
        SourceDocument nvarchar(500) NULL,
        Description nvarchar(max) NULL,
        IsActive bit NOT NULL DEFAULT 1,
        CreatedAt datetime2 NOT NULL DEFAULT GETUTCDATE()
    );
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: YearlyBaseRates table"); }

    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM YearlyBaseRates WHERE [Year] = 1405)
    INSERT INTO YearlyBaseRates ([Year], BaseRatePerKwh, SourceDocument, Description) VALUES
        (1405, 14420, N'ابلاغیه ۱۴۰۵ (هزینه تأمین برق خانگی ۱۳۲۵۶ / ECA ۱۴۴۲۰ ریال)', N'نرخ تبدیل انرژی (ECA) و هزینه تأمین برق سال ۱۴۰۵');");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Seed: YearlyBaseRates 1405"); }

    // Create ConsumerTypeYearlyConfigs table + seed 1405 configs
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('ConsumerTypeYearlyConfigs') AND type = 'U')
BEGIN
    CREATE TABLE ConsumerTypeYearlyConfigs (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        ConsumerTypeCode nvarchar(20) NOT NULL,
        [Year] int NOT NULL,
        EcaCoefficient decimal(10,4) NOT NULL DEFAULT 1.0,
        MinPowerMW decimal(18,2) NULL,
        MaxPowerMW decimal(18,2) NULL,
        TouOffPeakMultiplier decimal(5,3) NOT NULL DEFAULT 0.5,
        TouMidPeakMultiplier decimal(5,3) NOT NULL DEFAULT 1.0,
        TouPeakMultiplier decimal(5,3) NOT NULL DEFAULT 2.0,
        SummerOffPeakStart nvarchar(5) NOT NULL DEFAULT '23:00',
        SummerOffPeakEnd nvarchar(5) NOT NULL DEFAULT '06:00',
        SummerMidPeakStart nvarchar(5) NOT NULL DEFAULT '06:00',
        SummerMidPeakEnd nvarchar(5) NOT NULL DEFAULT '12:00',
        SummerPeakStart nvarchar(5) NOT NULL DEFAULT '12:00',
        SummerPeakEnd nvarchar(5) NOT NULL DEFAULT '23:00',
        WinterOffPeakStart nvarchar(5) NOT NULL DEFAULT '23:00',
        WinterOffPeakEnd nvarchar(5) NOT NULL DEFAULT '06:00',
        WinterMidPeakStart nvarchar(5) NOT NULL DEFAULT '06:00',
        WinterMidPeakEnd nvarchar(5) NOT NULL DEFAULT '17:00',
        WinterPeakStart nvarchar(5) NOT NULL DEFAULT '17:00',
        WinterPeakEnd nvarchar(5) NOT NULL DEFAULT '23:00',
        MonthlyFixedFee decimal(14,2) NOT NULL DEFAULT 121279,
        ReactivePenaltyThreshold decimal(5,3) NOT NULL DEFAULT 0.91,
        ReactiveBonusThreshold decimal(5,3) NOT NULL DEFAULT 0.95,
        ReactivePenaltyMultiplier decimal(5,2) NOT NULL DEFAULT 3,
        DemandChargeEnabled bit NOT NULL DEFAULT 0,
        DemandRate decimal(14,2) NOT NULL DEFAULT 0,
        Article16Enabled bit NOT NULL DEFAULT 0,
        Article16Percent decimal(5,2) NOT NULL DEFAULT 4,
        Article16GreenEnergyRate decimal(14,2) NOT NULL DEFAULT 63850,
        PeakPenaltyCoefficient decimal(10,4) NOT NULL DEFAULT 0.44,
        PeakPenaltyNormalCoefficient decimal(10,4) NOT NULL DEFAULT 0.146,
        OffPeakDiscountCoefficient decimal(10,4) NOT NULL DEFAULT 0.073,
        OffPeakDiscountTwoRateCoefficient decimal(10,4) NOT NULL DEFAULT 0.0292,
        OverloadViolationMultiplier decimal(5,2) NOT NULL DEFAULT 1.3,
        TaxPercent decimal(5,2) NOT NULL DEFAULT 9,
        TollPercent decimal(5,2) NOT NULL DEFAULT 10,
        VoltageDiscountJson nvarchar(max) NULL
    );
    CREATE INDEX IX_ConsumerTypeYearlyConfigs_Type_Year ON ConsumerTypeYearlyConfigs (ConsumerTypeCode, [Year]);
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: ConsumerTypeYearlyConfigs table"); }

    // Seed 1405 configs for default types.
    //
    // Each row is guarded on its own (Code, Year). The previous version guarded on a single
    // code and then inserted all rows, so on a database that already had the residential
    // row it either skipped everything or (if the guard code was the missing one) created a
    // duplicate residential row. Per-row guards are the only safe form on a live database.
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM ConsumerTypeYearlyConfigs WHERE ConsumerTypeCode = '4-ALEF' AND [Year] = 1405)
    INSERT INTO ConsumerTypeYearlyConfigs (Id, ConsumerTypeCode, [Year], EcaCoefficient, MonthlyFixedFee, Article16Enabled, Article16Percent) VALUES (NEWID(), '4-ALEF', 1405, 0.25, 121279, 0, 0);
IF NOT EXISTS (SELECT 1 FROM ConsumerTypeYearlyConfigs WHERE ConsumerTypeCode = '4-DAL' AND [Year] = 1405)
    INSERT INTO ConsumerTypeYearlyConfigs (Id, ConsumerTypeCode, [Year], EcaCoefficient, MonthlyFixedFee, Article16Enabled, Article16Percent) VALUES (NEWID(), '4-DAL', 1405, 1.62, 121279, 1, 4);
IF NOT EXISTS (SELECT 1 FROM ConsumerTypeYearlyConfigs WHERE ConsumerTypeCode = '4-BE' AND [Year] = 1405)
    INSERT INTO ConsumerTypeYearlyConfigs (Id, ConsumerTypeCode, [Year], EcaCoefficient, MonthlyFixedFee, Article16Enabled, Article16Percent) VALUES (NEWID(), '4-BE', 1405, 0.58, 121279, 0, 0);
IF NOT EXISTS (SELECT 1 FROM ConsumerTypeYearlyConfigs WHERE ConsumerTypeCode = '4-JIM' AND [Year] = 1405)
    INSERT INTO ConsumerTypeYearlyConfigs (Id, ConsumerTypeCode, [Year], EcaCoefficient, MonthlyFixedFee, Article16Enabled, Article16Percent) VALUES (NEWID(), '4-JIM', 1405, 0.70, 121279, 0, 0);
IF NOT EXISTS (SELECT 1 FROM ConsumerTypeYearlyConfigs WHERE ConsumerTypeCode = '4-HE' AND [Year] = 1405)
    INSERT INTO ConsumerTypeYearlyConfigs (Id, ConsumerTypeCode, [Year], EcaCoefficient, MonthlyFixedFee, Article16Enabled, Article16Percent) VALUES (NEWID(), '4-HE', 1405, 2.00, 121279, 1, 4);
IF NOT EXISTS (SELECT 1 FROM ConsumerTypeYearlyConfigs WHERE ConsumerTypeCode = '1' AND [Year] = 1405)
    INSERT INTO ConsumerTypeYearlyConfigs (Id, ConsumerTypeCode, [Year], EcaCoefficient, MonthlyFixedFee, Article16Enabled, Article16Percent) VALUES (NEWID(), '1', 1405, 1.00, 16508, 0, 0);
IF NOT EXISTS (SELECT 1 FROM ConsumerTypeYearlyConfigs WHERE ConsumerTypeCode = '2' AND [Year] = 1405)
    INSERT INTO ConsumerTypeYearlyConfigs (Id, ConsumerTypeCode, [Year], EcaCoefficient, MonthlyFixedFee, Article16Enabled, Article16Percent) VALUES (NEWID(), '2', 1405, 1.20, 50000, 0, 0);
IF NOT EXISTS (SELECT 1 FROM ConsumerTypeYearlyConfigs WHERE ConsumerTypeCode = '3' AND [Year] = 1405)
    INSERT INTO ConsumerTypeYearlyConfigs (Id, ConsumerTypeCode, [Year], EcaCoefficient, MonthlyFixedFee, Article16Enabled, Article16Percent) VALUES (NEWID(), '3', 1405, 0.50, 20000, 0, 0);
IF NOT EXISTS (SELECT 1 FROM ConsumerTypeYearlyConfigs WHERE ConsumerTypeCode = 'OTHER' AND [Year] = 1405)
    INSERT INTO ConsumerTypeYearlyConfigs (Id, ConsumerTypeCode, [Year], EcaCoefficient, MonthlyFixedFee, Article16Enabled, Article16Percent) VALUES (NEWID(), 'OTHER', 1405, 1.00, 50000, 0, 0);");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: Seed 1405 configs"); }

    // Repair the residential 1405 config row even if it was seeded by an older build with
    // MonthlyFixedFee = 0. The official آبونمان for a customer below 30 kW is 16,508 ریال.
    try
    {
        db.Database.ExecuteSqlRaw(@"
UPDATE ConsumerTypeYearlyConfigs
   SET MonthlyFixedFee = 16508
 WHERE ConsumerTypeCode = '1' AND [Year] = 1405
   AND (MonthlyFixedFee IS NULL OR MonthlyFixedFee = 0);

UPDATE ConsumerTypeYearlyConfigs
   SET ConsumptionPatternKWh = 200
 WHERE ConsumerTypeCode = '1' AND [Year] = 1405
   AND (ConsumptionPatternKWh IS NULL OR ConsumptionPatternKWh <= 0);");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Repair: residential 1405 config"); }

    // Add new columns to Tariffs
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Tariffs') AND name = 'RateDerivationMode')
BEGIN
    ALTER TABLE Tariffs ADD RateDerivationMode nvarchar(20) NOT NULL DEFAULT 'Manual';
    ALTER TABLE Tariffs ADD ConsumerTypeCode nvarchar(20) NULL;
    ALTER TABLE Tariffs ADD [Year] int NULL;
END");
        // Drop VoltageLevelKV column (removed from entity)
        try { db.Database.ExecuteSqlRaw("IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Tariffs') AND name = 'VoltageLevelKV') ALTER TABLE Tariffs DROP COLUMN VoltageLevelKV"); } catch { }
        try { db.Database.ExecuteSqlRaw("IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Centers') AND name = 'VoltageLevelKV') ALTER TABLE Centers DROP COLUMN VoltageLevelKV"); } catch { }
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: Tariffs new columns"); }

    // Fix: convert Tariff rate columns from float to decimal (created by EF Core auto-migration)
    try
    {
        db.Database.ExecuteSqlRaw(@"
BEGIN TRY ALTER TABLE Tariffs ALTER COLUMN OffPeakRate decimal(18,4) NOT NULL; END TRY BEGIN CATCH END CATCH
BEGIN TRY ALTER TABLE Tariffs ALTER COLUMN MidPeakRate decimal(18,4) NOT NULL; END TRY BEGIN CATCH END CATCH
BEGIN TRY ALTER TABLE Tariffs ALTER COLUMN PeakRate decimal(18,4) NOT NULL; END TRY BEGIN CATCH END CATCH
BEGIN TRY ALTER TABLE Tariffs ALTER COLUMN MonthlyFixedFee decimal(18,2) NOT NULL; END TRY BEGIN CATCH END CATCH
BEGIN TRY ALTER TABLE Tariffs ALTER COLUMN ReactivePenaltyThreshold decimal(5,3) NOT NULL; END TRY BEGIN CATCH END CATCH
BEGIN TRY ALTER TABLE Tariffs ALTER COLUMN ReactiveBonusThreshold decimal(5,3) NOT NULL; END TRY BEGIN CATCH END CATCH
BEGIN TRY ALTER TABLE Tariffs ALTER COLUMN ReactivePenaltyMultiplier decimal(5,2) NOT NULL; END TRY BEGIN CATCH END CATCH");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: Tariff columns to decimal"); }

    // Add new columns to Centers
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Centers') AND name = 'ConsumerTypeCode')
BEGIN
    ALTER TABLE Centers ADD ConsumerTypeCode nvarchar(20) NULL;
    ALTER TABLE Centers ADD ContractCapacityMW decimal(10,4) NULL;
END
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Centers') AND name = 'ResidentialRegionCode')
    ALTER TABLE Centers ADD ResidentialRegionCode nvarchar(10) NULL;");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: Centers new columns"); }

    // Add new columns to TariffSnapshots
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('TariffSnapshots') AND name = 'ConsumerTypeCode')
BEGIN
    ALTER TABLE TariffSnapshots ADD ConsumerTypeCode nvarchar(20) NULL;
    ALTER TABLE TariffSnapshots ADD ConsumerTypeName nvarchar(200) NULL;
    ALTER TABLE TariffSnapshots ADD [Year] int NULL;
    ALTER TABLE TariffSnapshots ADD BaseEcaRate decimal(14,2) NULL;
    ALTER TABLE TariffSnapshots ADD EcaCoefficient decimal(10,4) NULL;
    ALTER TABLE TariffSnapshots ADD TouOffPeakMultiplier decimal(5,3) NULL;
    ALTER TABLE TariffSnapshots ADD TouMidPeakMultiplier decimal(5,3) NULL;
    ALTER TABLE TariffSnapshots ADD TouPeakMultiplier decimal(5,3) NULL;
    ALTER TABLE TariffSnapshots ADD EffectiveOffPeakRate decimal(14,2) NULL;
    ALTER TABLE TariffSnapshots ADD EffectiveMidPeakRate decimal(14,2) NULL;
    ALTER TABLE TariffSnapshots ADD EffectivePeakRate decimal(14,2) NULL;
    ALTER TABLE TariffSnapshots ADD PeakPenaltyAmount decimal(18,2) NULL;
    ALTER TABLE TariffSnapshots ADD OffPeakDiscountAmount decimal(18,2) NULL;
    ALTER TABLE TariffSnapshots ADD Article16Amount decimal(18,2) NULL;
    ALTER TABLE TariffSnapshots ADD DemandCost decimal(18,2) NULL;
    ALTER TABLE TariffSnapshots ADD TotalPenaltyBeforeTax decimal(18,2) NULL;
    ALTER TABLE TariffSnapshots ADD OverrideDetailsJson nvarchar(max) NULL;
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: TariffSnapshots new columns"); }

    // Add new columns to Invoices
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Invoices') AND name = 'PeakPenalty')
BEGIN
    ALTER TABLE Invoices ADD PeakPenalty decimal(18,2) NULL;
    ALTER TABLE Invoices ADD OffPeakDiscount decimal(18,2) NULL;
    ALTER TABLE Invoices ADD Article16Cost decimal(18,2) NULL;
    ALTER TABLE Invoices ADD DemandCost decimal(18,2) NULL;
    ALTER TABLE Invoices ADD TollAmount decimal(18,2) NULL;
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: Invoices new columns"); }

    // Add missing Invoice columns from Domain entity
    try
    {
        db.Database.ExecuteSqlRaw(
            @"IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Invoices') AND name = 'CreatedByUserId') ALTER TABLE Invoices ADD CreatedByUserId uniqueidentifier NULL;" +
            @"IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Invoices') AND name = 'IdempotencyKey') ALTER TABLE Invoices ADD IdempotencyKey uniqueidentifier NULL;" +
            @"IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Invoices') AND name = 'InvoiceNumber') ALTER TABLE Invoices ADD InvoiceNumber nvarchar(100) NOT NULL DEFAULT N'';");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: Invoices missing columns"); }

    // Fix: convert Invoice decimal columns from float to decimal
    try
    {
        db.Database.ExecuteSqlRaw(@"
BEGIN TRY ALTER TABLE Invoices ALTER COLUMN TotalKWh decimal(14,4) NOT NULL; END TRY BEGIN CATCH END CATCH
BEGIN TRY ALTER TABLE Invoices ALTER COLUMN EnergyCost decimal(18,2) NOT NULL; END TRY BEGIN CATCH END CATCH
BEGIN TRY ALTER TABLE Invoices ALTER COLUMN MonthlyFixedFeeTotal decimal(18,2) NOT NULL; END TRY BEGIN CATCH END CATCH
BEGIN TRY ALTER TABLE Invoices ALTER COLUMN ReactivePenalty decimal(18,2) NOT NULL; END TRY BEGIN CATCH END CATCH
BEGIN TRY ALTER TABLE Invoices ALTER COLUMN SubTotal decimal(18,2) NOT NULL; END TRY BEGIN CATCH END CATCH
BEGIN TRY ALTER TABLE Invoices ALTER COLUMN TaxAmount decimal(18,2) NOT NULL; END TRY BEGIN CATCH END CATCH
BEGIN TRY ALTER TABLE Invoices ALTER COLUMN GrandTotal decimal(18,2) NOT NULL; END TRY BEGIN CATCH END CATCH");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: Invoices columns to decimal"); }

    // ─────────────────────────────────────────────────────────────────────────────
    //  Invoice persistence schema (new DbContext: InvoiceRecords / InvoiceRecordDetails)
    //
    //  The new context maps Invoice -> InvoiceRecords and InvoiceDetail ->
    //  InvoiceRecordDetails, but neither table was ever created by a migration
    //  (EnsureCreated() is a no-op once the old context has created the database),
    //  so saving an invoice failed with "Invalid object name 'InvoiceRecords'".
    //  These blocks are idempotent and also fix the legacy TariffSnapshots shape,
    //  which lacked every column the new entity writes.
    // ─────────────────────────────────────────────────────────────────────────────
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('InvoiceRecords') AND type = 'U')
BEGIN
    CREATE TABLE InvoiceRecords (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        InvoiceNumber nvarchar(50) NOT NULL,
        CenterId uniqueidentifier NOT NULL,
        DeviceId nvarchar(100) NULL,
        TariffId uniqueidentifier NOT NULL,
        IdempotencyKey uniqueidentifier NULL,
        FromDate nvarchar(max) NOT NULL DEFAULT N'',
        ToDate nvarchar(max) NOT NULL DEFAULT N'',
        Days int NOT NULL DEFAULT 0,
        Months int NOT NULL DEFAULT 0,
        TotalKWh decimal(14,4) NOT NULL DEFAULT 0,
        EnergyCost decimal(18,2) NOT NULL DEFAULT 0,
        MonthlyFixedFeeTotal decimal(18,2) NOT NULL DEFAULT 0,
        ReactivePenalty decimal(18,2) NOT NULL DEFAULT 0,
        SubTotal decimal(18,2) NOT NULL DEFAULT 0,
        TaxAmount decimal(18,2) NOT NULL DEFAULT 0,
        GrandTotal decimal(18,2) NOT NULL DEFAULT 0,
        PeakPenalty decimal(18,2) NULL,
        OffPeakDiscount decimal(18,2) NULL,
        Article16Cost decimal(18,2) NULL,
        DemandCost decimal(18,2) NULL,
        TollAmount decimal(18,2) NULL,
        Status nvarchar(20) NOT NULL DEFAULT N'Draft',
        Notes nvarchar(max) NULL,
        DataQualityJson nvarchar(max) NULL,
        CreatedByUserId uniqueidentifier NULL,
        CreatedAt datetime2 NOT NULL DEFAULT GETUTCDATE()
    );
    CREATE UNIQUE INDEX UX_InvoiceRecords_InvoiceNumber ON InvoiceRecords (InvoiceNumber);
    CREATE INDEX IX_InvoiceRecords_CenterId ON InvoiceRecords (CenterId);
    CREATE UNIQUE INDEX UX_InvoiceRecords_IdempotencyKey ON InvoiceRecords (IdempotencyKey)
        WHERE IdempotencyKey IS NOT NULL;
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: InvoiceRecords table"); }

    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('InvoiceRecords') AND name = 'DeviceId')
    ALTER TABLE InvoiceRecords ADD DeviceId nvarchar(100) NULL;");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: InvoiceRecords.DeviceId"); }

    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('InvoiceRecords') AND name = 'DataQualityJson')
    ALTER TABLE InvoiceRecords ADD DataQualityJson nvarchar(max) NULL;");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: InvoiceRecords.DataQualityJson"); }

    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('InvoiceRecordDetails') AND type = 'U')
BEGIN
    CREATE TABLE InvoiceRecordDetails (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        InvoiceId uniqueidentifier NOT NULL,
        Phase nvarchar(5) NOT NULL DEFAULT N'',
        PeriodType nvarchar(20) NOT NULL DEFAULT N'',
        KWh decimal(14,4) NOT NULL DEFAULT 0,
        RatePerKWh decimal(14,2) NOT NULL DEFAULT 0,
        Amount decimal(18,2) NOT NULL DEFAULT 0,
        Penalty decimal(18,2) NULL
    );
    CREATE INDEX IX_InvoiceRecordDetails_InvoiceId ON InvoiceRecordDetails (InvoiceId);
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: InvoiceRecordDetails table"); }

    // Legacy TariffSnapshots was created with (TariffId, Phase, PeriodType, RatePerKWh) and
    // TariffId NOT NULL. The entity writes none of those, so every insert failed.
    try
    {
        db.Database.ExecuteSqlRaw(@"
BEGIN TRY ALTER TABLE TariffSnapshots ALTER COLUMN TariffId uniqueidentifier NULL; END TRY BEGIN CATCH END CATCH
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('TariffSnapshots') AND name = 'OriginalTariffId')
    ALTER TABLE TariffSnapshots ADD OriginalTariffId uniqueidentifier NULL;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('TariffSnapshots') AND name = 'TariffName')
    ALTER TABLE TariffSnapshots ADD TariffName nvarchar(200) NOT NULL DEFAULT N'';
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('TariffSnapshots') AND name = 'SummerOffPeakStart')
BEGIN
    ALTER TABLE TariffSnapshots ADD SummerOffPeakStart nvarchar(10) NOT NULL DEFAULT N'';
    ALTER TABLE TariffSnapshots ADD SummerOffPeakEnd nvarchar(10) NOT NULL DEFAULT N'';
    ALTER TABLE TariffSnapshots ADD SummerMidPeakStart nvarchar(10) NOT NULL DEFAULT N'';
    ALTER TABLE TariffSnapshots ADD SummerMidPeakEnd nvarchar(10) NOT NULL DEFAULT N'';
    ALTER TABLE TariffSnapshots ADD SummerPeakStart nvarchar(10) NOT NULL DEFAULT N'';
    ALTER TABLE TariffSnapshots ADD SummerPeakEnd nvarchar(10) NOT NULL DEFAULT N'';
    ALTER TABLE TariffSnapshots ADD WinterOffPeakStart nvarchar(10) NOT NULL DEFAULT N'';
    ALTER TABLE TariffSnapshots ADD WinterOffPeakEnd nvarchar(10) NOT NULL DEFAULT N'';
    ALTER TABLE TariffSnapshots ADD WinterMidPeakStart nvarchar(10) NOT NULL DEFAULT N'';
    ALTER TABLE TariffSnapshots ADD WinterMidPeakEnd nvarchar(10) NOT NULL DEFAULT N'';
    ALTER TABLE TariffSnapshots ADD WinterPeakStart nvarchar(10) NOT NULL DEFAULT N'';
    ALTER TABLE TariffSnapshots ADD WinterPeakEnd nvarchar(10) NOT NULL DEFAULT N'';
END;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('TariffSnapshots') AND name = 'OffPeakRate')
BEGIN
    ALTER TABLE TariffSnapshots ADD OffPeakRate decimal(14,2) NOT NULL DEFAULT 0;
    ALTER TABLE TariffSnapshots ADD MidPeakRate decimal(14,2) NOT NULL DEFAULT 0;
    ALTER TABLE TariffSnapshots ADD PeakRate decimal(14,2) NOT NULL DEFAULT 0;
    ALTER TABLE TariffSnapshots ADD MonthlyFixedFee decimal(14,2) NOT NULL DEFAULT 0;
    ALTER TABLE TariffSnapshots ADD ReactivePenaltyThreshold decimal(5,3) NOT NULL DEFAULT 0;
    ALTER TABLE TariffSnapshots ADD ReactivePenaltyMultiplier decimal(5,2) NOT NULL DEFAULT 0;
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: TariffSnapshots entity columns"); }

    // Atomic invoice numbering. COUNT(*)+1 (the previous implementation) is not atomic and
    // reuses numbers after a delete, so concurrent saves collided on the unique index.
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.sequences WHERE name = 'InvoiceNumberSeq')
BEGIN
    DECLARE @start bigint = 1;
    IF OBJECT_ID('InvoiceRecords', 'U') IS NOT NULL
    BEGIN
        SELECT @start = ISNULL(MAX(TRY_CAST(SUBSTRING(InvoiceNumber, 14, 20) AS bigint)), 0) + 1
        FROM InvoiceRecords
        WHERE InvoiceNumber LIKE 'INV-%';
    END
    DECLARE @create nvarchar(max) =
        N'CREATE SEQUENCE InvoiceNumberSeq AS bigint START WITH ' + CAST(@start AS nvarchar(20)) + N' INCREMENT BY 1';
    EXEC sp_executesql @create;
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: InvoiceNumberSeq sequence"); }

    // Create TariffOverrides table
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('TariffOverrides') AND type = 'U')
BEGIN
    CREATE TABLE TariffOverrides (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        TariffId uniqueidentifier NOT NULL,
        FieldName nvarchar(100) NOT NULL DEFAULT N'',
        OverrideValue decimal(18,2) NOT NULL DEFAULT 0,
        IsPercentage bit NOT NULL DEFAULT 0,
        Reason nvarchar(max) NULL
    );
    CREATE INDEX IX_TariffOverrides_TariffId ON TariffOverrides (TariffId);
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: TariffOverrides table"); }

    // Create ConsumerTypeTieredRates table
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('ConsumerTypeTieredRates') AND type = 'U')
BEGIN
    CREATE TABLE ConsumerTypeTieredRates (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        ConsumerTypeYearlyConfigId uniqueidentifier NOT NULL,
        TierFrom decimal(18,2) NOT NULL DEFAULT 0,
        TierTo decimal(18,2) NOT NULL DEFAULT 0,
        Coefficient decimal(10,4) NULL,
        RatePerKwh decimal(18,4) NOT NULL DEFAULT 0,
        SortOrder int NOT NULL DEFAULT 0
    );
    CREATE INDEX IX_ConsumerTypeTieredRates_ConfigId ON ConsumerTypeTieredRates (ConsumerTypeYearlyConfigId);
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Migration: ConsumerTypeTieredRates table"); }

    // Add SupplyCostPerKwh to YearlyBaseRates
    try { db.Database.ExecuteSqlRaw("IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('YearlyBaseRates') AND name = 'SupplyCostPerKwh') EXEC('ALTER TABLE YearlyBaseRates ADD SupplyCostPerKwh decimal(14,2) NOT NULL DEFAULT 0')"); } catch (Exception ex) { logger.LogWarning(ex, "Migration: YearlyBaseRates ADD SupplyCostPerKwh"); }
    // Official 1405 numbers: cost of supply (هزینه تأمین برق) = 13,256 ریال/kWh for
    // residential, while the energy conversion rate (ECA) = 14,420 ریال/kWh. The old
    // value (9,537) was the 1404 supply cost and made every residential invoice ~39% low.
    try { db.Database.ExecuteSqlRaw("UPDATE YearlyBaseRates SET SupplyCostPerKwh = 13256, BaseRatePerKwh = 14420 WHERE [Year] = 1405"); } catch (Exception ex) { logger.LogWarning(ex, "Migration: YearlyBaseRates UPDATE SupplyCostPerKwh"); }

    // Add Coefficient to ConsumerTypeTieredRates
    try { db.Database.ExecuteSqlRaw("IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('ConsumerTypeTieredRates') AND name = 'Coefficient') EXEC('ALTER TABLE ConsumerTypeTieredRates ADD Coefficient decimal(10,4) NULL')"); } catch (Exception ex) { logger.LogWarning(ex, "Migration: ConsumerTypeTieredRates ADD Coefficient"); }

    // Add ConsumptionPatternKWh to ConsumerTypeYearlyConfigs
    try { db.Database.ExecuteSqlRaw("IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('ConsumerTypeYearlyConfigs') AND name = 'ConsumptionPatternKWh') EXEC('ALTER TABLE ConsumerTypeYearlyConfigs ADD ConsumptionPatternKWh decimal(10,2) NULL')"); } catch (Exception ex) { logger.LogWarning(ex, "Migration: ConsumerTypeYearlyConfigs ADD ConsumptionPatternKWh"); }
    try { db.Database.ExecuteSqlRaw("UPDATE ConsumerTypeYearlyConfigs SET ConsumptionPatternKWh = 200 WHERE ConsumerTypeCode = '1' AND [Year] = 1405 AND ConsumptionPatternKWh IS NULL"); } catch (Exception ex) { logger.LogWarning(ex, "Migration: ConsumerTypeYearlyConfigs UPDATE ConsumptionPatternKWh"); }

    // Add ConsumptionPatternKWh to Centers
    try { db.Database.ExecuteSqlRaw("IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('Centers') AND name = 'ConsumptionPatternKWh') EXEC('ALTER TABLE Centers ADD ConsumptionPatternKWh decimal(10,2) NULL')"); } catch (Exception ex) { logger.LogWarning(ex, "Migration: Centers ADD ConsumptionPatternKWh"); }

    // Seed residential tiered rates for 1405 (ConsumerTypeCode '1')
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM ConsumerTypeTieredRates r JOIN ConsumerTypeYearlyConfigs c ON r.ConsumerTypeYearlyConfigId = c.Id WHERE c.ConsumerTypeCode = '1' AND c.[Year] = 1405)
BEGIN
    DECLARE @cfgId uniqueidentifier;
    SELECT @cfgId = Id FROM ConsumerTypeYearlyConfigs WHERE ConsumerTypeCode = '1' AND [Year] = 1405;
    IF @cfgId IS NOT NULL
    BEGIN
        INSERT INTO ConsumerTypeTieredRates (Id, ConsumerTypeYearlyConfigId, TierFrom, TierTo, Coefficient, RatePerKwh, SortOrder) VALUES
            (NEWID(), @cfgId, 0,    100,  0.146, 0, 1),
            (NEWID(), @cfgId, 100,  200,  0.17,  0, 2),
            (NEWID(), @cfgId, 200,  300,  0.365, 0, 3),
            (NEWID(), @cfgId, 300,  500,  2.5,   0, 4),
            (NEWID(), @cfgId, 500,  0,    5,     0, 5);
    END
END");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Seed residential tiered rates"); }

    // Promote existing users to SuperAdmin
    try
    {
        db.Database.ExecuteSqlRaw(@"
UPDATE Users SET Role = 'SuperAdmin' WHERE Username IN ('09167288894', '09166912537') AND Role != 'SuperAdmin'");
        logger.LogInformation("Existing users promoted to SuperAdmin");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Promote users to SuperAdmin failed"); }

    // Create UserCenters junction table (for existing databases)
    try
    {
        db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('UserCenters') AND type = 'U')
CREATE TABLE UserCenters (
    UserId uniqueidentifier NOT NULL,
    CenterId uniqueidentifier NOT NULL,
    CONSTRAINT PK_UserCenters PRIMARY KEY (UserId, CenterId),
    CONSTRAINT FK_UserCenters_Users FOREIGN KEY (UserId) REFERENCES Users(Id) ON DELETE CASCADE,
    CONSTRAINT FK_UserCenters_Centers FOREIGN KEY (CenterId) REFERENCES Centers(Id) ON DELETE CASCADE
)");
        logger.LogInformation("UserCenters table OK");
    }
    catch (Exception ex) { logger.LogWarning(ex, "Create UserCenters table failed"); }

    // Comprehensive fix: convert ALL float columns to decimal for Infrastructure DbContext compatibility
    void AlterCol(string table, string col, string type, bool notNull = true)
    {
        var nullable = notNull ? "NOT NULL" : "NULL";
        var sql = $@"
DECLARE @dc NVARCHAR(200);
SELECT @dc = d.name FROM sys.default_constraints d 
JOIN sys.columns c ON c.default_object_id = d.object_id 
WHERE c.name = '{col}' AND OBJECT_NAME(d.parent_object_id) = '{table}';
IF @dc IS NOT NULL EXEC('ALTER TABLE [{table}] DROP CONSTRAINT [' + @dc + ']');
ALTER TABLE [{table}] ALTER COLUMN [{col}] {type} {nullable};";
        try { db.Database.ExecuteSqlRaw(sql); }
        catch (Exception ex) { logger.LogWarning("ALTER failed: {Table}.{Col} => {Msg}", table, col, ex.Message); }
    }
    AlterCol("TariffRates", "RatePerKWh", "decimal(14,2)");
    AlterCol("InvoiceDetails", "KWh", "decimal(14,4)");
    AlterCol("InvoiceDetails", "RatePerKWh", "decimal(14,2)");
    AlterCol("InvoiceDetails", "Amount", "decimal(18,2)");
    AlterCol("InvoiceDetails", "Penalty", "decimal(18,2)", notNull: false);
    AlterCol("TieredRates", "TierFrom", "decimal(18,2)");
    AlterCol("TieredRates", "TierTo", "decimal(18,2)", notNull: false);
    AlterCol("TieredRates", "RatePerKWh", "decimal(18,4)");
    AlterCol("DeviceConfigs", "OverVoltageThreshold", "decimal(10,2)");
    AlterCol("DeviceConfigs", "UnderVoltageThreshold", "decimal(10,2)");
    AlterCol("DeviceConfigs", "OverCurrentThreshold", "decimal(10,2)");
    AlterCol("DeviceConfigs", "PhaseImbalanceThreshold", "decimal(10,2)");
    AlterCol("DeviceConfigs", "LowPFThreshold", "decimal(5,3)");
    AlterCol("DeviceConfigs", "FreqMinThreshold", "decimal(5,2)");
    AlterCol("DeviceConfigs", "FreqMaxThreshold", "decimal(5,2)");
    AlterCol("DeviceConfigs", "HighPowerThreshold", "decimal(12,2)");
    AlterCol("DeviceConfigs", "TemperatureThreshold", "decimal(10,2)");
    // TempOffsetC is a decimal property. Creating it as float makes EF ask SqlDataReader
    // for a Decimal and receive a Double: InvalidCastException on every DeviceConfigs read,
    // which turned /api/dashboard/fulldata/<id> into a 500 while publishes were fine.
    AlterCol("DeviceConfigs", "TempOffsetC", "decimal(10,2)");
    AlterCol("AlarmLogs", "Value", "decimal(14,4)", notNull: false);
    AlterCol("EnergyLimits", "MaxValue", "decimal(14,4)");
    AlterCol("EnergyLimits", "AlertThresholdPercent", "decimal(5,2)");
    AlterCol("Tariffs", "OffPeakRate", "decimal(14,4)");
    AlterCol("Tariffs", "MidPeakRate", "decimal(14,4)");
    AlterCol("Tariffs", "PeakRate", "decimal(14,4)");
    AlterCol("Tariffs", "MonthlyFixedFee", "decimal(18,2)");
    AlterCol("Tariffs", "ReactivePenaltyThreshold", "decimal(5,3)");
    AlterCol("Tariffs", "ReactiveBonusThreshold", "decimal(5,3)");
    AlterCol("Tariffs", "ReactivePenaltyMultiplier", "decimal(10,2)");
    AlterCol("Tariffs", "DemandRate", "decimal(14,4)");
    AlterCol("Invoices", "TotalKWh", "decimal(18,4)");
    AlterCol("Invoices", "EnergyCost", "decimal(18,2)");
    AlterCol("Invoices", "MonthlyFixedFeeTotal", "decimal(18,2)");
    AlterCol("Invoices", "ReactivePenalty", "decimal(18,2)");
    AlterCol("Invoices", "SubTotal", "decimal(18,2)");
    AlterCol("Invoices", "TaxAmount", "decimal(18,2)");
    AlterCol("Invoices", "GrandTotal", "decimal(18,2)");
    AlterCol("EnergySnapshots", "VoltageA", "decimal(10,2)");
    AlterCol("EnergySnapshots", "CurrentA", "decimal(10,3)");
    AlterCol("EnergySnapshots", "PowerA", "decimal(14,4)");
    AlterCol("EnergySnapshots", "PfA", "decimal(5,3)");
    AlterCol("EnergySnapshots", "EnergyA", "decimal(18,4)");
    AlterCol("EnergySnapshots", "VoltageB", "decimal(10,2)");
    AlterCol("EnergySnapshots", "CurrentB", "decimal(10,3)");
    AlterCol("EnergySnapshots", "PowerB", "decimal(14,4)");
    AlterCol("EnergySnapshots", "PfB", "decimal(5,3)");
    AlterCol("EnergySnapshots", "EnergyB", "decimal(18,4)");
    AlterCol("EnergySnapshots", "VoltageC", "decimal(10,2)");
    AlterCol("EnergySnapshots", "CurrentC", "decimal(10,3)");
    AlterCol("EnergySnapshots", "PowerC", "decimal(14,4)");
    AlterCol("EnergySnapshots", "PfC", "decimal(5,3)");
    AlterCol("EnergySnapshots", "EnergyC", "decimal(18,4)");
    AlterCol("EnergySnapshots", "Frequency", "decimal(8,3)");
    AlterCol("EnergySnapshots", "Temperature", "decimal(6,2)");
    AlterCol("EnergySnapshots", "TotalPower", "decimal(14,4)");
    AlterCol("EnergyConsumptions", "DeltaA", "decimal(18,4)");
    AlterCol("EnergyConsumptions", "PeakCurrentA", "decimal(10,3)");
    AlterCol("EnergyConsumptions", "PeakPowerA", "decimal(14,4)");
    AlterCol("EnergyConsumptions", "DeltaB", "decimal(18,4)");
    AlterCol("EnergyConsumptions", "PeakCurrentB", "decimal(10,3)");
    AlterCol("EnergyConsumptions", "PeakPowerB", "decimal(14,4)");
    AlterCol("EnergyConsumptions", "DeltaC", "decimal(18,4)");
    AlterCol("EnergyConsumptions", "PeakCurrentC", "decimal(10,3)");
    AlterCol("EnergyConsumptions", "PeakPowerC", "decimal(14,4)");
    logger.LogInformation("Migration: float-to-decimal fix complete");

    // Seed default admin user
    try
    {
        var exists = false;
        try { exists = db.Users.Any(u => u.Username == "09167288894"); } catch { }
        if (!exists)
        {
            var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher>();
            var id = Guid.NewGuid();
            var hash = hasher.Hash("2777");
            db.Database.ExecuteSqlRaw(
                "INSERT INTO Users (Id, Username, PasswordHash, FullName, Role, IsActive, CreatedAt) VALUES ({0}, {1}, {2}, {3}, {4}, 1, GETUTCDATE())",
                id, "09167288894", hash, "مدیر سیستم", "SuperAdmin");
            logger.LogInformation("Default admin user seeded: 09167288894");
        }
    }
    catch (Exception ex) { logger.LogWarning(ex, "Seed default user failed"); }

    // Seed admin user: 09166912537 / 25370
    try
    {
        var exists2 = false;
        try { exists2 = db.Users.Any(u => u.Username == "09166912537"); } catch { }
        if (!exists2)
        {
            var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher>();
            var id2 = Guid.NewGuid();
            var hash2 = hasher.Hash("25370");
            db.Database.ExecuteSqlRaw(
                "INSERT INTO Users (Id, Username, PasswordHash, FullName, Role, IsActive, CreatedAt) VALUES ({0}, {1}, {2}, {3}, {4}, 1, GETUTCDATE())",
                id2, "09166912537", hash2, "مدیر سیستم", "SuperAdmin");
            logger.LogInformation("Admin user seeded: 09166912537");
        }
    }
    catch (Exception ex) { logger.LogWarning(ex, "Seed admin user 09166912537 failed"); }

    // ---- Versioned upgrades -----------------------------------------------------------
    // Everything above is the historical, idempotent baseline (version 1). Changes from now
    // on are numbered steps that run once per database and are recorded in dbo.SchemaVersions,
    // so "which schema is this DB on?" is one log line instead of a manual inspection.
    // A failed step is logged and retried on the next start; it is never marked applied.
    try
    {
        SchemaUpgradeRunner.EnsureLedger(db, logger);

        // v2 — PersianTimestamp was created as nvarchar(max); a 19-character display string
        // in an unbounded column prevents index use and bloats every row. Guarded so a
        // database that already has the narrower type is a no-op.
        //
        // The baseline created the column with DEFAULT N'', and a default constraint blocks
        // ALTER COLUMN ("one or more objects access this column"). The constraint name is
        // system-generated, so it is looked up and dropped by name, then put back with the
        // same name — otherwise inserts that omit the column would start failing.
        SchemaUpgradeRunner.Apply(db, logger, 2, "persian-timestamp-width", @"
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.EnergySnapshots') AND name = 'PersianTimestamp')
BEGIN
    UPDATE dbo.EnergySnapshots SET PersianTimestamp = LEFT(PersianTimestamp, 32) WHERE LEN(PersianTimestamp) > 32;

    DECLARE @dfSnap sysname;
    SELECT @dfSnap = dc.name
      FROM sys.default_constraints dc
      JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
     WHERE dc.parent_object_id = OBJECT_ID('dbo.EnergySnapshots') AND c.name = 'PersianTimestamp';
    IF @dfSnap IS NOT NULL EXEC('ALTER TABLE dbo.EnergySnapshots DROP CONSTRAINT [' + @dfSnap + ']');
    ALTER TABLE dbo.EnergySnapshots ALTER COLUMN PersianTimestamp nvarchar(32) NOT NULL;
    IF @dfSnap IS NOT NULL EXEC('ALTER TABLE dbo.EnergySnapshots ADD CONSTRAINT [' + @dfSnap + '] DEFAULT N'''' FOR PersianTimestamp');
END
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.EnergyConsumptions') AND name = 'PersianTimestamp')
BEGIN
    UPDATE dbo.EnergyConsumptions SET PersianTimestamp = LEFT(PersianTimestamp, 32) WHERE LEN(PersianTimestamp) > 32;

    DECLARE @dfUse sysname;
    SELECT @dfUse = dc.name
      FROM sys.default_constraints dc
      JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
     WHERE dc.parent_object_id = OBJECT_ID('dbo.EnergyConsumptions') AND c.name = 'PersianTimestamp';
    IF @dfUse IS NOT NULL EXEC('ALTER TABLE dbo.EnergyConsumptions DROP CONSTRAINT [' + @dfUse + ']');
    ALTER TABLE dbo.EnergyConsumptions ALTER COLUMN PersianTimestamp nvarchar(32) NOT NULL;
    IF @dfUse IS NOT NULL EXEC('ALTER TABLE dbo.EnergyConsumptions ADD CONSTRAINT [' + @dfUse + '] DEFAULT N'''' FOR PersianTimestamp');
END");

        // v3 — demand and power-factor billing scan a whole month of 15-second snapshots and
        // only need the electrical columns. Without a covering index every row costs a key
        // lookup into the clustered table. Added as a separate index on purpose: dropping and
        // recreating the unique (DeviceId, Timestamp) index would briefly remove the
        // duplicate guard that keeps double-counted energy out of the database.
        SchemaUpgradeRunner.Apply(db, logger, 3, "snapshot-electrical-covering-index", @"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.EnergySnapshots') AND name = 'IX_EnergySnapshots_Device_Range')
BEGIN
    CREATE NONCLUSTERED INDEX IX_EnergySnapshots_Device_Range
        ON dbo.EnergySnapshots (DeviceId, [Timestamp])
        INCLUDE (VoltageA, CurrentA, PowerA, PfA,
                 VoltageB, CurrentB, PowerB, PfB,
                 VoltageC, CurrentC, PowerC, PfC);
END");

        // v4 — liveness used to be judged by "last publish", which a device with dead PZEMs
        // keeps refreshing every 15 s while storing nothing. The silence alarm needs the last
        // *measurement*; backfill it once from the snapshot table so existing meters do not all
        // alarm on the first sweep after the upgrade.
        //
        // The ALTER and the UPDATE are separate batches: SQL Server compiles a batch as a
        // unit, so referencing LastMeasurementAt in the same batch that adds it fails with
        // "Invalid column name" and the step never applies (that is what happened in
        // production and left the device endpoints at 500).
        SchemaUpgradeRunner.Apply(db, logger, 4, "device-last-measurement", @"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Devices') AND name = 'LastMeasurementAt')
    ALTER TABLE dbo.Devices ADD LastMeasurementAt datetime2 NULL;", @"
UPDATE d
   SET LastMeasurementAt = ISNULL(
        (SELECT MAX(s.[Timestamp]) FROM dbo.EnergySnapshots s WHERE s.DeviceId = d.DeviceId),
        d.LastSeenAt)
  FROM dbo.Devices d
 WHERE d.LastMeasurementAt IS NULL;");

        // v5 — ambient temperature used to exist only inside a phase snapshot. A meter
        // whose PZEMs are not powered writes no snapshot at all, so its perfectly valid
        // NTC reading never reached the panel. Keep the last temperature on the device
        // row (it is not billing data) and backfill it once from the newest snapshot.
        SchemaUpgradeRunner.Apply(db, logger, 5, "device-last-temperature", @"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Devices') AND name = 'LastTemperatureC')
    ALTER TABLE dbo.Devices ADD LastTemperatureC decimal(9,2) NULL;", @"
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Devices') AND name = 'LastTemperatureAt')
    ALTER TABLE dbo.Devices ADD LastTemperatureAt datetime2 NULL;", @"
UPDATE d
   SET LastTemperatureC = s.Temperature,
       LastTemperatureAt = s.[Timestamp]
  FROM dbo.Devices d
 CROSS APPLY (SELECT TOP 1 [Timestamp], Temperature
                FROM dbo.EnergySnapshots
               WHERE DeviceId = d.DeviceId
               ORDER BY [Timestamp] DESC) s
 WHERE d.LastTemperatureC IS NULL
   AND s.Temperature > -50 AND s.Temperature < 150 AND s.Temperature <> 0;");

        // v6 — dbo.Tariffs was created by EnsureCreated() with every string column as
        // nvarchar(max). Fourteen LOB columns, plus columns added and dropped in place by the
        // baseline blocks, left the table's physical row metadata larger than the 8060-byte
        // limit, so *every* INSERT failed with "Cannot create a row of size 8107 which is
        // greater than the allowable maximum row size of 8060" — even with empty strings —
        // and the panel answered POST /api/v2/tariffs with 500. Two repairs: give each column
        // the width the entity actually needs, then rebuild the table so the stored row
        // matches the catalog. The guards make both steps no-ops on a correctly created table.
        SchemaUpgradeRunner.Apply(db, logger, 6, "tariffs-row-size-repair", @"
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Tariffs') AND name = 'Name' AND max_length = -1)
    ALTER TABLE dbo.Tariffs ALTER COLUMN Name nvarchar(200) NOT NULL;
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Tariffs') AND name = 'Description' AND max_length = -1)
    ALTER TABLE dbo.Tariffs ALTER COLUMN Description nvarchar(500) NULL;
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Tariffs') AND name = 'SummerOffPeakStart' AND max_length = -1)
    ALTER TABLE dbo.Tariffs ALTER COLUMN SummerOffPeakStart nvarchar(5) NOT NULL;
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Tariffs') AND name = 'SummerOffPeakEnd' AND max_length = -1)
    ALTER TABLE dbo.Tariffs ALTER COLUMN SummerOffPeakEnd nvarchar(5) NOT NULL;
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Tariffs') AND name = 'SummerMidPeakStart' AND max_length = -1)
    ALTER TABLE dbo.Tariffs ALTER COLUMN SummerMidPeakStart nvarchar(5) NOT NULL;
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Tariffs') AND name = 'SummerMidPeakEnd' AND max_length = -1)
    ALTER TABLE dbo.Tariffs ALTER COLUMN SummerMidPeakEnd nvarchar(5) NOT NULL;
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Tariffs') AND name = 'SummerPeakStart' AND max_length = -1)
    ALTER TABLE dbo.Tariffs ALTER COLUMN SummerPeakStart nvarchar(5) NOT NULL;
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Tariffs') AND name = 'SummerPeakEnd' AND max_length = -1)
    ALTER TABLE dbo.Tariffs ALTER COLUMN SummerPeakEnd nvarchar(5) NOT NULL;
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Tariffs') AND name = 'WinterOffPeakStart' AND max_length = -1)
    ALTER TABLE dbo.Tariffs ALTER COLUMN WinterOffPeakStart nvarchar(5) NOT NULL;
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Tariffs') AND name = 'WinterOffPeakEnd' AND max_length = -1)
    ALTER TABLE dbo.Tariffs ALTER COLUMN WinterOffPeakEnd nvarchar(5) NOT NULL;
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Tariffs') AND name = 'WinterMidPeakStart' AND max_length = -1)
    ALTER TABLE dbo.Tariffs ALTER COLUMN WinterMidPeakStart nvarchar(5) NOT NULL;
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Tariffs') AND name = 'WinterMidPeakEnd' AND max_length = -1)
    ALTER TABLE dbo.Tariffs ALTER COLUMN WinterMidPeakEnd nvarchar(5) NOT NULL;
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Tariffs') AND name = 'WinterPeakStart' AND max_length = -1)
    ALTER TABLE dbo.Tariffs ALTER COLUMN WinterPeakStart nvarchar(5) NOT NULL;
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Tariffs') AND name = 'WinterPeakEnd' AND max_length = -1)
    ALTER TABLE dbo.Tariffs ALTER COLUMN WinterPeakEnd nvarchar(5) NOT NULL;", @"
-- The REBUILD is the part that actually clears the stale row size; the ALTERs above only
-- stop the row from growing again. Tariffs is a small configuration table, so this is cheap.
ALTER TABLE dbo.Tariffs REBUILD;");

        // v7 — Official residential (خانگی) tariff tables for 1405.
        //
        // The circular is a family of tables selected by region + season + consumption
        // bracket, not one flat ladder. Storing them as rows makes the invoice calculation
        // data-driven and lets the panel show exactly which table produced each line.
        //
        // 1405 base numbers (ریال):
        //   هزینه تأمین برق = 13,256 /kWh      ECA = 14,420 /kWh
        //   آبونمان < 30 kW = 16,508 /month
        // Normal region pattern: 200 kWh in cold months, 300 kWh in hot months
        // (Khordad–Shahrivar). Hot regions 1–4 have their own, higher patterns.
        SchemaUpgradeRunner.Apply(db, logger, 7, "residential-tariff-bands-1405", @"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('dbo.ResidentialTariffBands') AND type = 'U')
BEGIN
    CREATE TABLE dbo.ResidentialTariffBands (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        [Year] int NOT NULL,
        RegionCode nvarchar(10) NOT NULL,
        Season nvarchar(10) NOT NULL,
        Scenario nvarchar(20) NOT NULL,
        PatternFromKWh decimal(10,2) NOT NULL DEFAULT 0,
        PatternToKWh decimal(10,2) NOT NULL DEFAULT 0,
        BandFromKWh decimal(10,2) NOT NULL DEFAULT 0,
        BandToKWh decimal(10,2) NOT NULL DEFAULT 0,
        Coefficient decimal(10,4) NOT NULL DEFAULT 0,
        TariffFactor decimal(10,4) NOT NULL DEFAULT 1,
        SortOrder int NOT NULL DEFAULT 0,
        SourceDocument nvarchar(500) NULL,
        Description nvarchar(1000) NULL
    );
    CREATE INDEX IX_ResidentialTariffBands_Year_Region_Season
        ON dbo.ResidentialTariffBands ([Year], RegionCode, Season, Scenario, SortOrder);
END", @"
IF NOT EXISTS (SELECT 1 FROM dbo.ResidentialTariffBands WHERE [Year] = 1405)
INSERT INTO dbo.ResidentialTariffBands
    (Id, [Year], RegionCode, Season, Scenario, PatternFromKWh, PatternToKWh,
     BandFromKWh, BandToKWh, Coefficient, TariffFactor, SortOrder, SourceDocument, Description)
SELECT NEWID(), v.* FROM (VALUES
    -- ── منطقه عادی، ماه سرد، در الگو (تا ۲۰۰ kWh) ─────────────────────────────
    (1405, N'NORMAL', N'Cold', N'WithinPattern', 0, 200,   0, 100, 0.1460, 1, 1, N'تعرفه ۱۴۰۵ - خانگی - عادی/غیرگرم', N'پله اول: ۰ تا ۱۰۰ kWh'),
    (1405, N'NORMAL', N'Cold', N'WithinPattern', 0, 200, 100, 200, 0.1700, 1, 2, N'تعرفه ۱۴۰۵ - خانگی - عادی/غیرگرم', N'پله دوم: مازاد ۱۰۰ تا ۲۰۰ kWh'),
    (1405, N'NORMAL', N'Cold', N'WithinPattern', 0, 200, 200, 300, 0.3650, 1, 3, N'تعرفه ۱۴۰۵ - خانگی - عادی/غیرگرم', N'پله سوم: مازاد ۲۰۰ تا ۳۰۰ kWh'),
    -- ── منطقه عادی، ماه سرد، پرمصرف ۲۰۰ تا ۳۰۰ ───────────────────────────────
    (1405, N'NORMAL', N'Cold', N'OverPattern', 200, 300,   0, 200, 0.5000, 0.61, 1, N'تعرفه ۱۴۰۵ - خانگی - پرمصرف ۲۰۰ تا ۳۰۰', N'کل مصرف ۰ تا ۲۰۰ با ضریب ۰.۵ و ضریب اعمال ۰.۶۱'),
    (1405, N'NORMAL', N'Cold', N'OverPattern', 200, 300, 200, 300, 1.5000, 1.00, 2, N'تعرفه ۱۴۰۵ - خانگی - پرمصرف ۲۰۰ تا ۳۰۰', N'مازاد ۲۰۰ تا ۳۰۰ با ضریب ۱.۵'),
    -- ── منطقه عادی، ماه سرد، پرمصرف بیش از ۳۰۰ ───────────────────────────────
    (1405, N'NORMAL', N'Cold', N'OverPattern', 300, 0,   0, 200, 0.5000, 1, 1, N'تعرفه ۱۴۰۵ - خانگی - پرمصرف بیش از ۳۰۰', N'کل مصرف ۰ تا ۲۰۰ با ضریب ۰.۵'),
    (1405, N'NORMAL', N'Cold', N'OverPattern', 300, 0, 200, 300, 1.5000, 1, 2, N'تعرفه ۱۴۰۵ - خانگی - پرمصرف بیش از ۳۰۰', N'مازاد ۲۰۰ تا ۳۰۰ با ضریب ۱.۵'),
    (1405, N'NORMAL', N'Cold', N'OverPattern', 300, 0, 300, 500, 2.5000, 1, 3, N'تعرفه ۱۴۰۵ - خانگی - پرمصرف بیش از ۳۰۰', N'مازاد ۳۰۰ تا ۵۰۰ با ضریب ۲.۵'),
    (1405, N'NORMAL', N'Cold', N'OverPattern', 300, 0, 500,   0, 5.0000, 1, 4, N'تعرفه ۱۴۰۵ - خانگی - پرمصرف بیش از ۳۰۰', N'مازاد ۵۰۰ به بالا با ضریب ۵'),
    -- ── منطقه عادی، ماه گرم (خرداد تا شهریور)، در الگو (تا ۳۰۰ kWh) ────────────
    (1405, N'NORMAL', N'Hot', N'WithinPattern', 0, 300,   0, 100, 0.1460, 1, 1, N'تعرفه ۱۴۰۵ - خانگی - عادی/گرم', N'پله اول: ۰ تا ۱۰۰ kWh'),
    (1405, N'NORMAL', N'Hot', N'WithinPattern', 0, 300, 100, 200, 0.1700, 1, 2, N'تعرفه ۱۴۰۵ - خانگی - عادی/گرم', N'پله دوم: مازاد ۱۰۰ تا ۲۰۰ kWh'),
    (1405, N'NORMAL', N'Hot', N'WithinPattern', 0, 300, 200, 300, 0.3650, 1, 3, N'تعرفه ۱۴۰۵ - خانگی - عادی/گرم', N'پله سوم: مازاد ۲۰۰ تا ۳۰۰ kWh'),
    -- ── منطقه عادی، ماه گرم، پرمصرف بیش از ۳۰۰ ───────────────────────────────
    (1405, N'NORMAL', N'Hot', N'OverPattern', 300, 0,   0, 200, 0.5000, 1, 1, N'تعرفه ۱۴۰۵ - خانگی - عادی/گرم - پرمصرف', N'کل مصرف ۰ تا ۲۰۰ با ضریب ۰.۵'),
    (1405, N'NORMAL', N'Hot', N'OverPattern', 300, 0, 200, 300, 1.5000, 1, 2, N'تعرفه ۱۴۰۵ - خانگی - عادی/گرم - پرمصرف', N'مازاد ۲۰۰ تا ۳۰۰ با ضریب ۱.۵'),
    (1405, N'NORMAL', N'Hot', N'OverPattern', 300, 0, 300, 500, 2.5000, 1, 3, N'تعرفه ۱۴۰۵ - خانگی - عادی/گرم - پرمصرف', N'مازاد ۳۰۰ تا ۵۰۰ با ضریب ۲.۵'),
    (1405, N'NORMAL', N'Hot', N'OverPattern', 300, 0, 500,   0, 5.0000, 1, 4, N'تعرفه ۱۴۰۵ - خانگی - عادی/گرم - پرمصرف', N'مازاد ۵۰۰ به بالا با ضریب ۵'),
    -- ── گرمسیر ۱، ماه گرم، در الگو (تا ۲۵۰۰ kWh) ─────────────────────────────
    (1405, N'HOT1', N'Hot', N'WithinPattern', 0, 2500,    0, 1000, 0.0480, 1, 1, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۱', N'۰ تا ۱۰۰۰ kWh'),
    (1405, N'HOT1', N'Hot', N'WithinPattern', 0, 2500, 1000, 2000, 0.0540, 1, 2, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۱', N'مازاد ۱۰۰۰ تا ۲۰۰۰ kWh'),
    (1405, N'HOT1', N'Hot', N'WithinPattern', 0, 2500, 2000, 2500, 0.0600, 1, 3, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۱', N'مازاد ۲۰۰۰ تا ۲۵۰۰ kWh'),
    -- ── گرمسیر ۲، ماه گرم، در الگو (تا ۱۵۰۰ kWh) ─────────────────────────────
    (1405, N'HOT2', N'Hot', N'WithinPattern', 0, 1500,    0, 1000, 0.1070, 1, 1, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۲', N'۰ تا ۱۰۰۰ kWh'),
    (1405, N'HOT2', N'Hot', N'WithinPattern', 0, 1500, 1000, 1500, 0.2500, 1, 2, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۲', N'مازاد ۱۰۰۰ تا ۱۵۰۰ kWh'),
    -- ── گرمسیر ۳، ماه گرم، در الگو (تا ۶۰۰ kWh) ──────────────────────────────
    (1405, N'HOT3', N'Hot', N'WithinPattern', 0, 600, 0, 600, 0.1220, 1, 1, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۳', N'۰ تا ۶۰۰ kWh'),
    -- ── گرمسیر ۴، ماه گرم، در الگو (تا ۴۵۰ kWh) ──────────────────────────────
    (1405, N'HOT4', N'Hot', N'WithinPattern', 0, 450,   0, 100, 0.1280, 1, 1, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۴', N'۰ تا ۱۰۰ kWh'),
    (1405, N'HOT4', N'Hot', N'WithinPattern', 0, 450, 100, 200, 0.1510, 1, 2, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۴', N'مازاد ۱۰۰ تا ۲۰۰ kWh'),
    (1405, N'HOT4', N'Hot', N'WithinPattern', 0, 450, 200, 300, 0.2600, 1, 3, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۴', N'مازاد ۲۰۰ تا ۳۰۰ kWh'),
    (1405, N'HOT4', N'Hot', N'WithinPattern', 0, 450, 300, 450, 0.4200, 1, 4, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۴', N'مازاد ۳۰۰ تا ۴۵۰ kWh'),
    -- ── گرمسیر ۴، ماه گرم، پرمصرف بیش از ۴۵۰ ────────────────────────────────
    (1405, N'HOT4', N'Hot', N'OverPattern', 450, 0,    0, 450, 0.4000, 1, 1, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۴ - پرمصرف', N'کل مصرف ۰ تا ۴۵۰ با ضریب ۰.۴'),
    (1405, N'HOT4', N'Hot', N'OverPattern', 450, 0,  450, 675, 1.2000, 1, 2, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۴ - پرمصرف', N'مازاد ۴۵۰ تا ۶۷۵ با ضریب ۱.۲'),
    (1405, N'HOT4', N'Hot', N'OverPattern', 450, 0,  675,1125, 2.0000, 1, 3, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۴ - پرمصرف', N'مازاد ۶۷۵ تا ۱۱۲۵ با ضریب ۲'),
    (1405, N'HOT4', N'Hot', N'OverPattern', 450, 0, 1125,   0, 4.0000, 1, 4, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۴ - پرمصرف', N'مازاد ۱۱۲۵ به بالا با ضریب ۴'),
    -- ── گرمسیر ۳، ماه گرم، پرمصرف بیش از ۶۰۰ ────────────────────────────────
    (1405, N'HOT3', N'Hot', N'OverPattern', 600, 0,    0, 600, 0.4000, 0.37, 1, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۳ - پرمصرف', N'کل مصرف ۰ تا ۶۰۰ با ضریب ۰.۴ و ضریب اعمال ۰.۳۷'),
    (1405, N'HOT3', N'Hot', N'OverPattern', 600, 0,  600, 900, 1.2000, 0.14, 2, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۳ - پرمصرف', N'مازاد ۶۰۰ تا ۹۰۰ با ضریب ۱.۲ و ضریب اعمال ۰.۱۴'),
    (1405, N'HOT3', N'Hot', N'OverPattern', 600, 0,  900,1000, 2.0000, 0.20, 3, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۳ - پرمصرف', N'مازاد ۹۰۰ تا ۱۰۰۰ با ضریب ۲ و ضریب اعمال ۰.۲'),
    (1405, N'HOT3', N'Hot', N'OverPattern', 600, 0, 1000,1500, 2.0000, 1.00, 4, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۳ - پرمصرف', N'مازاد ۱۰۰۰ تا ۱۵۰۰ با ضریب ۲'),
    (1405, N'HOT3', N'Hot', N'OverPattern', 600, 0, 1500,   0, 4.0000, 1.00, 5, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۳ - پرمصرف', N'مازاد ۱۵۰۰ به بالا با ضریب ۴'),
    -- ── گرمسیر ۲، ماه گرم، پرمصرف بیش از ۱۵۰۰ ───────────────────────────────
    (1405, N'HOT2', N'Hot', N'OverPattern', 1500, 0,     0, 1500, 0.4000, 0.45, 1, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۲ - پرمصرف', N'کل مصرف ۰ تا ۱۵۰۰ با ضریب ۰.۴ و ضریب اعمال ۰.۴۵'),
    (1405, N'HOT2', N'Hot', N'OverPattern', 1500, 0,  1500, 2000, 1.2000, 0.40, 2, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۲ - پرمصرف', N'مازاد ۱۵۰۰ تا ۲۰۰۰ با ضریب ۱.۲ و ضریب اعمال ۰.۴'),
    (1405, N'HOT2', N'Hot', N'OverPattern', 1500, 0,  2000, 2250, 1.2000, 1.00, 3, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۲ - پرمصرف', N'مازاد ۲۰۰۰ تا ۲۲۵۰ با ضریب ۱.۲'),
    (1405, N'HOT2', N'Hot', N'OverPattern', 1500, 0,  2250, 3750, 2.0000, 1.00, 4, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۲ - پرمصرف', N'مازاد ۲۲۵۰ تا ۳۷۵۰ با ضریب ۲'),
    (1405, N'HOT2', N'Hot', N'OverPattern', 1500, 0,  3750,    0, 4.0000, 1.00, 5, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۲ - پرمصرف', N'مازاد ۳۷۵۰ به بالا با ضریب ۴'),
    -- ── گرمسیر ۱، ماه گرم، پرمصرف ۲۵۰۰ تا ۳۰۰۰ ──────────────────────────────
    (1405, N'HOT1', N'Hot', N'OverPattern', 2500, 3000,    0, 2500, 0.2500, 0.25, 1, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۱ - پرمصرف', N'کل مصرف ۰ تا ۲۵۰۰ با ضریب ۰.۲۵ و ضریب اعمال ۰.۲۵'),
    (1405, N'HOT1', N'Hot', N'OverPattern', 2500, 3000, 2500, 3000, 0.7500, 0.16, 2, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۱ - پرمصرف', N'مازاد ۲۵۰۰ تا ۳۰۰۰ با ضریب ۰.۷۵ و ضریب اعمال ۰.۱۶'),
    -- ── گرمسیر ۱، ماه گرم، پرمصرف بیش از ۳۰۰۰ ───────────────────────────────
    (1405, N'HOT1', N'Hot', N'OverPattern', 3000, 0,    0, 2500, 0.2500, 0.25, 1, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۱ - پرمصرف', N'کل مصرف ۰ تا ۲۵۰۰ با ضریب ۰.۲۵ و ضریب اعمال ۰.۲۵'),
    (1405, N'HOT1', N'Hot', N'OverPattern', 3000, 0, 2500, 3000, 0.7500, 0.50, 2, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۱ - پرمصرف', N'مازاد ۲۵۰۰ تا ۳۰۰۰ با ضریب ۰.۷۵ و ضریب اعمال ۰.۵'),
    (1405, N'HOT1', N'Hot', N'OverPattern', 3000, 0, 3000, 3750, 0.7500, 1.00, 3, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۱ - پرمصرف', N'مازاد ۳۰۰۰ تا ۳۷۵۰ با ضریب ۰.۷۵'),
    (1405, N'HOT1', N'Hot', N'OverPattern', 3000, 0, 3750, 6250, 1.2500, 1.00, 4, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۱ - پرمصرف', N'مازاد ۳۷۵۰ تا ۶۲۵۰ با ضریب ۱.۲۵'),
    (1405, N'HOT1', N'Hot', N'OverPattern', 3000, 0, 6250,    0, 2.5000, 1.00, 5, N'تعرفه ۱۴۰۵ - خانگی - گرمسیر ۱ - پرمصرف', N'مازاد ۶۲۵۰ به بالا با ضریب ۲.۵')
) v([Year], RegionCode, Season, Scenario, PatternFromKWh, PatternToKWh,
    BandFromKWh, BandToKWh, Coefficient, TariffFactor, SortOrder, SourceDocument, Description);");

        logger.LogInformation("Schema version: {Version}", SchemaUpgradeRunner.CurrentVersion(db));

        // A failed step is only a log line, and the site keeps serving: every device query
        // then dies with "Invalid column name" and the panel shows a 500 instead of a list
        // (exactly what happened with steps 2, 4 and 5). Make that state explicit at startup
        // instead of leaving it to the first request. Read-only: nothing is repaired here.
        try
        {
            var missing = db.Database.SqlQueryRaw<string>(@"
SELECT want.name AS Value
  FROM (VALUES ('LastMeasurementAt'), ('LastTemperatureC'), ('LastTemperatureAt')) AS want(name)
 WHERE NOT EXISTS (SELECT 1 FROM sys.columns c
                    WHERE c.object_id = OBJECT_ID('dbo.Devices') AND c.name = want.name)")
                .ToList();
            if (missing.Count > 0)
                logger.LogCritical(
                    "Schema is behind the code: dbo.Devices is missing {Columns}. Device endpoints will return 500 until the upgrade succeeds.",
                    string.Join(", ", missing));
        }
        catch (Exception ex) { logger.LogWarning(ex, "Schema column verification failed"); }
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Schema upgrade runner failed; the application continues on the baseline schema");
    }
}

app.UseResponseCompression();
app.UseCors("Panel");

if (requireHttps)
{
    app.UseHsts();
    app.UseHttpsRedirection();
}

// Never let a browser pin index.html (or the Blazor boot files) to an old publish. The
// CSS/JS links in index.html already carry a ?v= stamp, but a cached index.html would
// keep pointing at the old ones after a deploy — that is exactly how a UI fix "does not
// arrive" on a phone while desktop looks fine.
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        var contentType = context.Response.ContentType ?? "";
        if (contentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.Headers["Cache-Control"] = "no-cache, no-store, must-revalidate";
            context.Response.Headers["Pragma"] = "no-cache";
            context.Response.Headers["Expires"] = "0";
        }
        else if (context.Request.Path.StartsWithSegments("/_framework"))
        {
            context.Response.Headers["Cache-Control"] = "no-cache";
        }
        return Task.CompletedTask;
    });
    await next();
});

app.UseStaticFiles();
app.UseRouting();
// After routing: endpoint-scoped policies (the "ingestion" bucket) need the selected
// endpoint, and the global limiter keys off the request path.
app.UseRateLimiter();
if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();

// Liveness + operability in one place, anonymous because a monitor cannot hold a JWT. It
// exposes no device payload — only counts, the schema version and the last publish time —
// and answers the questions that used to require grepping log files:
//   * is the database reachable, and which schema version is it on?
//   * are devices publishing, and what is failing (rejected / duplicate / busy)?
//   * is a known-exposed secret still configured?
// Health endpoint.
//
// /health is anonymous, so anything that polls it - a reverse proxy, an uptime monitor, a
// browser tab left open, or someone with curl - can call it in a loop. Each call opens a
// connection, scans the secret table and sorts the ingestion metrics, so an unbounded handler
// turns a monitoring endpoint into a load generator on the same server that must accept the
// fleet. The result is therefore computed at most once every few seconds and shared; a health
// answer that is a couple of seconds old is still a correct health answer.
const int HealthCacheSeconds = 5;
var healthGate = new SemaphoreSlim(1, 1);
var healthComputedAt = DateTime.MinValue;
object? healthPayload = null;
var healthStatusCode = StatusCodes.Status200OK;

app.MapGet("/health", async (HttpContext ctx) =>
{
    if (healthPayload is null || DateTime.UtcNow - healthComputedAt >= TimeSpan.FromSeconds(HealthCacheSeconds))
    {
        await healthGate.WaitAsync(ctx.RequestAborted);
        try
        {
            if (healthPayload is null || DateTime.UtcNow - healthComputedAt >= TimeSpan.FromSeconds(HealthCacheSeconds))
            {
                var db = ctx.RequestServices.GetRequiredService<AppDbContext>();
                var metrics = ctx.RequestServices.GetRequiredService<IngestionMetrics>();

                var dbOk = false;
                string dbError = "";
                try
                {
                    dbOk = await db.Database.CanConnectAsync(ctx.RequestAborted);
                }
                catch (Exception ex)
                {
                    dbError = ex.GetBaseException().Message;
                }

                var findings = SecretHygiene.Inspect(ctx.RequestServices.GetRequiredService<IConfiguration>());
                var degraded = dbOk && findings.Count > 0;

                healthPayload = new
                {
                    status = !dbOk ? "unhealthy" : degraded ? "degraded" : "ok",
                    utcNow = DateTime.UtcNow,
                    database = new
                    {
                        connected = dbOk,
                        error = dbOk ? null : dbError,
                        schemaVersion = dbOk ? SchemaUpgradeRunner.CurrentVersion(db) : (int?)null
                    },
                    ingestion = metrics.Snapshot(),
                    lastPublishUtc = metrics.LastSeenUtc,
                    secrets = new
                    {
                        knownExposedConfigured = findings.Count,
                        findings = findings.Select(f => new { f.Secret, f.Fingerprint }).ToArray()
                    },
                    process = new
                    {
                        uptimeSeconds = (long)(DateTime.UtcNow - System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime()).TotalSeconds,
                        workingSetMb = Environment.WorkingSet / (1024 * 1024)
                    }
                };
                healthStatusCode = dbOk ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable;
                healthComputedAt = DateTime.UtcNow;
            }
        }
        finally
        {
            healthGate.Release();
        }
    }

    ctx.Response.Headers.CacheControl = "no-store";
    return Results.Json(healthPayload, statusCode: healthStatusCode);
});

app.UseBlazorFrameworkFiles();
app.MapFallbackToFile("index.html");

Console.WriteLine("╔══════════════════════════════════════════════════╗");
Console.WriteLine("║   Energy Monitor Dashboard                     ║");
Console.WriteLine("║   http://localhost:5204                         ║");
Console.WriteLine("║   Device: POST /api/ingestion/publish            ║");
Console.WriteLine("╚══════════════════════════════════════════════════╝");

app.Run();
