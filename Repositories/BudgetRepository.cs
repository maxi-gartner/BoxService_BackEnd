using System;
using System.Collections.Generic;
using BoxService_BackEnd.Database;
using BoxService_BackEnd.Models;
using Npgsql;

namespace BoxService_BackEnd.Repositories
{
    public class BudgetRepository
    {
        public virtual List<Budget> GetAll(int tenantId)
        {
            var lista = new List<Budget>();

            using var conn = DatabaseConnection.GetConnection();

            using var cmd = new NpgsqlCommand(
                "SELECT * FROM presupuestos WHERE tenant_id = @tenant_id ORDER BY created_at DESC",
                conn
            );

            cmd.Parameters.AddWithValue("tenant_id", tenantId);

            using var reader = cmd.ExecuteReader();

            while (reader.Read())
            {
                lista.Add(MapRow(reader));
            }

            return lista;
        }

        // status: "pendientes" (draft/sent) o null/"todos" (sin filtro).
        // search: ILIKE sobre patente/marca/modelo/nombre del cliente (join
        // contra clientes), mismo criterio que VehicleRepository.GetPaged.
        // Trae marca/modelo/patente del vehículo embebidos (join) para que
        // la página de Presupuestos no tenga que pedir /vehicles aparte
        // solo para mostrar la etiqueta de cada fila.
        public virtual (List<(Budget Budget, string Plate, string Brand, string Model)> Items, int TotalCount) GetPaged(
            int tenantId, int page, int pageSize, string? status, string? search = null)
        {
            var result = new List<(Budget, string, string, string)>();
            var totalCount = 0;

            // Protección contra inyección SQL: ver Repositories/SqlFilterAllowlist.cs.
            var statusFilter = SqlFilterAllowlist.BudgetStatus(status);

            using var conn = DatabaseConnection.GetConnection();

            using var cmd = new NpgsqlCommand($@"
                SELECT p.*, v.patente AS vehicle_patente, v.marca AS vehicle_marca, v.modelo AS vehicle_modelo,
                       COUNT(*) OVER() AS total_count
                FROM presupuestos p
                JOIN vehiculos v ON v.id_vehiculo = p.id_vehiculo AND v.tenant_id = p.tenant_id
                LEFT JOIN clientes c ON c.id_cliente = v.id_cliente AND c.tenant_id = v.tenant_id
                WHERE p.tenant_id = @tenant_id {statusFilter}
                  AND (@search::text IS NULL
                       OR v.patente ILIKE '%' || @search::text || '%'
                       OR v.marca ILIKE '%' || @search::text || '%'
                       OR v.modelo ILIKE '%' || @search::text || '%'
                       OR p.numero ILIKE '%' || @search::text || '%'
                       OR c.nombre ILIKE '%' || @search::text || '%')
                ORDER BY p.created_at DESC
                LIMIT @page_size OFFSET @offset;", conn);

            cmd.Parameters.AddWithValue("tenant_id", tenantId);
            cmd.Parameters.AddWithValue("search", string.IsNullOrWhiteSpace(search) ? DBNull.Value : search.Trim());
            cmd.Parameters.AddWithValue("page_size", pageSize);
            cmd.Parameters.AddWithValue("offset", (page - 1) * pageSize);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Add((
                    MapRow(reader),
                    reader.GetString(reader.GetOrdinal("vehicle_patente")),
                    reader.GetString(reader.GetOrdinal("vehicle_marca")),
                    reader.GetString(reader.GetOrdinal("vehicle_modelo"))));
                totalCount = reader.GetInt32(reader.GetOrdinal("total_count"));
            }

            return (result, totalCount);
        }

        public virtual Budget? GetById(int id, int tenantId)
        {
            using var conn = DatabaseConnection.GetConnection();

            using var cmd = new NpgsqlCommand(
                "SELECT * FROM presupuestos WHERE id_presupuesto = @id AND tenant_id = @tenant_id",
                conn
            );

            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("tenant_id", tenantId);

            using var reader = cmd.ExecuteReader();

            return reader.Read() ? MapRow(reader) : null;
        }

        // Usado por el portal del cliente para mostrar el último
        // presupuesto de un vehículo puntual — el resto de la API no
        // necesitaba filtrar presupuestos por vehículo hasta ahora.
        public virtual List<Budget> GetByVehicleId(int vehicleId, int tenantId)
        {
            var lista = new List<Budget>();

            using var conn = DatabaseConnection.GetConnection();

            using var cmd = new NpgsqlCommand(
                "SELECT * FROM presupuestos WHERE id_vehiculo = @id AND tenant_id = @tenant_id ORDER BY created_at DESC",
                conn
            );

            cmd.Parameters.AddWithValue("id", vehicleId);
            cmd.Parameters.AddWithValue("tenant_id", tenantId);

            using var reader = cmd.ExecuteReader();

            while (reader.Read())
            {
                lista.Add(MapRow(reader));
            }

            return lista;
        }

        public virtual List<BudgetDetail> GetDetails(int budgetId)
        {
            var lista = new List<BudgetDetail>();

            using var conn = DatabaseConnection.GetConnection();

            using var cmd = new NpgsqlCommand(
                "SELECT * FROM detalle_presupuesto WHERE id_presupuesto = @id",
                conn
            );

            cmd.Parameters.AddWithValue("id", budgetId);

            using var reader = cmd.ExecuteReader();

            while (reader.Read())
            {
                lista.Add(new BudgetDetail
                {
                    DetailId = (int)reader["id_detalle"],
                    BudgetId = (int)reader["id_presupuesto"],
                    Type = reader["tipo"].ToString()!,
                    Description = reader["descripcion"].ToString()!,
                    Quantity = (decimal)reader["cantidad"],
                    UnitPrice = (decimal)reader["precio_unitario"],
                    Subtotal = (decimal)reader["subtotal"]
                });
            }

            return lista;
        }

        // Genera el próximo número de presupuesto de forma atómica usando una
        // SEQUENCE de Postgres. nextval() nunca devuelve el mismo valor dos veces,
        // incluso si dos requests concurrentes lo llaman al mismo tiempo — a
        // diferencia de leer el último número y sumarle 1 en memoria.
        public virtual long GetNextNumber()
        {
            using var conn = DatabaseConnection.GetConnection();

            using var cmd = new NpgsqlCommand(
                "SELECT nextval('presupuestos_numero_seq')",
                conn
            );

            return (long)cmd.ExecuteScalar()!;
        }

        public virtual int CreateWithDetails(Budget budget, List<BudgetDetail> details)
        {
            using var conn = DatabaseConnection.GetConnection();
            using var tx = conn.BeginTransaction();
            var id = Create(budget, conn, tx);
            foreach (var detail in details)
            {
                detail.BudgetId = id;
                CreateDetail(detail, conn, tx);
            }
            tx.Commit();
            return id;
        }

        private static int Create(Budget b, NpgsqlConnection conn, NpgsqlTransaction? tx)
        {
            using var cmd = new NpgsqlCommand(@"
                INSERT INTO presupuestos (
                    numero,
                    fecha,
                    estado,
                    observaciones,
                    id_vehiculo,
                    tenant_id
                )
                VALUES (
                    @numero,
                    @fecha,
                    @estado,
                    @observaciones,
                    @id_vehiculo,
                    @tenant_id
                )
                RETURNING id_presupuesto", conn, tx);

            cmd.Parameters.AddWithValue("numero", b.Number);
            cmd.Parameters.AddWithValue("fecha", DateTime.Today);
            cmd.Parameters.AddWithValue("estado", "draft");
            cmd.Parameters.AddWithValue("observaciones", (object?)b.Notes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("id_vehiculo", b.VehicleId);
            cmd.Parameters.AddWithValue("tenant_id", b.TenantId);

            return (int)cmd.ExecuteScalar()!;
        }

        public void CreateDetail(BudgetDetail d, NpgsqlConnection conn, NpgsqlTransaction tx)
        {
            using var cmd = new NpgsqlCommand(@"
                INSERT INTO detalle_presupuesto (
                    id_presupuesto,
                    tipo,
                    descripcion,
                    cantidad,
                    precio_unitario,
                    subtotal
                )
                VALUES (
                    @id_presupuesto,
                    @tipo,
                    @descripcion,
                    @cantidad,
                    @precio_unitario,
                    @subtotal
                )", conn, tx);

            cmd.Parameters.AddWithValue("id_presupuesto", d.BudgetId);
            cmd.Parameters.AddWithValue("tipo", d.Type);
            cmd.Parameters.AddWithValue("descripcion", d.Description);
            cmd.Parameters.AddWithValue("cantidad", d.Quantity);
            cmd.Parameters.AddWithValue("precio_unitario", d.UnitPrice);
            cmd.Parameters.AddWithValue("subtotal", d.Subtotal);

            cmd.ExecuteNonQuery();
        }

        // Reemplaza todos los ítems de un presupuesto (borra y vuelve a
        // insertar) — más simple que diffear altas/bajas/modificaciones
        // ítem por ítem, y el caller (BudgetService.UpdateDetails) ya
        // valida que el presupuesto no esté finalizado antes de llamarlo.
        public virtual void ReplaceDetails(int budgetId, List<BudgetDetail> details)
        {
            using var conn = DatabaseConnection.GetConnection();
            using var tx = conn.BeginTransaction();

            using (var del = new NpgsqlCommand(
                "DELETE FROM detalle_presupuesto WHERE id_presupuesto = @id", conn, tx))
            {
                del.Parameters.AddWithValue("id", budgetId);
                del.ExecuteNonQuery();
            }

            foreach (var detail in details)
            {
                detail.BudgetId = budgetId;
                CreateDetail(detail, conn, tx);
            }

            tx.Commit();
        }

        public virtual bool UpdateStatus(int id, int tenantId, string status)
        {
            using var conn = DatabaseConnection.GetConnection();

            using var cmd = new NpgsqlCommand(@"
                UPDATE presupuestos
                SET estado = @estado
                WHERE id_presupuesto = @id AND tenant_id = @tenant_id", conn);

            cmd.Parameters.AddWithValue("estado", status);
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("tenant_id", tenantId);

            return cmd.ExecuteNonQuery() > 0;
        }

        /// <summary>
        /// CAMBIO:
        /// Antes este método creaba automáticamente un registro en services
        /// cuando se aprobaba un presupuesto.
        ///
        /// Ahora solo aprueba el presupuesto.
        /// El service lo crea después el módulo de Services.
        /// </summary>
        public int ApproveWithTransaction(int budgetId, List<BudgetDetail> details, int vehicleId)
        {
            // CAMBIO:
            // Se mantiene la firma del método para no romper BudgetService,
            // pero details y vehicleId ya no se usan acá porque no se crea service.
            _ = details;
            _ = vehicleId;

            using var conn = DatabaseConnection.GetConnection();
            using var tx = conn.BeginTransaction();

            try
            {
                // CAMBIO:
                // Ya NO se hace INSERT INTO services.
                // Solo se cambia el estado del presupuesto a approved.
                // id_service queda como estaba.
                // Si el presupuesto todavía no generó service, seguirá en NULL.
                using var cmdUpdate = new NpgsqlCommand(@"
                    UPDATE presupuestos
                    SET estado = 'approved'
                    WHERE id_presupuesto = @id", conn, tx);

                cmdUpdate.Parameters.AddWithValue("id", budgetId);

                var rowsAffected = cmdUpdate.ExecuteNonQuery();

                if (rowsAffected == 0)
                {
                    throw new Exception("Budget not found");
                }

                tx.Commit();

                // CAMBIO:
                // Antes devolvía el id_service creado automáticamente.
                // Ahora devuelve el id_presupuesto aprobado.
                return budgetId;
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }

        /// <summary>
        /// NUEVO:
        /// Vincula un presupuesto aprobado con el service creado desde el módulo de Services.
        ///
        /// Esta es la relación correcta según el modelo nuevo:
        /// presupuestos.id_service -> services.id_service
        /// </summary>
        public virtual void AssignService(int budgetId, int tenantId, int serviceId)
        {
            using var conn = DatabaseConnection.GetConnection();

            // El presupuesto pasa a "completed" acá: es el momento en el que el
            // trabajo efectivamente se hizo (se generó el service), no cuando
            // se aprobó. "approved" pasa a significar "esperando que se haga".
            using var cmd = new NpgsqlCommand(@"
                UPDATE presupuestos
                SET id_service = @id_service, estado = 'completed'
                WHERE id_presupuesto = @id_presupuesto AND tenant_id = @tenant_id", conn);

            cmd.Parameters.AddWithValue("id_service", serviceId);
            cmd.Parameters.AddWithValue("id_presupuesto", budgetId);
            cmd.Parameters.AddWithValue("tenant_id", tenantId);

            var rowsAffected = cmd.ExecuteNonQuery();

            if (rowsAffected == 0)
            {
                throw new Exception("Budget not found");
            }
        }

        private static Budget MapRow(NpgsqlDataReader r) => new()
        {
            BudgetId = (int)r["id_presupuesto"],
            TenantId = (int)r["tenant_id"],
            Number = r["numero"].ToString()!,
            // Npgsql mapea las columnas DATE de Postgres a DateOnly, no a DateTime.
            Date = ((DateOnly)r["fecha"]).ToString("yyyy-MM-dd"),
            Status = r["estado"].ToString()!,
            Notes = r["observaciones"] as string,
            VehicleId = (int)r["id_vehiculo"],

            // CAMBIO:
            // Se lee id_service de forma segura porque puede venir NULL.
            ServiceId = r.IsDBNull(r.GetOrdinal("id_service"))
                ? null
                : r.GetInt32(r.GetOrdinal("id_service"))
        };
    }
}
