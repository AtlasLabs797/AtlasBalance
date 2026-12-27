using AtlasBalance.API.Caching;
using AtlasBalance.API.Data;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Jobs;
using AtlasBalance.API.Logging;
using AtlasBalance.API.Middleware;
using AtlasBalance.API.RateLimiting;
using AtlasBalance.API.Security;
using AtlasBalance.API.Services;
using AtlasBalance.API.Services.IaConexiones;
using AtlasBalance.API.Services.IaPlanner;
using Hangfire;
using Hangfire.PostgreSql;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Serilog;
using Serilog.Filters;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options =>
{
    // V-02-05 (LOW-BE-1): no enviar el header "Server: Kestrel" en respuestas.
    options.AddServerHeader = false;
    // V-02-07: el default de Kestrel (30 MB) queda muy por encima de lo que la
    // API realmente necesita. El unico payload grande es la importacion, que
    // limita RawData a 5 MB (ver ImportacionService.MaxRawDataLength), pero el
    // JSON completo (RawData escapado como string + resto de campos) puede
    // crecer bastante sobre esos 5 MB crudos si el contenido tiene comillas,
    // barras invertidas o saltos de linea. 10 MB da el doble de holgura sobre
    // el limite real sin dejar los 30 MB por defecto abiertos.
    options.Limits.MaxRequestBodySize = 10 * 1024 * 1024;
});
AddExternalDevelopmentSecrets(builder.Configuration, builder.Environment, "AtlasBalance.API.Development.json");

builder.Host.UseWindowsService();

builder.Host.UseSerilog((context, config) =>
{
    // V-02-05 (MED-24): ruta absoluta configurable para evitar que el log acabe
    // en C:\Windows\System32\logs cuando AtlasBalance corre como Windows Service
    // (el cwd por defecto del servicio es System32). Default razonable para
    // on-premise: %ProgramData%\AtlasBalance\logs.
    var defaultLogDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "AtlasBalance",
        "logs");
    var logPath = context.Configuration["Serilog:FilePath"]
        ?? Path.Combine(defaultLogDir, "atlas-balance-.log");

    // V-02.07: los eventos de seguridad van ADEMAS a su propio fichero, en una
    // carpeta aparte. Dos motivos:
    //  1. Retencion propia y mas larga que el log de aplicacion (30 dias no
    //     sirven para investigar un incidente que se descubre dos meses tarde).
    //  2. La carpeta puede llevar una ACL de solo-anexar para la cuenta del
    //     servicio, cosa que no se puede hacer con el log general porque
    //     Serilog necesita rotar y borrar ficheros ahi.
    // Ver SecurityEventLog: emite con la categoria AtlasBalance.Security.
    var securityLogPath = context.Configuration["Serilog:SecurityFilePath"]
        ?? Path.Combine(defaultLogDir, "security", "atlas-security-.log");

    config
        .ReadFrom.Configuration(context.Configuration)
        .Enrich.FromLogContext()
        .WriteTo.Console()
        .WriteTo.File(
            logPath,
            rollingInterval: RollingInterval.Day,
            fileSizeLimitBytes: 50L * 1024L * 1024L,
            retainedFileCountLimit: 30)
        .WriteTo.Logger(securityLogger => securityLogger
            .Filter.ByIncludingOnly(Matching.FromSource("AtlasBalance.Security"))
            .WriteTo.File(
                securityLogPath,
                rollingInterval: RollingInterval.Day,
                fileSizeLimitBytes: 50L * 1024L * 1024L,
                // Por encima de la retencion de AUDITORIAS (365 dias) a
                // proposito: si alguien purga la tabla, el fichero sigue.
                retainedFileCountLimit: 400));
});

builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<SmtpTestRateLimit>();
// V-02.06 (PR F1): RlsContextSecret es internal y RlsDbCommandInterceptor tiene
// ctor internal. La DI por defecto solo invoca constructores publicos, asi que
// registramos una factory explicita que conserva la encapsulacion del secreto.
builder.Services.AddScoped<RlsDbCommandInterceptor>(serviceProvider =>
    new RlsDbCommandInterceptor(
        serviceProvider.GetRequiredService<IHttpContextAccessor>(),
        serviceProvider.GetRequiredService<RlsContextSecret>()));
builder.Services.AddScoped<AuditSaveChangesInterceptor>();
builder.Services.AddScoped<DashboardCacheInvalidationInterceptor>();
builder.Services.AddSingleton<InsercionEnBloqueInterceptor>();
var appConnectionString = SinJit(builder.Configuration.GetConnectionString("DefaultConnection"));
builder.Services.AddDbContext<AppDbContext>((serviceProvider, options) =>
    options
        .UseNpgsql(appConnectionString)
        .UseSnakeCaseNamingConvention()
        .AddInterceptors(
            serviceProvider.GetRequiredService<RlsDbCommandInterceptor>(),
            serviceProvider.GetRequiredService<AuditSaveChangesInterceptor>(),
            serviceProvider.GetRequiredService<DashboardCacheInvalidationInterceptor>(),
            serviceProvider.GetRequiredService<InsercionEnBloqueInterceptor>()));

var jwtSecret = ResolveJwtSecret(builder.Configuration, builder.Environment);
var rlsContextSecret = ResolveRlsContextSecret(builder.Configuration, builder.Environment, jwtSecret);
// V-02-06 (RLS-SEC-01): unificar resolucion y validacion del secreto RLS.
// Ya no se permite que Program.cs y el interceptor lean IConfiguration por
// separado: el secreto se valida una unica vez y se inyecta por DI. Si el
// operador no define Security:RlsContextSecret, mantenemos el fallback al
// secreto JWT solo en Development; en Produccion exigimos clave propia para
// que comprometer JWT no permita forjar contextos RLS.
builder.Services.AddSingleton(new AtlasBalance.API.Data.RlsContextSecret(rlsContextSecret));
// V-02.07: clave de firma de AUDITORIAS. Misma politica fail-closed que RLS y
// por el mismo motivo: si se reutiliza el secreto JWT, comprometerlo permitiria
// forjar filas de auditoria con firma valida y el rastro dejaria de valer nada.
builder.Services.AddSingleton(new AtlasBalance.API.Services.AuditSigningKey(
    ResolveAuditSigningKey(builder.Configuration, builder.Environment, jwtSecret)));
var jwtIssuer = builder.Configuration["JwtSettings:Issuer"] ?? "atlas-balance-api";
var jwtAudience = builder.Configuration["JwtSettings:Audience"] ?? "atlas-balance-app";

if (!builder.Environment.IsDevelopment())
{
    RejectUnsafeProductionSecret(
        "JwtSettings:Secret",
        jwtSecret,
        32);
    RejectUnsafeProductionSecret(
        "WatchdogSettings:SharedSecret",
        builder.Configuration["WatchdogSettings:SharedSecret"],
        32);
    RejectUnsafeProductionSecret(
        "ConnectionStrings:DefaultConnection",
        builder.Configuration.GetConnectionString("DefaultConnection"),
        1);
    RejectUnsafeAllowedHosts(builder.Configuration["AllowedHosts"]);
    // SEC V-02.09 (antes V-02-07, solo warning): SslMode=Disable o Prefer contra
    // un host remoto deja el trafico con PostgreSQL (PII financiera incluida)
    // viajando sin cifrar y sin nada que lo detecte. Ahora es fail-closed: se
    // bloquea el arranque salvo que el operador active explicitamente
    // Security:AllowInsecureDatabaseTransport. Localhost/loopback sigue exento
    // para no romper las instalaciones con BD en la misma maquina.
    var tlsVerdict = DatabaseTlsPolicy.Evaluate(
        builder.Configuration.GetConnectionString("DefaultConnection"));
    if (tlsVerdict.Decision == DatabaseTlsDecision.InsecureRemote)
    {
        if (builder.Configuration.GetValue<bool>("Security:AllowInsecureDatabaseTransport"))
        {
            Log.Warning(
                "SECURITY OVERRIDE activo: {Key} apunta a un host remoto ({Host}) con SslMode={SslMode}: " +
                "el trafico con PostgreSQL (incluida PII financiera) viaja sin cifrar. Usa SslMode=Require " +
                "cuanto antes; este override existe solo para topologias justificadas y revisadas.",
                "ConnectionStrings:DefaultConnection",
                tlsVerdict.Host,
                tlsVerdict.Mode);
        }
        else
        {
            throw new InvalidOperationException(
                $"{nameof(DatabaseTlsPolicy)}: ConnectionStrings:DefaultConnection apunta a un host remoto " +
                $"({tlsVerdict.Host}) con SslMode={tlsVerdict.Mode}: el trafico con PostgreSQL (incluida PII " +
                $"financiera) viajaria sin cifrar. Configura SslMode=Require o superior, o, si la topologia lo " +
                $"justifica expresamente, pon Security:AllowInsecureDatabaseTransport=true para aceptar el riesgo.");
        }
    }
}

// S-14: las cookies de sesion se emiten con el prefijo "__Host-" en
// produccion. La legacy sin Secure la puede fijar un subdominio
// comprometido o un atacante en la LAN, asi que solo se acepta como
// credencial en Development (frontend de Vite sobre HTTP plano).
var esEntornoDesarrollo = builder.Environment.IsDevelopment();

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        // V-02-07: el default del framework es true y filtra en el header
        // WWW-Authenticate el motivo exacto del fallo (firma invalida, timestamp
        // de expiracion, etc). Solo lo dejamos activo en Development.
        options.IncludeErrorDetails = builder.Environment.IsDevelopment();
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret)),
            ValidateIssuer = true,
            ValidIssuer = jwtIssuer,
            ValidateAudience = true,
            ValidAudience = jwtAudience,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.Zero
        };

        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                if (context.HttpContext.Request.Path.StartsWithSegments("/api/integration/openclaw", StringComparison.OrdinalIgnoreCase))
                {
                    context.NoResult();
                    return Task.CompletedTask;
                }

                // S-14: en produccion solo vale la cookie con prefijo __Host-.
                // En Development se aceptan las dos, porque el frontend de
                // Vite trabaja en HTTP plano y las cookies no llevan el prefijo.
                context.Token = esEntornoDesarrollo
                    ? context.Request.Cookies["__Host-atlas-access-token"] ?? context.Request.Cookies["access_token"]
                    : context.Request.Cookies["__Host-atlas-access-token"];
                return Task.CompletedTask;
            }
        };
    });

builder.Services.AddAuthorization(AtlasBalance.API.AuthorizationConfiguration.Configure);
builder.Services.AddMemoryCache();
builder.Services.Configure<CachingOptions>(builder.Configuration.GetSection(CachingOptions.SectionName));
builder.Services.AddSingleton<ICacheService>(sp =>
    new CacheService(
        sp.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<CacheService>(),
        new CacheServiceOptions
        {
            SizeLimit = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<CachingOptions>>().Value.SizeLimitEntries
        }));
builder.Services.AddSingleton<IDashboardCacheInvalidator, DashboardCacheInvalidator>();
builder.Services.AddAtlasRateLimiting(builder.Configuration);
// V-02.07: sin AddHsts, UseHsts emite max-age=2592000 (30 dias) y sin
// includeSubDomains. Se sube a un ano e incluye subdominios.
// preload queda fuera A PROPOSITO: la lista de preload de los navegadores
// exige un dominio publico registrable y es practicamente irreversible; esta
// app es on-premise y se instala con hostnames de intranet.
// ExcludedHosts se deja con el default del framework (localhost, 127.0.0.1,
// [::1]) para no fijar HSTS en la maquina del propio servidor.
builder.Services.AddHsts(options =>
{
    options.MaxAge = TimeSpan.FromDays(365);
    options.IncludeSubDomains = true;
    options.Preload = false;
});
ConfigureForwardedHeaders(builder.Services, builder.Configuration);
var dataProtectionBuilder = builder.Services.AddDataProtection()
    .SetApplicationName("AtlasBalance");
var dataProtectionKeysPath = builder.Configuration["DataProtection:KeysPath"];
if (!builder.Environment.IsDevelopment() && string.IsNullOrWhiteSpace(dataProtectionKeysPath))
{
    dataProtectionKeysPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "AtlasBalance",
        "keys");
}

if (string.IsNullOrWhiteSpace(dataProtectionKeysPath) && builder.Environment.IsDevelopment())
{
    dataProtectionKeysPath = Path.Combine(builder.Environment.ContentRootPath, ".dataprotection-keys");
}

if (!string.IsNullOrWhiteSpace(dataProtectionKeysPath))
{
    Directory.CreateDirectory(dataProtectionKeysPath);
    dataProtectionBuilder.PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeysPath));
}

if (!builder.Environment.IsDevelopment() && OperatingSystem.IsWindows())
{
    dataProtectionBuilder.ProtectKeysWithDpapi(protectToLocalMachine: true);
}
builder.Services.AddHttpClient("exchange-rate-api", client =>
{
    client.BaseAddress = new Uri("https://v6.exchangerate-api.com/v6/");
    client.Timeout = TimeSpan.FromSeconds(20);
});
builder.Services.AddHttpClient("watchdog-client", (sp, client) =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    client.BaseAddress = ResolveWatchdogBaseUri(config["WatchdogSettings:BaseUrl"]);
    client.Timeout = TimeSpan.FromSeconds(30);
});
builder.Services.AddHttpClient("google-oauth", client =>
{
    client.BaseAddress = new Uri("https://oauth2.googleapis.com/");
    client.Timeout = TimeSpan.FromSeconds(30);
});
builder.Services.AddHttpClient("google-apis", client =>
{
    client.BaseAddress = new Uri("https://www.googleapis.com/");
    client.Timeout = TimeSpan.FromMinutes(30);
});
var useAiSystemProxy = builder.Configuration.GetValue("Ia:UseSystemProxy", false);
var aiProxyUrl = builder.Configuration["Ia:ProxyUrl"];
var hasExplicitAiProxy = !string.IsNullOrWhiteSpace(aiProxyUrl);
var primaryAiUsesProxy = useAiSystemProxy || hasExplicitAiProxy;
builder.Services.AddHttpClient("openrouter", client =>
{
    client.BaseAddress = new Uri("https://openrouter.ai/api/v1/");
    client.Timeout = TimeSpan.FromSeconds(120);
})
    .ConfigurePrimaryHttpMessageHandler(() => CreateAiHttpHandler(primaryAiUsesProxy, aiProxyUrl));
builder.Services.AddHttpClient("openrouter-fallback", client =>
{
    client.BaseAddress = new Uri("https://openrouter.ai/api/v1/");
    client.Timeout = TimeSpan.FromSeconds(120);
})
    .ConfigurePrimaryHttpMessageHandler(() => CreateAiHttpHandler(useProxy: false, proxyUrl: null));
builder.Services.AddHttpClient("openai", client =>
{
    client.BaseAddress = new Uri("https://api.openai.com/v1/");
    client.Timeout = TimeSpan.FromSeconds(120);
})
    .ConfigurePrimaryHttpMessageHandler(() => CreateAiHttpHandler(primaryAiUsesProxy, aiProxyUrl));
builder.Services.AddHttpClient("openai-fallback", client =>
{
    client.BaseAddress = new Uri("https://api.openai.com/v1/");
    client.Timeout = TimeSpan.FromSeconds(120);
})
    .ConfigurePrimaryHttpMessageHandler(() => CreateAiHttpHandler(useProxy: false, proxyUrl: null));
builder.Services.AddHttpClient("minimax", client =>
{
    client.BaseAddress = new Uri("https://api.minimax.io/v1/");
    client.Timeout = TimeSpan.FromSeconds(120);
})
    .ConfigurePrimaryHttpMessageHandler(() => CreateAiHttpHandler(primaryAiUsesProxy, aiProxyUrl));
builder.Services.AddHttpClient("minimax-fallback", client =>
{
    client.BaseAddress = new Uri("https://api.minimax.io/v1/");
    client.Timeout = TimeSpan.FromSeconds(120);
})
    .ConfigurePrimaryHttpMessageHandler(() => CreateAiHttpHandler(useProxy: false, proxyUrl: null));
// Sin BaseAddress: la URL la aporta el proveedor (tabla) o el admin.
builder.Services.AddHttpClient("ia-generico", client => client.Timeout = TimeSpan.FromSeconds(120))
    .ConfigurePrimaryHttpMessageHandler(() => CreateAiHttpHandler(primaryAiUsesProxy, aiProxyUrl));
builder.Services.AddHttpClient("ia-generico-fallback", client => client.Timeout = TimeSpan.FromSeconds(120))
    .ConfigurePrimaryHttpMessageHandler(() => CreateAiHttpHandler(useProxy: false, proxyUrl: null));
builder.Services.AddHttpClient("openai-auth", client =>
{
    client.BaseAddress = new Uri("https://auth.openai.com/");
    client.Timeout = TimeSpan.FromSeconds(30);
})
    .ConfigurePrimaryHttpMessageHandler(() => CreateAiHttpHandler(primaryAiUsesProxy, aiProxyUrl));

builder.Services.AddHangfire(config => config
    .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
    .UseSimpleAssemblyNameTypeSerializer()
    .UseRecommendedSerializerSettings()
    .UsePostgreSqlStorage(options =>
        options.UseNpgsqlConnection(builder.Configuration.GetConnectionString("DefaultConnection")),
        CreateHangfireStorageOptions()));
builder.Services.AddHangfireServer(options =>
{
    options.WorkerCount = builder.Configuration.GetValue("Database:HangfireWorkerCount", 2);
});

builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower;
        options.JsonSerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
    })
    // V-02-07: el default de [ApiController] devuelve ValidationProblemDetails,
    // que filtra traceId, la url type de rfc7231, tipos .NET y nombres de
    // propiedad C# en PascalCase. Sustituimos por un cuerpo generico y
    // logueamos el detalle real del ModelState en el servidor.
    .ConfigureApiBehaviorOptions(options =>
    {
        options.InvalidModelStateResponseFactory = context =>
        {
            var logger = context.HttpContext.RequestServices
                .GetRequiredService<ILoggerFactory>()
                .CreateLogger("AtlasBalance.API.ModelValidation");
            var invalidFields = string.Join(", ", context.ModelState
                .Where(entry => entry.Value?.Errors.Count > 0)
                .Select(entry => LogScrubber.Scrub(entry.Key)));
            logger.LogWarning("ModelState invalido en {PathSafe} para los campos: {InvalidFields}",
                LogScrubber.Scrub(context.HttpContext.Request.Path.Value),
                invalidFields);

            return new Microsoft.AspNetCore.Mvc.BadRequestObjectResult(new { error = "Los datos enviados no son validos. Revisa el formulario e intentalo de nuevo." });
        };
    });

// V-02.07: se retira el wiring de FluentValidation que V-02.06 anadio por
// MED-23. Nunca llego a existir ni un solo AbstractValidator<T> en el backend,
// asi que registraba un escaneo de assembly que no activaba nada. MED-23 sigue
// cerrado: la validacion real de los DTOs son los DataAnnotations
// ([Required], [MaxLength], [Range]), que es la otra via que el propio hallazgo
// daba por valida. Si algun dia hace falta FluentValidation, se vuelve a anadir
// junto con los validadores, no antes.

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddCors(options =>
    {
        options.AddDefaultPolicy(policy =>
        {
            policy.WithOrigins("http://localhost:5173")
                .AllowAnyHeader()
                .AllowAnyMethod()
                .AllowCredentials();
        });
    });
}

builder.Services.AddSingleton<IClock, SystemClock>();
builder.Services.AddScoped<ICsrfService, CsrfService>();
builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddScoped<IAuditService, AuditService>();
// V-02.07 (observabilidad de seguridad): firma de auditoria y espejo externo.
// Singleton: no tienen estado por peticion y el firmador solo guarda la clave.
builder.Services.AddSingleton<IAuditSigner, AuditSigner>();
builder.Services.AddSingleton<ISecurityEventLog, SecurityEventLog>();
builder.Services.AddScoped<IAuditIntegrityService, AuditIntegrityService>();
builder.Services.Configure<SecurityAlertOptions>(builder.Configuration.GetSection(SecurityAlertOptions.SectionName));
builder.Services.AddScoped<ISecurityAlertService, SecurityAlertService>();
builder.Services.AddScoped<IAlertDispatcher, AlertDispatcher>();
builder.Services.AddScoped<IAppHealthService, AppHealthService>();
// Singleton: los contadores tienen que sobrevivir a la peticion, que es el
// sentido de medir una tasa.
builder.Services.AddSingleton<IRequestMetrics, RequestMetrics>();
builder.Services.AddSingleton<ISlackAlertNotifier, SlackAlertNotifier>();
// Timeout corto: una alerta que no sale en 10s no vale la pena reintentarla en
// caliente; ya quedo registrada en AUDITORIAS y en la notificacion in-app.
builder.Services.AddHttpClient(SlackAlertNotifier.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddScoped<ITiposCambioService, TiposCambioService>();
builder.Services.AddScoped<IDashboardService, DashboardService>();
builder.Services.AddScoped<IImportacionService, ImportacionService>();
builder.Services.AddScoped<IConciliacionService, ConciliacionService>();
builder.Services.AddScoped<IUserAccessService, UserAccessService>();
builder.Services.AddScoped<IEmailService, EmailService>();
builder.Services.AddSingleton<IAccountLockoutNotifier, AccountLockoutNotifier>();
builder.Services.AddScoped<IAlertaService, AlertaService>();
builder.Services.AddScoped<IPlazoFijoService, PlazoFijoService>();
builder.Services.AddScoped<IRevisionService, RevisionService>();
builder.Services.AddScoped<IAtlasAiService, AtlasAiService>();
builder.Services.AddScoped<IIaCatalogoModelos, IaCatalogoModelos>();
builder.Services.AddScoped<IChatGptOAuthService, ChatGptOAuthService>();
builder.Services.AddScoped<IIaConexionService, IaConexionService>();
builder.Services.AddScoped<IFinancialToolsService, FinancialToolsService>();
builder.Services.AddScoped<IIntentPlanner, IntentPlanner>();
builder.Services.AddScoped<ISemanticPlannerClient, SemanticPlannerClient>();
builder.Services.AddScoped<IPlanExecutor, PlanExecutor>();
builder.Services.AddSingleton<IConversationMemory, InMemoryConversationMemory>();
builder.Services.AddSingleton<IDocumentationHelpService>(_ => new DocumentationHelpService(
    builder.Configuration["Documentation:UserPath"]
    ?? Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "..", "..", "..", "..", "Documentacion", "DOCUMENTACION_USUARIO.md"))));
builder.Services.AddScoped<IBackupService, BackupService>();
builder.Services.AddScoped<IBackupConfigurationService, BackupConfigurationService>();
builder.Services.AddScoped<IBackupEncryptionService, BackupEncryptionService>();
builder.Services.AddScoped<IGoogleDriveBackupService, GoogleDriveBackupService>();
builder.Services.AddScoped<IExportacionService, ExportacionService>();
builder.Services.AddScoped<IWatchdogClientService, WatchdogClientService>();
builder.Services.AddScoped<IActualizacionService, ActualizacionService>();
builder.Services.AddScoped<IIntegrationTokenService, IntegrationTokenService>();
builder.Services.AddScoped<IIntegrationAuthorizationService, IntegrationAuthorizationService>();
builder.Services.AddSingleton<IIntegrationRateLimitCleaner, IntegrationRateLimitCleaner>();
builder.Services.AddSingleton<ISecretProtector, DataProtectionSecretProtector>();
builder.Services.AddScoped<SyncTiposCambioJob>();
builder.Services.AddScoped<LimpiezaRefreshTokensJob>();
builder.Services.AddScoped<LimpiezaAuditoriaJob>();
builder.Services.AddScoped<LimpiezaExportacionesJob>();
builder.Services.AddScoped<LimpiezaMfaTrustedDevicesJob>();
builder.Services.AddScoped<LimpiezaImportacionLotesJob>();
builder.Services.AddScoped<BackupSchedulerJob>();
builder.Services.AddScoped<ExportMensualJob>();
builder.Services.AddScoped<PlazoFijoVencimientoJob>();
builder.Services.AddScoped<AutoUpdateJob>();
builder.Services.AddScoped<BackupOperationJob>();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var runtimeConnectionString = app.Configuration.GetConnectionString("DefaultConnection")
        ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection must be configured.");
    var effectiveMigrationConnectionString = ResolveMigrationConnectionString(
        app.Configuration,
        app.Environment,
        runtimeConnectionString);

    var migrationOptions = CreateDbContextOptions(effectiveMigrationConnectionString);
    using (var migrationDb = new AppDbContext(migrationOptions))
    {
        migrationDb.Database.Migrate();
    }

    EnsureRlsContextSecret(effectiveMigrationConnectionString, rlsContextSecret);
    EnsureHangfireStorage(effectiveMigrationConnectionString);
    GrantRuntimeDatabasePrivileges(effectiveMigrationConnectionString, runtimeConnectionString);
    NpgsqlConnection.ClearAllPools();

    // V-03.01 (#4): este AppDbContext si pasa por RlsDbCommandInterceptor (a
    // diferencia de migrationDb, creado a mano sin interceptores) y se ejecuta
    // en el arranque, sin HttpContext. Sin este scope el interceptor denegaria
    // los INSERT/UPDATE del seed bajo el contexto Anonymous().
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    using (AtlasBalance.API.Data.RlsDbCommandInterceptor.SystemContextScope.Enter())
    {
        SeedData.Initialize(db, app.Configuration, app.Environment);
        ProtectExistingConfigurationSecrets(
            db,
            scope.ServiceProvider.GetRequiredService<ISecretProtector>());
    }

    // Configure recurring jobs
    var recurringJobManager = scope.ServiceProvider.GetRequiredService<IRecurringJobManager>();
    recurringJobManager.AddOrUpdate<SyncTiposCambioJob>(
        "sync-tipos-cambio",
        job => job.ExecuteAsync(),
        "0 */12 * * *");

    recurringJobManager.AddOrUpdate<LimpiezaRefreshTokensJob>(
        "limpieza-refresh-tokens",
        job => job.ExecuteAsync(),
        Cron.Daily());

    recurringJobManager.AddOrUpdate<LimpiezaAuditoriaJob>(
        "limpieza-auditoria",
        job => job.ExecuteAsync(),
        "15 3 * * *");

    recurringJobManager.AddOrUpdate<LimpiezaExportacionesJob>(
        "limpieza-exportaciones",
        job => job.ExecuteAsync(),
        Cron.Daily());

    recurringJobManager.AddOrUpdate<LimpiezaMfaTrustedDevicesJob>(
        "limpieza-mfa-trusted-devices",
        job => job.ExecuteAsync(),
        Cron.Daily());

    recurringJobManager.AddOrUpdate<LimpiezaImportacionLotesJob>(
        "limpieza-importacion-lotes",
        job => job.ExecuteAsync(),
        Cron.Daily());

    // V-03.03: el job "backup-weekly" ya no existe en codigo (lo sustituye
    // "backup-scheduler"); esta linea solo lo borra de las instalaciones
    // antiguas que aun lo tengan registrado en Hangfire.
    recurringJobManager.RemoveIfExists("backup-weekly");
    recurringJobManager.AddOrUpdate<BackupSchedulerJob>(
        "backup-scheduler",
        job => job.ExecuteAsync(),
        "*/15 * * * *");

    recurringJobManager.AddOrUpdate<ExportMensualJob>(
        "export-mensual",
        job => job.ExecuteAsync(),
        "0 1 1 * *");

    recurringJobManager.AddOrUpdate<PlazoFijoVencimientoJob>(
        "plazo-fijo-vencimientos",
        job => job.ExecuteAsync(),
        Cron.Daily());

    recurringJobManager.AddOrUpdate<AutoUpdateJob>(
        "auto-update-github-release",
        job => job.ExecuteAsync(),
        "17 * * * *");

    // V-02.07: la cadencia se deriva de la ventana de las reglas para que las
    // ventanas se encadenen sin huecos. Si el operador cambia VentanaMinutos, el
    // cron se ajusta solo en el siguiente arranque.
    var ventanaAlertas = Math.Clamp(
        app.Configuration.GetValue($"{SecurityAlertOptions.SectionName}:VentanaMinutos", 5),
        1,
        59);
    recurringJobManager.AddOrUpdate<SecurityAlertJob>(
        "alertas-seguridad",
        job => job.ExecuteAsync(),
        $"*/{ventanaAlertas} * * * *");

    // A las 4:05, despues de la purga de auditoria de las 3:15: si la purga
    // dejara huecos indebidos, se detectan en la misma madrugada.
    recurringJobManager.AddOrUpdate<VerificacionIntegridadAuditoriaJob>(
        "verificacion-integridad-auditoria",
        job => job.ExecuteAsync(),
        "5 4 * * *");

    // Cada 5 minutos, la misma ventana que compara.
    recurringJobManager.AddOrUpdate<HealthAlertJob>(
        "alertas-salud",
        job => job.ExecuteAsync(),
        "*/5 * * * *");
}

app.UseForwardedHeaders();

// V-02.07: lo mas afuera posible del pipeline, para medir el tiempo real que ve
// el cliente y para que los 500 que produce UseExceptionHandler cuenten como
// errores en la tasa.
app.UseMiddleware<RequestMetricsMiddleware>();

// SEC V-02.09: redireccion 308 a HTTPS consciente de proxy. Va detras de
// UseForwardedHeaders (necesita el Scheme ya resuelto desde X-Forwarded-Proto)
// y delante de todo lo demas, para que ni estaticos ni API se sirvan por HTTP.
app.UseMiddleware<HttpsRedirectionMiddleware>();

app.UseExceptionHandler(errorApp =>
{
    errorApp.Run(async context =>
    {
        var feature = context.Features.Get<IExceptionHandlerFeature>();
        if (feature?.Error is not null)
        {
            var logger = context.RequestServices
                .GetRequiredService<ILoggerFactory>()
                .CreateLogger("AtlasBalance.API.UnhandledException");
            logger.LogError(feature.Error, "Unhandled API exception on {PathSafe}", LogScrubber.Scrub(context.Request.Path.Value));
        }

        if (feature?.Error is TipoCambioMissingException missingRate)
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsJsonAsync(new { error = missingRate.Message });
            return;
        }

        // Conflicto de concurrencia optimista (token xmin): otro usuario modifico
        // el registro entre la lectura y el guardado. Se devuelve 409 para que el
        // frontend recargue el dato en vez de reintentar a ciegas (evita lost updates).
        if (feature?.Error is DbUpdateConcurrencyException)
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsJsonAsync(new
            {
                error = "El registro fue modificado por otro usuario. Recarga los datos y vuelve a intentarlo.",
                code = "concurrency_conflict"
            });
            return;
        }

        // V-02-07: BadHttpRequestException (p.ej. body demasiado grande) traia su
        // propio StatusCode y caia en el 500 generico de abajo, lo que es
        // enganoso. Message no se expone porque puede llevar detalle tecnico
        // del limite y del parseo.
        if (feature?.Error is Microsoft.AspNetCore.Http.BadHttpRequestException badRequest)
        {
            context.Response.StatusCode = badRequest.StatusCode;
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsJsonAsync(new { error = "La solicitud no pudo ser procesada." });
            return;
        }

        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsJsonAsync(new { error = "Error interno del servidor." });
    });
});

app.UseSerilogRequestLogging();

if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        var headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "SAMEORIGIN";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=()";
        headers["Cross-Origin-Opener-Policy"] = "same-origin";
        // V-02-05 (LOW-BE-3): Cross-Origin-Resource-Policy same-origin para limitar
        // quien puede embeber recursos de la API.
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        // V-02-05 (LOW-BE-1): quitar Server header que Kestrel envia por defecto.
        headers.Remove("Server");

        // S-18: los datos de la API (saldos, extractos) no se cachean. Los
        // estaticos de wwwroot no se tocan.
        SecurityResponseHeaders.ApplyCacheControl(context);

        var connectSrc = app.Environment.IsDevelopment()
            ? "'self' http://localhost:5173 http://localhost:5002 https://localhost:5000 http://localhost:5000"
            : "'self'";

        // V-02-05 (LOW-BE-2): upgrade-insecure-requests en produccion para forzar HTTPS.
        // V-02.07: se retira block-all-mixed-content. Quedo fuera de CSP nivel 3, los
        // navegadores actuales lo ignoran y Chrome lo reporta como directiva obsoleta
        // en consola. upgrade-insecure-requests ya cubre el caso.
        var cspUpgrade = app.Environment.IsDevelopment() ? string.Empty : "upgrade-insecure-requests; ";

        headers["Content-Security-Policy"] =
            "default-src 'self'; " +
            "base-uri 'self'; " +
            $"connect-src {connectSrc}; " +
            "font-src 'self' data:; " +
            "form-action 'self'; " +
            "frame-ancestors 'self'; " +
            "img-src 'self' data: blob:; " +
            "object-src 'none'; " +
            "script-src 'self'; " +
            // V-03.02 (M-4): sin 'unsafe-inline'. React aplica style={{}} por CSSOM,
            // que la CSP no bloquea; verificado sin violaciones en 24 rutas (ver
            // AUDITORIA_CHECKLIST_SEGURIDAD_RENDIMIENTO_2026-11-16.md). Si una libreria
            // futura inyecta <style> o setAttribute('style'), aparecera como violacion CSP.
            "style-src 'self'; " +
            cspUpgrade;

        return Task.CompletedTask;
    });

    await next();
});

if (app.Environment.IsDevelopment())
{
    app.UseCors();
}

app.UseDefaultFiles();

var staticFileOptions = new StaticFileOptions();
staticFileOptions.OnPrepareResponse = ctx =>
{
    if (ctx.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
        ctx.File.Name.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ||
        ctx.File.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
    {
        ctx.Context.Response.ContentType = ctx.Context.Response.ContentType + "; charset=utf-8";
    }

    // BUG-COLUMNAS (V-02-04): sin cabeceras de cache el navegador podia
    // reutilizar un index.html viejo tras un rebuild y seguir cargando
    // bundles antiguos. El html nunca se cachea; los assets con hash si.
    if (ctx.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
    {
        ctx.Context.Response.Headers.CacheControl = "no-cache, must-revalidate";
    }
    else if (ctx.Context.Request.Path.StartsWithSegments("/assets"))
    {
        ctx.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
    }
};
app.UseStaticFiles(staticFileOptions);
app.UseMiddleware<IntegrationAuthMiddleware>();

app.UseAuthentication();
// V-02.07: despues de UseAuthentication para tener context.User resuelto, y
// envolviendo todo lo que viene despues (autorizacion, CSRF y los controladores)
// para capturar cualquier 401/403 venga de donde venga.
app.UseMiddleware<SecurityAuditMiddleware>();
// Despues de UseAuthentication a proposito: las politicas de lectura/escritura
// particionan por userId y necesitan los claims ya resueltos. Las rutas anonimas
// (login, telemetria) siguen pasando por aqui y particionan por IP.
app.UseRateLimiter();
app.UseMiddleware<UserStateMiddleware>();
app.UseAuthorization();
app.UseMiddleware<PrimerLoginMiddleware>();
app.UseMiddleware<CsrfMiddleware>();

app.MapControllers();

if (app.Environment.IsDevelopment())
{
    app.MapHangfireDashboard("/hangfire");
}

app.MapGet("/api/health", () => Results.Ok(HealthProbeResponses.Liveness()))
    .AllowAnonymous()
    .DisableRateLimiting();

// V-02.08: dos niveles adicionales de health check para distinguir el
// "el proceso responde" del "el sistema esta sano" y del "el RLS funciona".
// El incidente V-02.07 demostro que `/api/health` 200 con login 500 pasa
// en silencio: el smoke post-instalacion y el actualizador deben golpear
// `/api/health/functional` antes de declarar OK.
//
//  - /api/health           -> liveness. Responde 200 si el proceso responde.
//  - /api/health/ready     -> readiness. Ejecuta AppHealthService.ComprobarAsync
//                              (BD, disco, pool de conexiones). 200 si sano.
//  - /api/health/functional -> functional readiness. Verifica que el contexto
//                              RLS esta firmado y que un INSERT firmado en
//                              AUDITORIAS funciona con el rol runtime. 200 si
//                              pasa; 503 si falla. Pensado para instalador
//                              y actualizador: antes de declarar OK, cerrar
//                              el bucle que dejo al cliente V-02.07 con
//                              "health 200" y login roto.
app.MapGet("/api/health/ready", async (
    [FromServices] IAppHealthService health,
    CancellationToken cancellationToken) =>
{
    var salud = await health.ComprobarAsync(cancellationToken);
    return salud.Estado == EstadoSalud.NoSano
        ? Results.Json(HealthProbeResponses.Readiness(salud), statusCode: StatusCodes.Status503ServiceUnavailable)
        : Results.Ok(HealthProbeResponses.Readiness(salud));
}).AllowAnonymous();

app.MapGet("/api/health/functional", async (
    [FromServices] AtlasBalance.API.Data.AppDbContext dbContext,
    [FromServices] ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    // El RlsDbCommandInterceptor publica el contexto via set_config() antes
    // de cada comando. Por eso basta con evaluar atlas_security.context_is_valid()
    // y luego hacer un INSERT firmado en AUDITORIAS con ROLLBACK: si la policy
    // RLS no permite el INSERT con el contexto actual, obtendremos un 42501.
    var configValido = false;
    var insertOk = false;
    try
    {
        var result = await dbContext.Database
            .SqlQueryRaw<ContextoRlsValidoDto>(
                "SELECT atlas_security.context_is_valid() AS \"Value\"")
            .ToListAsync(cancellationToken);
        configValido = result.Count > 0 && result[0].Value;
        if (!configValido)
        {
            logger.LogWarning(
                "atlas_security.context_is_valid() devolvio false: el secreto RLS no esta alineado o la policy no esta desplegada");
        }
    }
    catch (Exception ex)
    {
        logger.LogWarning(ex, "No se pudo evaluar atlas_security.context_is_valid()");
    }

    if (configValido)
    {
        try
        {
            // La policy auditorias_insert (20260501120000_EnableRowLevelSecurity)
            // solo admite INSERT bajo contexto admin/system, auth-flow o usuario
            // autenticado. `/api/health/functional` es anonimo (lo golpean el
            // instalador y el actualizador antes de haber iniciado sesion), asi
            // que RlsDbCommandInterceptor publicaba el contexto "anonymous" y el
            // INSERT lanzaba 42501 siempre, dejando el endpoint en 503
            // permanente y revirtiendo actualizaciones de produccion validas.
            //
            // La sonda es trabajo que el servidor hace en su propio nombre, no
            // en nombre del llamante, asi que se ejecuta bajo SystemContextScope
            // y es el interceptor quien firma el contexto: aqui no se duplica la
            // criptografia de firma. El SQL es fijo, no lleva entrada externa y
            // la transaccion se revierte siempre, asi que no persiste nada.
            using (AtlasBalance.API.Data.RlsDbCommandInterceptor.SystemContextScope.Enter())
            {
                await using var probeTx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
                await dbContext.Database.ExecuteSqlRawAsync(
                    @"INSERT INTO ""AUDITORIAS""
                        (id, tipo_accion, entidad_tipo, origen, ""timestamp"", detalles_json)
                      VALUES
                        (gen_random_uuid(), 'HEALTH_PROBE', 'SISTEMA', 'HEALTH', now(), NULL::json)",
                    cancellationToken);
                await probeTx.RollbackAsync(cancellationToken);
            }

            insertOk = true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "No se pudo ejecutar el INSERT firmado de smoke en AUDITORIAS");
        }
    }

    return configValido && insertOk
        ? Results.Ok(HealthProbeResponses.Functional(configValido, insertOk))
        : Results.Json(
            HealthProbeResponses.Functional(configValido, insertOk),
            statusCode: StatusCodes.Status503ServiceUnavailable);
}).AllowAnonymous();

app.MapFallback("/api/{**catchAll}", () => Results.NotFound(new { error = "Endpoint no encontrado" })).AllowAnonymous();
app.MapFallbackToFile("index.html", staticFileOptions).AllowAnonymous();

app.Run();

static void RejectUnsafeProductionSecret(string key, string? value, int minimumLength, params string[] forbiddenValues)
{
    if (string.IsNullOrWhiteSpace(value))
    {
        throw new InvalidOperationException($"{key} must be configured with a non-default secret outside Development.");
    }

    var trimmed = value.Trim();
    var isKnownDefault = forbiddenValues.Any(forbiddenValue =>
        string.Equals(trimmed, forbiddenValue, StringComparison.Ordinal));

    if (trimmed.Length < minimumLength || isKnownDefault || LooksLikePlaceholder(trimmed))
    {
        throw new InvalidOperationException($"{key} must be configured with a non-default secret outside Development.");
    }
}

static string ResolveJwtSecret(IConfiguration configuration, IHostEnvironment environment)
{
    var configured = configuration["JwtSettings:Secret"];
    if (!string.IsNullOrWhiteSpace(configured))
    {
        return configured;
    }

    if (!environment.IsDevelopment())
    {
        throw new InvalidOperationException("JwtSettings:Secret must be configured outside Development.");
    }

    var generated = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    configuration["JwtSettings:Secret"] = generated;
    return generated;
}

// V-02-06 (RLS-SEC-01): resolucion unica del secreto RLS, antes separada
// entre Program.cs y el interceptor. Ahora el secreto saneado se inyecta al
// interceptor via DI para evitar la inconsistencia que permitia arrancar
// con un secreto en blanco o solo espacios y obtener firmas vacias.
static string ResolveRlsContextSecret(IConfiguration configuration, IHostEnvironment environment, string jwtSecret)
{
    var configured = configuration["Security:RlsContextSecret"];
    var trimmed = configured?.Trim();

    if (!string.IsNullOrEmpty(trimmed))
    {
        if (environment.IsDevelopment())
        {
            return trimmed;
        }

        // Reutilizamos la misma politica fail-closed que Production ya exige
        // para JWT y Watchdog: longitud minima 32 y rechazo de placeholders.
        RejectUnsafeProductionSecret(
            "Security:RlsContextSecret",
            trimmed,
            32);
        if (string.Equals(trimmed, jwtSecret, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Security:RlsContextSecret debe ser distinto de JwtSettings:Secret fuera de Development. " +
                "Comprometer el secreto JWT no debe permitir forjar contextos RLS.");
        }
        return trimmed;
    }

    if (environment.IsDevelopment())
    {
        // Mantenemos el fallback al JWT solo en dev para no romper `dotnet
        // run` cuando el operador aun no ha generado su appsettings propio.
        return jwtSecret;
    }

    throw new InvalidOperationException(
        "Security:RlsContextSecret debe estar configurado fuera de Development. " +
        "Genera una clave aleatoria de al menos 32 caracteres y distinala de JwtSettings:Secret. " +
        "Si necesitas migrar una instalacion existente, Actualizar-AtlasBalance.ps1 puede generarla.");
}

// V-02.07: clave HMAC con la que se firma cada fila de AUDITORIAS. Misma
// politica que ResolveRlsContextSecret: en Development se tolera el fallback al
// secreto JWT para no romper `dotnet run`; fuera de Development se exige clave
// propia de 32+ caracteres y distinta del JWT.
//
// Rotarla invalida la verificacion de las filas ya firmadas: /api/auditoria/
// integridad las reportara como no verificables, no como manipuladas.
static string ResolveAuditSigningKey(IConfiguration configuration, IHostEnvironment environment, string jwtSecret)
{
    var trimmed = configuration["Security:AuditSigningKey"]?.Trim();

    if (!string.IsNullOrEmpty(trimmed))
    {
        if (environment.IsDevelopment())
        {
            return trimmed;
        }

        RejectUnsafeProductionSecret(
            "Security:AuditSigningKey",
            trimmed,
            32);
        if (string.Equals(trimmed, jwtSecret, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Security:AuditSigningKey debe ser distinto de JwtSettings:Secret fuera de Development. " +
                "Si coinciden, comprometer el JWT permite forjar filas de auditoria con firma valida.");
        }
        return trimmed;
    }

    if (environment.IsDevelopment())
    {
        return jwtSecret;
    }

    throw new InvalidOperationException(
        "Security:AuditSigningKey debe estar configurado fuera de Development. " +
        "Genera una clave aleatoria de al menos 32 caracteres, distinta de JwtSettings:Secret y de " +
        "Security:RlsContextSecret, y guardala fuera de la base de datos: si vive en la misma BD que " +
        "AUDITORIAS, quien compromete la BD puede refirmar las filas que altere.");
}

// V-03.03: la logica vive en ForwardedHeadersSetup para poder testearla; aqui
// solo se registra el Configure de opciones.
static void ConfigureForwardedHeaders(IServiceCollection services, IConfiguration configuration)
{
    services.Configure<ForwardedHeadersOptions>(options => ForwardedHeadersSetup.ConfigureForwardedHeadersOptions(options, configuration));
}

static SocketsHttpHandler CreateAiHttpHandler(bool useProxy, string? proxyUrl)
{
    var handler = new SocketsHttpHandler
    {
        UseProxy = useProxy,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        // Un redirect reenviaria la clave de IA al host de destino.
        AllowAutoRedirect = false
    };

    if (!useProxy)
    {
        return handler;
    }

    handler.Proxy = CreateAiProxy(proxyUrl);
    handler.DefaultProxyCredentials = CredentialCache.DefaultCredentials;
    return handler;
}

static IWebProxy CreateAiProxy(string? proxyUrl)
{
    if (string.IsNullOrWhiteSpace(proxyUrl))
    {
        return WebRequest.GetSystemWebProxy();
    }

    if (!Uri.TryCreate(proxyUrl.Trim(), UriKind.Absolute, out var proxyUri))
    {
        throw new InvalidOperationException("Ia:ProxyUrl debe ser una URL absoluta de proxy.");
    }

    return new WebProxy(proxyUri, true)
    {
        Credentials = CredentialCache.DefaultCredentials
    };
}

static Uri ResolveWatchdogBaseUri(string? configuredBaseUrl)
{
    var rawBaseUrl = string.IsNullOrWhiteSpace(configuredBaseUrl)
        ? "http://localhost:5001"
        : configuredBaseUrl.Trim();

    if (!Uri.TryCreate(rawBaseUrl, UriKind.Absolute, out var uri) ||
        uri.Scheme is not ("http" or "https") ||
        !IsLoopbackHost(uri.Host))
    {
        throw new InvalidOperationException("WatchdogSettings:BaseUrl debe apuntar a localhost/loopback.");
    }

    return uri;
}

static bool IsLoopbackHost(string host)
{
    if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
    {
        return true;
    }

    return IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);
}

static DbContextOptions<AppDbContext> CreateDbContextOptions(string connectionString) =>
    new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql(connectionString)
        .UseSnakeCaseNamingConvention()
        .Options;

static PostgreSqlStorageOptions CreateHangfireStorageOptions() =>
    new()
    {
        PrepareSchemaIfNecessary = true,
        StartupConnectionMaxRetries = 3
    };

static void EnsureHangfireStorage(string connectionString)
{
    var storage = new PostgreSqlStorage(
        connectionString,
        connectionSetup: null,
        options: CreateHangfireStorageOptions());
    using var connection = storage.GetConnection();
}

static string ResolveMigrationConnectionString(
    IConfiguration configuration,
    IWebHostEnvironment environment,
    string runtimeConnectionString)
{
    var configuredMigrationConnection = configuration.GetConnectionString("MigrationConnection");
    if (!string.IsNullOrWhiteSpace(configuredMigrationConnection))
    {
        return configuredMigrationConnection;
    }

    // V-02-06 (BACKUP-02): en produccion exigimos una MigrationConnection
    // explicita para que migraciones, semilla del secreto RLS y concesiones
    // de privilegios usen el rol owner. Caer al runtime deja al usuario
    // app_user manejando migraciones, lo que ya ha provocado errores de
    // "permission denied for table __EFMigrationsHistory" en instalaciones
    // legacy. El actualizador es responsable de regenerar esta cadena en
    // upgrades antes de llegar aqui.
    if (!environment.IsDevelopment())
    {
        throw new InvalidOperationException(
            "ConnectionStrings:MigrationConnection es obligatorio fuera de Development. " +
            "Configuralo con un usuario owner (atlas_balance_owner) y una password dedicada. " +
            "Si vienes de una version anterior, Actualizar-AtlasBalance.ps1 puede regenerarlo.");
    }

    var runtimeBuilder = new NpgsqlConnectionStringBuilder(runtimeConnectionString);
    if (!IsKnownRuntimeDatabaseUser(runtimeBuilder.Username))
    {
        return runtimeConnectionString;
    }

    var ownerPassword =
        FirstNonWhiteSpace(
            Environment.GetEnvironmentVariable("ATLAS_BALANCE_POSTGRES_OWNER_PASSWORD"),
            ReadDevelopmentEnvValue(environment.ContentRootPath, "ATLAS_BALANCE_POSTGRES_OWNER_PASSWORD"),
            Environment.GetEnvironmentVariable("ATLAS_BALANCE_POSTGRES_PASSWORD"),
            ReadDevelopmentEnvValue(environment.ContentRootPath, "ATLAS_BALANCE_POSTGRES_PASSWORD"),
            runtimeBuilder.Password)
        ?? runtimeBuilder.Password;

    var ownerBuilder = new NpgsqlConnectionStringBuilder(runtimeConnectionString)
    {
        Username = "atlas_owner",
        Password = ownerPassword
    };

    return ownerBuilder.ConnectionString;
}

static bool IsKnownRuntimeDatabaseUser(string? username) =>
    string.Equals(username, "app_user", StringComparison.OrdinalIgnoreCase) ||
    string.Equals(username, "atlas_balance_app", StringComparison.OrdinalIgnoreCase);

static string? FirstNonWhiteSpace(params string?[] values) =>
    values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

static string? ReadDevelopmentEnvValue(string contentRootPath, string key)
{
    var directory = new DirectoryInfo(contentRootPath);
    for (var depth = 0; directory is not null && depth < 6; depth++, directory = directory.Parent)
    {
        var envPath = Path.Combine(directory.FullName, ".env");
        if (!File.Exists(envPath))
        {
            continue;
        }

        foreach (var rawLine in File.ReadLines(envPath))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var equalsIndex = line.IndexOf('=');
            if (equalsIndex <= 0)
            {
                continue;
            }

            var currentKey = line[..equalsIndex].Trim();
            if (!string.Equals(currentKey, key, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return line[(equalsIndex + 1)..].Trim().Trim('"');
        }
    }

    return null;
}

// El JIT de PostgreSQL compila cada consulta que estima cara. Las policies RLS
// inflan esa estimacion y la compilacion costaba mas que la propia consulta
// (hasta 1,3 s). Si la cadena ya trae Options, manda lo que diga el operador.
static string? SinJit(string? connectionString)
{
    if (string.IsNullOrWhiteSpace(connectionString))
    {
        return connectionString;
    }

    var connectionBuilder = new NpgsqlConnectionStringBuilder(connectionString);
    if (string.IsNullOrWhiteSpace(connectionBuilder.Options))
    {
        connectionBuilder.Options = "-c jit=off";
    }

    return connectionBuilder.ConnectionString;
}

static void EnsureRlsContextSecret(string connectionString, string secret)
{
    using var connection = new NpgsqlConnection(connectionString);
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
        CREATE SCHEMA IF NOT EXISTS atlas_security;
        CREATE EXTENSION IF NOT EXISTS pgcrypto;
        CREATE TABLE IF NOT EXISTS atlas_security.rls_context_secret (
            id boolean PRIMARY KEY DEFAULT true CHECK (id),
            secret text NOT NULL,
            updated_at timestamp with time zone NOT NULL DEFAULT now()
        );
        INSERT INTO atlas_security.rls_context_secret (id, secret, updated_at)
        VALUES (true, @secret, now())
        ON CONFLICT (id) DO UPDATE
        SET secret = EXCLUDED.secret,
            updated_at = now();
        REVOKE ALL ON TABLE atlas_security.rls_context_secret FROM PUBLIC;
        """;
    command.Parameters.AddWithValue("secret", secret);
    command.ExecuteNonQuery();
}

static void GrantRuntimeDatabasePrivileges(string migrationConnectionString, string runtimeConnectionString)
{
    var migrationBuilder = new NpgsqlConnectionStringBuilder(migrationConnectionString);
    var runtimeBuilder = new NpgsqlConnectionStringBuilder(runtimeConnectionString);
    if (string.Equals(migrationBuilder.Username, runtimeBuilder.Username, StringComparison.OrdinalIgnoreCase))
    {
        return;
    }

    if (string.IsNullOrWhiteSpace(runtimeBuilder.Username))
    {
        throw new InvalidOperationException("Runtime database username is required for RLS grants.");
    }

    var databaseName = string.IsNullOrWhiteSpace(migrationBuilder.Database)
        ? runtimeBuilder.Database
        : migrationBuilder.Database;
    if (string.IsNullOrWhiteSpace(databaseName))
    {
        throw new InvalidOperationException("Database name is required for RLS grants.");
    }

    var runtimeRole = QuotePostgresIdentifier(runtimeBuilder.Username);
    using var connection = new NpgsqlConnection(migrationConnectionString);
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = $$"""
        GRANT CONNECT ON DATABASE {{QuotePostgresIdentifier(databaseName)}} TO {{runtimeRole}};
        GRANT USAGE ON SCHEMA public TO {{runtimeRole}};
        GRANT USAGE ON SCHEMA atlas_security TO {{runtimeRole}};
        GRANT USAGE ON SCHEMA hangfire TO {{runtimeRole}};
        GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO {{runtimeRole}};
        GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA hangfire TO {{runtimeRole}};
        GRANT USAGE, SELECT, UPDATE ON ALL SEQUENCES IN SCHEMA public TO {{runtimeRole}};
        GRANT USAGE, SELECT, UPDATE ON ALL SEQUENCES IN SCHEMA hangfire TO {{runtimeRole}};
        GRANT EXECUTE ON ALL FUNCTIONS IN SCHEMA atlas_security TO {{runtimeRole}};
        REVOKE ALL ON TABLE atlas_security.rls_context_secret FROM {{runtimeRole}};

        -- V-02.07: AUDITORIAS es append-only tambien a nivel de privilegios.
        -- El GRANT de arriba es un blanket sobre todas las tablas del esquema, y
        -- sin este REVOKE el rol de la aplicacion podria modificar o borrar su
        -- propio rastro. Aqui la separacion de roles si da prevencion real y no
        -- solo deteccion: el rol de runtime no es el propietario de la tabla,
        -- asi que no puede volver a concederse el privilegio, ni quitar el
        -- trigger, ni alterar la tabla.
        --
        -- La purga por retencion sigue funcionando porque va por
        -- atlas_security.purgar_auditorias(), que es SECURITY DEFINER y por
        -- tanto se ejecuta con los privilegios del propietario.
        REVOKE UPDATE, DELETE, TRUNCATE ON TABLE "AUDITORIAS" FROM {{runtimeRole}};
        REVOKE UPDATE, DELETE, TRUNCATE ON TABLE "AUDITORIA_INTEGRACIONES" FROM {{runtimeRole}};
        """;
    command.ExecuteNonQuery();
}

static string QuotePostgresIdentifier(string value) =>
    "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

static bool LooksLikePlaceholder(string value)
{
    var lower = value.ToLowerInvariant();
    return lower.Contains("dev-", StringComparison.Ordinal) ||
           lower.Contains("dev_", StringComparison.Ordinal) ||
           lower.Contains("change", StringComparison.Ordinal) ||
           lower.Contains("cambiar", StringComparison.Ordinal) ||
           lower.Contains("generar", StringComparison.Ordinal) ||
           lower.Contains("placeholder", StringComparison.Ordinal) ||
           lower.Contains("aqui", StringComparison.Ordinal);
}

static void RejectUnsafeAllowedHosts(string? allowedHosts)
{
    if (string.IsNullOrWhiteSpace(allowedHosts))
    {
        throw new InvalidOperationException("AllowedHosts must be configured outside Development.");
    }

    var hosts = allowedHosts.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    if (hosts.Length == 0 ||
        hosts.Any(host => host.Contains('*', StringComparison.Ordinal) || LooksLikePlaceholder(host)))
    {
        throw new InvalidOperationException("AllowedHosts must list explicit host names outside Development.");
    }
}

static void AddExternalDevelopmentSecrets(IConfigurationBuilder configuration, IWebHostEnvironment environment, string fileName)
{
    if (!environment.IsDevelopment())
    {
        return;
    }

    var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    if (string.IsNullOrWhiteSpace(appData))
    {
        return;
    }

    var path = Path.Combine(appData, "AtlasBalance", "dev-secrets", fileName);
    configuration.AddJsonFile(path, optional: true, reloadOnChange: true);
}

static void ProtectExistingConfigurationSecrets(AppDbContext dbContext, ISecretProtector secretProtector)
{
    var secretKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "smtp_password",
        "exchange_rate_api_key",
        "openrouter_api_key",
        "openai_api_key",
        "minimax_api_key",
        "google_drive_oauth_client_secret",
        "backup_cloud_encryption_key",
        "github_update_token"
    };

    var changed = false;
    foreach (var item in dbContext.Configuraciones.Where(c => secretKeys.Contains(c.Clave)))
    {
        if (!item.EsSecreto)
        {
            item.EsSecreto = true;
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(item.Valor) || secretProtector.IsProtected(item.Valor))
        {
            continue;
        }

        item.Valor = secretProtector.ProtectForStorage(item.Valor);
        item.FechaModificacion = DateTime.UtcNow;
        changed = true;
    }

    // V-03.04: la migracion traslada las claves de IA tal cual. Si venian en claro
    // de una version muy antigua, se cifran aqui, igual que las de arriba.
    foreach (var conexion in dbContext.IaConexiones)
    {
        if (string.IsNullOrWhiteSpace(conexion.CredencialProtegida) || secretProtector.IsProtected(conexion.CredencialProtegida))
        {
            continue;
        }

        conexion.CredencialProtegida = secretProtector.ProtectForStorage(conexion.CredencialProtegida);
        changed = true;
    }

    if (changed)
    {
        dbContext.SaveChanges();
    }
}
