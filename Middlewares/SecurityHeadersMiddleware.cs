namespace BoxService_BackEnd.Middlewares;

// Primer middleware del pipeline (ver el mapa al inicio de Program.cs):
// pone las cabeceras de seguridad en TODA respuesta, antes de que corra
// ruteo, auth o cualquier otra cosa. OnStarting conserva estas cabeceras
// incluso si el manejador global de excepciones limpia la respuesta más
// adelante. Sólo raíz y health son respuestas públicas no sensibles.
public sealed class SecurityHeadersMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value?.TrimEnd('/') ?? "";
        var publicRead = (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
            && (path == "" || path.Equals("/health", StringComparison.OrdinalIgnoreCase));

        context.Response.OnStarting(() =>
        {
            context.Response.Headers.XContentTypeOptions = "nosniff";
            if (!publicRead) context.Response.Headers.CacheControl = "no-store";
            return Task.CompletedTask;
        });

        await next(context);
    }
}
