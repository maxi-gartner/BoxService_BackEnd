namespace BoxService_BackEnd.Repositories;

// Protección contra inyección SQL para los dos únicos lugares del backend
// donde una consulta se arma con interpolación de string en vez de con
// parámetros (BudgetRepository.GetPaged e InvoiceRepository.GetPaged). En
// todo el resto de los Repositories el filtrado es siempre con @parametro
// (ver, por ejemplo, el "search" de VehicleRepository/ClientRepository) —
// eso es lo que realmente evita la inyección.
//
// Esto es seguro ÚNICAMENTE porque cada método de acá devuelve un literal
// SQL fijo, elegido por comparación, y nunca el texto que mandó el cliente.
// Si se agrega un caso nuevo, tiene que seguir esa misma regla: el valor de
// "status" se usa para ELEGIR entre strings fijos, nunca para construirlos.
internal static class SqlFilterAllowlist
{
    public static string BudgetStatus(string? status) =>
        status == "pendientes" ? "AND p.estado IN ('draft', 'sent')" : "";

    public static string InvoiceStatus(string? status) =>
        status == "por-cobrar" ? "AND f.estado = 'issued'" : "";
}
