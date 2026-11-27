using BoxService_BackEnd.DTOs;
using BoxService_BackEnd.Models;
using BoxService_BackEnd.Repositories;
using BoxService_BackEnd.Services;

namespace BoxService_BackEnd.Api;

// Primer módulo funcional migrado de verdad al pipeline de ASP.NET Core.
// Reutiliza el ClientService/ClientRepository ya existentes (la lógica de
// negocio no cambia) — lo único nuevo acá es la capa HTTP: antes recibía
// HttpListenerRequest/Response, ahora habla el contrato REST que ya espera
// el frontend nuevo (web/docs/API_CONTRACT.md), vía ClientDto/VehicleDto.
public static class ClientEndpoints
{
    public static void MapClientEndpoints(this WebApplication app)
    {
        app.MapGet("/clients", (int? page, int? pageSize, string? search, HttpContext context, ClientService service) =>
        {
            var (items, total) = service.ListPaged(context.TenantId(), page ?? 1, pageSize ?? 25, search);
            return ApiEnvelope<object>.Ok(new PagedResult<ClientDto>
            {
                Items = items.Select(ClientDto.FromModel).ToList(),
                Page = page ?? 1,
                PageSize = pageSize ?? 25,
                TotalCount = total
            });
        }).RequireAuthorization();

        app.MapGet("/clients/{id:int}", (int id, HttpContext context, ClientService service) =>
        {
            var client = service.GetById(id, context.TenantId());
            return client is null
                ? Results.Json(ApiEnvelope<object>.Fail(404, "Client not found."), statusCode: StatusCodes.Status404NotFound)
                : Results.Ok(ApiEnvelope<object>.Ok(ClientDto.FromModel(client)));
        }).RequireAuthorization();

        app.MapGet("/clients/{id:int}/vehicles", (int id, HttpContext context, ClientService service, VehicleRepository vehicleRepository) =>
        {
            var tenantId = context.TenantId();
            var client = service.GetById(id, tenantId);
            if (client is null)
            {
                return Results.Json(ApiEnvelope<object>.Fail(404, "Client not found."), statusCode: StatusCodes.Status404NotFound);
            }

            var vehicles = vehicleRepository.GetByClientId(id, tenantId).Select(v => VehicleDto.FromModel(v));
            return Results.Ok(ApiEnvelope<object>.Ok(vehicles));
        }).RequireAuthorization();

        app.MapPost("/clients", (ClientCreateRequest request, HttpContext context, ClientService service) =>
        {
            try
            {
                var created = service.Create(context.TenantId(), request);
                return Results.Json(
                    ApiEnvelope<object>.Ok(ClientDto.FromModel(created)),
                    statusCode: StatusCodes.Status201Created
                );
            }
            catch (ArgumentException ex)
            {
                return Results.Json(ApiEnvelope<object>.Fail(400, ex.Message), statusCode: StatusCodes.Status400BadRequest);
            }
        }).RequireAuthorization();

        app.MapPatch("/clients/{id:int}", (int id, ClientUpdateRequest request, HttpContext context, ClientService service) =>
        {
            var result = service.Update(id, context.TenantId(), request);
            return result.ok
                ? Results.Ok(ApiEnvelope<object>.Ok(new { message = "Client updated" }))
                : Results.Json(ApiEnvelope<object>.Fail(result.notFound ? 404 : 400, result.error), statusCode: result.notFound ? 404 : 400);
        }).RequireAuthorization();
    }
}
