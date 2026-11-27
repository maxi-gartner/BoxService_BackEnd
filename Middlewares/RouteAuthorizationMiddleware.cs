using BoxService_BackEnd.Api;

namespace BoxService_BackEnd.Middlewares;

// Corre después de UseAuthorization() (que ya aplicó los RequireRole
// declarativos de cada endpoint — ver el mapa al inicio de Program.cs).
// Esta es una segunda capa, a mano, para reglas que dependen de combinar
// PREFIJO DE PATH + ROL — más de lo que conviene expresar como policy
// declarativa por ruta.
public sealed class RouteAuthorizationMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value?.TrimEnd('/') ?? "";
        var isPublicRoute = path == "" || path.StartsWith("/health") || path == "/auth/login"
            || path == "/auth/forgot-password" || path == "/auth/reset-password" || path == "/auth/logout"
            || path == "/portal/auth/google";

        if (!isPublicRoute && context.User.Identity?.IsAuthenticated != true)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(ApiEnvelope<object>.Fail(401, "Missing or invalid bearer token."));
            return;
        }

        var isCatalogWrite = path.StartsWith("/catalog", StringComparison.OrdinalIgnoreCase)
            && !HttpMethods.IsGet(context.Request.Method);
        var role = context.User.FindFirst("role")?.Value;
        if (isCatalogWrite && role is not ("dueno" or "superadmin"))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(ApiEnvelope<object>.Fail(403, "No tenés permisos para modificar el catálogo."));
            return;
        }

        // El portal del cliente (role "customer") es un mundo aparte del
        // staff: solo puede pisar /portal/*, y nada del staff puede pisar
        // /portal/* salvo que sea "customer". Sin esto, cualquier JWT
        // autenticado (de cualquier lado) entraría a todo lo demás, porque
        // el resto de las rutas de acá arriba solo chequean IsAuthenticated.
        var isPortalRoute = path.StartsWith("/portal", StringComparison.OrdinalIgnoreCase)
            && path != "/portal/auth/google";
        if (!isPublicRoute)
        {
            if (isPortalRoute && role != "customer")
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(ApiEnvelope<object>.Fail(403, "Esto es solo para el portal del cliente."));
                return;
            }

            if (!isPortalRoute && role == "customer")
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(ApiEnvelope<object>.Fail(403, "Esto es solo para el equipo del taller."));
                return;
            }
        }

        // ── Multi-tenant: superadmin administra talleres, no es "como un
        // tenant" él mismo — no tiene tenantId propio, así que no puede pisar
        // las rutas operativas de un taller puntual (clients/vehicles/
        // budgets/services/invoices/catalog/sucursales), solo las de
        // administración. Al revés: dueno/empleado no pueden pisar /tenants
        // ni /admin, eso es solo de superadmin.
        var isAdminRoute = path.StartsWith("/tenants", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/admin", StringComparison.OrdinalIgnoreCase);
        var isUsersRoute = path.Equals("/users", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/users/", StringComparison.OrdinalIgnoreCase);
        var isSuperadminAllowed = isPublicRoute || isAdminRoute || isUsersRoute || path == "/auth/me";

        if (!isPublicRoute && role == "superadmin" && !isSuperadminAllowed)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(ApiEnvelope<object>.Fail(403, "Esto es de un taller puntual — superadmin administra talleres, no opera uno."));
            return;
        }

        if (!isPublicRoute && role is "dueno" or "empleado" && isAdminRoute)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(ApiEnvelope<object>.Fail(403, "Esto es solo para superadmin."));
            return;
        }

        // Sucursales y usuarios: dar de alta/editar es solo del dueño, no del
        // empleado (mismo criterio que ya aplica el catalog-write de arriba).
        var isSucursalWrite = path.StartsWith("/sucursales", StringComparison.OrdinalIgnoreCase)
            && !HttpMethods.IsGet(context.Request.Method);
        var isUsersWrite = isUsersRoute && !HttpMethods.IsGet(context.Request.Method);
        if (role == "empleado" && (isSucursalWrite || isUsersWrite))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(ApiEnvelope<object>.Fail(403, "Esto es solo para el dueño del taller."));
            return;
        }

        await next(context);
    }
}
