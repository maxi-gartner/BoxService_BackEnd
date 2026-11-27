using System.Text;
using Microsoft.AspNetCore.Identity;
using BoxService_BackEnd.Auth;
using BoxService_BackEnd.Api;
using BoxService_BackEnd.Data;
using BoxService_BackEnd.Database;
using BoxService_BackEnd.DTOs;
using BoxService_BackEnd.Middlewares;
using BoxService_BackEnd.Models;
using BoxService_BackEnd.Repositories;
using BoxService_BackEnd.Services;
using BoxService_BackEnd.Services.Abstractions;
using BoxService_BackEnd.Storage;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Tokens;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

// dotnet run -- hash-password "la-contraseña": imprime el hash para pegar
// en Jwt:Users (local) o cargar como Jwt__Users__N__PasswordHash (Render).
// No levanta el servidor. El README la documentaba pero se había perdido
// en un merge — el setup de secretos de Render la necesita para generar
// los 3 hashes de las cuentas demo.
if (args.Length == 2 && args[0] == "hash-password")
{
    Console.WriteLine(new PasswordHasher<AuthUser>().HashPassword(new AuthUser(), args[1]));
    return;
}

// dotnet run -- migrate: aplica Database/migrations/*.sql contra la base de
// appsettings.json y termina, sin levantar el servidor web. Cada archivo usa
// CREATE TABLE/INDEX IF NOT EXISTS (o ALTER ... IF NOT EXISTS), así que
// correrlo de nuevo sobre una base que ya tiene las tablas no rompe nada:
// las migraciones ya aplicadas se saltean sin error.
if (args.Length > 0 && args[0] == "migrate")
{
    var migrateConnectionString = builder.Configuration.GetConnectionString("DefaultConnection")
        ?? Environment.GetEnvironmentVariable("BOXSERVICE_CONNECTION_STRING")
        ?? throw new InvalidOperationException("No hay connection string configurada.");
    await DatabaseSetup.SetupAsync(migrateConnectionString);
    return;
}

builder.Services.Configure<Microsoft.AspNetCore.Routing.RouteHandlerOptions>(options =>
    options.ThrowOnBadRequest = false);

// Por defecto ASP.NET Core loguea en nivel Info cada request completo
// (6 líneas por pedido: "Request starting", "Executing endpoint",
// "Setting status code", "Writing value", "Executed endpoint", "Request
// finished") — contra /health, que Render pinguea cada pocos segundos en
// 2 servicios, eso ahoga cualquier log real (como el LogWarning de
// PortalAuthService cuando Google rechaza un token). Subir el piso de
// Microsoft.AspNetCore a Warning saca esos 6 logs por request de en
// medio, sin tocar ningún Warning/Error — que es justo lo que importa ver.
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

// PORT solo la setea Render (u otro PaaS similar) — si está, escuchamos en
// 0.0.0.0:$PORT porque el health check le pega desde afuera del contenedor.
// Sin PORT (dev local) seguimos en localhost:5001 como siempre: bindear
// 0.0.0.0 en Windows dispara el prompt del Firewall en cada arranque, y en
// máquinas de laburo con permisos restringidos ni se puede aceptar.
var renderPort = Environment.GetEnvironmentVariable("PORT");
builder.WebHost.UseUrls(renderPort is not null ? $"http://0.0.0.0:{renderPort}" : "http://localhost:5001");

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
});

var authOptions = builder.Configuration.GetSection("Jwt").Get<AuthOptions>()
    ?? throw new InvalidOperationException("No hay configuración Jwt.");

if (string.IsNullOrWhiteSpace(authOptions.Key) || Encoding.UTF8.GetByteCount(authOptions.Key) < 32)
{
    throw new InvalidOperationException("Jwt:Key debe tener al menos 32 bytes.");
}

builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection("Jwt"));
builder.Services.Configure<SmtpOptions>(builder.Configuration.GetSection("Email"));
builder.Services.Configure<PasswordResetOptions>(builder.Configuration.GetSection("PasswordReset"));
// Scoped, no Singleton: AuthService ahora depende de UserRepository
// (consulta la tabla "usuarios"), y un singleton no puede depender de un
// servicio scoped.
builder.Services.AddScoped<AuthService>();
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;
        options.Events = new JwtBearerEvents { OnTokenValidated = SessionValidation.Validate };
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = authOptions.Issuer,
            ValidateAudience = true,
            ValidAudience = authOptions.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(authOptions.Key)),
            ValidateLifetime = true,
            NameClaimType = "name",
            RoleClaimType = "role",
            ClockSkew = TimeSpan.FromSeconds(30),
        };
    });
builder.Services.AddAuthorization();
builder.Services.AddRateLimiter(options =>
{
    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        await context.HttpContext.Response.WriteAsJsonAsync(
            ApiEnvelope<object>.Fail(429, "Demasiadas solicitudes. Intentá nuevamente más tarde."),
            cancellationToken);
    };

    options.AddPolicy("login", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(5),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));
    options.AddPolicy("password-recovery", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(15),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));
    options.AddPolicy("portal-login", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(5),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));
});

// Render: Cors__AllowedOrigin debe ser el origen real del frontend.
// El comando de setup no inicia HTTP y no necesita configuración CORS.
var allowedOrigin = builder.Configuration["Cors:AllowedOrigin"];
if (builder.Environment.IsProduction() && !args.Contains("--setup-db", StringComparer.OrdinalIgnoreCase))
{
    if (string.IsNullOrWhiteSpace(allowedOrigin)
        || allowedOrigin.Contains('*')
        || allowedOrigin.Any(char.IsWhiteSpace)
        || !Uri.TryCreate(allowedOrigin, UriKind.Absolute, out var origin)
        || !origin.IsWellFormedOriginalString()
        || origin.Scheme is not ("http" or "https")
        || string.IsNullOrEmpty(origin.Host)
        || !string.IsNullOrEmpty(origin.UserInfo)
        || origin.AbsolutePath != "/"
        || !string.IsNullOrEmpty(origin.Query)
        || !string.IsNullOrEmpty(origin.Fragment))
    {
        throw new InvalidOperationException(
            "Cors:AllowedOrigin debe indicar un único origen HTTP(S) explícito en Production, sin comodines, credenciales, ruta, query ni fragmento.");
    }
    allowedOrigin = origin.GetLeftPart(UriPartial.Authority);
}
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        if (string.IsNullOrWhiteSpace(allowedOrigin))
        {
            policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod();
        }
        else
        {
            policy.WithOrigins(allowedOrigin).AllowAnyHeader().AllowAnyMethod();
        }
    });
});

builder.Services.AddSingleton<PostgresConnectionFactory>();

// ── Repositorios/servicios viejos que ya se re-conectaron ────────────
// Todavía usan DatabaseConnection (estático) en vez de
// PostgresConnectionFactory — se migran de a uno, no hace falta
// reescribirlos para volver a exponerlos.
builder.Services.AddScoped<ClientRepository>();
builder.Services.AddScoped<IClientRepository>(sp => sp.GetRequiredService<ClientRepository>());
builder.Services.AddScoped<ClientService>();
builder.Services.AddScoped<VehicleRepository>();
builder.Services.AddScoped<VehicleService>();
builder.Services.AddScoped<BudgetRepository>();
builder.Services.AddScoped<BudgetService>();
builder.Services.AddScoped<InvoiceService>();
builder.Services.AddScoped<InvoiceRepository>();
builder.Services.AddScoped<ServicesRepository>();
builder.Services.AddScoped<ServiceInspectionRepository>();
builder.Services.AddScoped<ServiceInspectionService>();
builder.Services.AddScoped<IInspectionPhotoService>(sp => sp.GetRequiredService<ServiceInspectionService>());
builder.Services.AddSingleton<SupabaseStorageService>();
builder.Services.AddScoped<ServicesService>();
builder.Services.AddScoped<ITenantServiceAccess, TenantServiceAccess>();
builder.Services.AddScoped<ServiceReminderRepository>();
builder.Services.AddScoped<CatalogService>();
builder.Services.AddScoped<VehicleStatusInquiryRepository>();
builder.Services.AddScoped<VehicleStatusInquiryService>();
builder.Services.AddScoped<WorkOrderRepository>();
builder.Services.AddScoped<WorkOrderService>();

// ── Portal del cliente (login con Google, ver estado del vehículo) ───
builder.Services.AddScoped<PortalAccessRepository>();
builder.Services.AddScoped<PortalService>();
builder.Services.AddScoped<PortalAuthService>();

// ── Multi-tenant: tenants, sucursales, usuarios reales ────────────────
builder.Services.AddScoped<UserRepository>();
builder.Services.AddScoped<AuthAuditRepository>();
builder.Services.AddScoped<PasswordResetRepository>();
builder.Services.AddScoped<UserService>();
builder.Services.AddScoped<IEmailSender, SmtpEmailSender>();
builder.Services.AddScoped<PasswordRecoveryService>();
builder.Services.AddScoped<TenantRepository>();
builder.Services.AddScoped<TenantService>();
builder.Services.AddScoped<SucursalRepository>();
builder.Services.AddScoped<SucursalService>();
builder.Services.AddScoped<TenantPaymentRepository>();
builder.Services.AddScoped<TenantPaymentService>();
builder.Services.AddScoped<MetricsService>();

// Singleton: cachea los listados de marca/modelo/versión en memoria
// entre requests (ver ArgAutosCatalogService).
builder.Services.AddHttpClient();
builder.Services.AddSingleton<ArgAutosCatalogService>();

var app = builder.Build();

// ── A partir de acá: el "index router" — pipeline + mapa de rutas ────
// Orden real en que corre cada request (en el mismo orden que las líneas
// de abajo, de arriba hacia abajo):
//   1. Middlewares/SecurityHeadersMiddleware   → cabeceras de seguridad
//   2. UseExceptionHandler                     → excepción no manejada → 500 JSON
//   3. UseRouting + UseCors + UseRateLimiter   → qué endpoint matchea
//   4. UseStatusCodePages                      → respuesta vacía → JSON
//   5. UseAuthentication                       → valida el JWT
//   6. Middlewares/ApiMutationAuditMiddleware  → audita mutaciones
//   7. UseAuthorization                        → RequireRole declarativo
//   8. Middlewares/RouteAuthorizationMiddleware → reglas finas por path/rol
//   9. Endpoints (más abajo: Api/*Endpoints.cs) → Service → Repository → DB
// Después de esto, cada recurso tiene su propio Api/XxxEndpoints.cs con el
// mismo nombre que su Service/Repository (VehicleEndpoints → VehicleService
// → VehicleRepository, etc.) — el flujo es igual para cualquiera de ellos.

// ── Conexión compartida para el código viejo ──────────────────────────
// Server.cs (HttpListener) llamaba esto mismo antes de arrancar. Los
// Repositories de los módulos todavía no migrados a PostgresConnectionFactory
// (Client, Vehicle, Budget, Service, Invoice, Catalog) dependen de que esto
// se llame una vez al inicio, o cualquier query suya rompe con un
// "connection string vacío".
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? Environment.GetEnvironmentVariable("BOXSERVICE_CONNECTION_STRING")
    ?? throw new InvalidOperationException("No hay connection string configurada.");
DatabaseConnection.Configure(connectionString);

if (args.Contains("--setup-db", StringComparer.OrdinalIgnoreCase))
{
    await DatabaseSetup.SetupAsync(connectionString);
    return;
}

app.UseMiddleware<SecurityHeadersMiddleware>();

app.UseExceptionHandler(errorApp =>
{
    errorApp.Run(async context =>
    {
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        await context.Response.WriteAsJsonAsync(
            ApiEnvelope<object>.Fail(500, "Error interno del servidor")
        );
    });
});

app.UseRouting();
app.UseCors();
app.UseRateLimiter();

// Envolver autenticación/autorización para completar sus respuestas sin cuerpo,
// conservando el código HTTP y las cabeceras del challenge JWT.
app.UseStatusCodePages(async statusContext =>
{
    var response = statusContext.HttpContext.Response;
    await response.WriteAsJsonAsync(ApiEnvelope<object>.Fail(
        response.StatusCode,
        response.StatusCode == 404 ? "Route not found." : "Invalid request."));
});

app.UseAuthentication();
app.UseMiddleware<ApiMutationAuditMiddleware>();
app.UseAuthorization();

app.UseMiddleware<RouteAuthorizationMiddleware>();

app.MapGet("/", () => ApiEnvelope<object>.Ok(new
{
    name = "BoxService API",
    framework = "ASP.NET Core",
    version = "2.0.0"
}));

app.MapGet("/health", async (
    PostgresConnectionFactory connectionFactory,
    CancellationToken cancellationToken
) =>
{
    try
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);

        return Results.Ok(ApiEnvelope<object>.Ok(new
        {
            status = "healthy",
            database = "connected",
            timestamp = DateTime.UtcNow,
            version = "2.0.0"
        }));
    }
    catch
    {
        return Results.Json(
            ApiEnvelope<object>.Fail(503, "Database unreachable"),
            statusCode: StatusCodes.Status503ServiceUnavailable
        );
    }
});

app.MapPost("/auth/login", (LoginRequest request, HttpContext context, AuthService authService) =>
{
    var result = authService.Authenticate(
        request.Username,
        request.Password,
        context.Connection.RemoteIpAddress?.ToString());
    return result is null
        ? Results.Json(ApiEnvelope<object>.Fail(401, "Usuario o contraseña inválidos."), statusCode: StatusCodes.Status401Unauthorized)
        : Results.Ok(ApiEnvelope<object>.Ok(result));
}).RequireRateLimiting("login");

app.MapPost("/auth/logout", (HttpContext context, AuthAuditRepository auditRepository) =>
{
    var actorId = int.TryParse(context.User.FindFirst("sub")?.Value, out var parsedActorId)
        ? parsedActorId
        : (int?)null;
    auditRepository.Record(
        "logout",
        "succeeded",
        actorId,
        actorId,
        context.TenantIdOrNull(),
        context.Connection.RemoteIpAddress?.ToString());
    return Results.Ok(ApiEnvelope<object>.Ok(new { message = "logged out" }));
}).RequireAuthorization(policy => policy.RequireRole("dueno", "empleado", "superadmin"));

app.MapPost("/auth/forgot-password", async (
    ForgotPasswordRequest request,
    HttpContext context,
    PasswordRecoveryService recoveryService,
    CancellationToken cancellationToken) =>
{
    await recoveryService.RequestResetAsync(
        request.Email,
        context.Connection.RemoteIpAddress?.ToString(),
        cancellationToken);

    return Results.Accepted(value: ApiEnvelope<object>.Ok(new
    {
        message = "Si existe una cuenta asociada, recibirás instrucciones para recuperar la contraseña."
    }));
}).RequireRateLimiting("password-recovery");

app.MapPost("/auth/reset-password", (
    CompletePasswordResetRequest request,
    HttpContext context,
    PasswordRecoveryService recoveryService) =>
{
    try
    {
        var completed = recoveryService.CompleteReset(
            request.Token,
            request.NewPassword,
            context.Connection.RemoteIpAddress?.ToString());

        return completed
            ? Results.Ok(ApiEnvelope<object>.Ok(new { message = "Contraseña actualizada." }))
            : Results.Json(
                ApiEnvelope<object>.Fail(400, "El enlace es inválido o venció."),
                statusCode: StatusCodes.Status400BadRequest);
    }
    catch (ArgumentException exception)
    {
        return Results.Json(
            ApiEnvelope<object>.Fail(400, exception.Message),
            statusCode: StatusCodes.Status400BadRequest);
    }
}).RequireRateLimiting("password-recovery");

app.MapGet("/auth/me", (HttpContext context, TenantRepository tenantRepository) =>
{
    var tenantId = context.TenantIdOrNull();
    var tenant = tenantId is int id ? tenantRepository.GetById(id) : null;

    return ApiEnvelope<object>.Ok(new
    {
        username = context.User.Identity?.Name,
        role = context.User.FindFirst("role")?.Value,
        tenantId,
        tenantName = tenant?.Name,
    });
});

app.MapClientEndpoints();
app.MapVehicleEndpoints();
app.MapBudgetEndpoints();
app.MapServiceEndpoints();
app.MapServiceReminderEndpoints();
app.MapWorkOrderEndpoints();
app.MapServiceInspectionEndpoints();
app.MapInvoiceEndpoints();
app.MapCatalogEndpoints();
app.MapPortalEndpoints();
app.MapMetricsEndpoints();
app.MapVehicleCatalogEndpoints();
app.MapTenantEndpoints();
app.MapSucursalEndpoints();
app.MapUserEndpoints();
app.MapAdminEndpoints();

app.Run();
