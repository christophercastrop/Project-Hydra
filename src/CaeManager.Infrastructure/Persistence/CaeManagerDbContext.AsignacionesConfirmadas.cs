using System.Text.Json;
using CaeManager.Application.Inbound.ContratosAcceso;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace CaeManager.Infrastructure.Persistence;

public partial class CaeManagerDbContext
{
    /// <summary>
    /// Cerrojo de asesoramiento de transacción de la pareja contrato y Trabajador: exclusivo al asignar o retirar
    /// y compartido en la subida documental del Tenant TEC y en la emisión y la regeneración
    /// de la credencial de acceso (<c>CredencialAccesoRepository.ConVigenciaBloqueadaAsync</c>). La RLS oculta al Tenant TCE
    /// la fila que retira el Tenant TEC. Para marcar «No aplica» individualmente, el Tenant TCE bloquea esa fila con FOR SHARE
    /// mediante <c>app_inbound_tce_trabajador_asignado</c>, sin tomar este cerrojo de asesoramiento.
    /// Espacio de clave propio (<c>inbound.vigencia_asignacion:</c>), que no comparte con ningún otro
    /// cerrojo de asesoramiento del repositorio.
    /// </summary>
    internal Task BloquearAsignacionAsync(Guid contratoId, Guid trabajadorId, bool compartido, CancellationToken cancellationToken)
    {
        var clave = $"inbound.vigencia_asignacion:{contratoId}:{trabajadorId}";
        return compartido
            ? Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock_shared(hashtextextended({clave}, 0))", cancellationToken)
            : Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({clave}, 0))", cancellationToken);
    }

    Task<IReadOnlyList<AsignacionIndividualConfirmada>> IContratosAccesoQueryContext.ListarAsignacionesConfirmadasAsync(
        Guid tenantTecId, Guid? centroId, Guid? trabajadorId, CancellationToken cancellationToken,
        bool cotejarIdentidad, Guid? evidenciaParaEmitir, Guid[]? contratosVisibles, bool conEmpresaDeBaja) =>
        LeerConfirmadasAsync(cotejarIdentidad, conEmpresaDeBaja, cancellationToken,
            tenantTecId, centroId, trabajadorId, evidenciaParaEmitir, contratosVisibles);

    async Task<IReadOnlyList<AsignacionIndividualConfirmada>> IContratosAccesoQueryContext.ListarConfirmadasPorLoteAsync(
        IReadOnlyList<FiltroAsignacionesConfirmadas> filtros, CancellationToken cancellationToken,
        bool cotejarIdentidad, bool conEmpresaDeBaja)
    {
        if (conEmpresaDeBaja && cotejarIdentidad)
            throw new ArgumentException("El cupo no admite cotejo de identidad.", nameof(cotejarIdentidad));
        if (filtros.Count == 0)
            return [];

        return await LeerConfirmadasAsync(cotejarIdentidad, conEmpresaDeBaja, cancellationToken, filtros: filtros);
    }

    private async Task<IReadOnlyList<AsignacionIndividualConfirmada>> LeerConfirmadasAsync(
        bool cotejarIdentidad, bool conEmpresaDeBaja, CancellationToken cancellationToken,
        Guid? tenantTecId = null, Guid? centroId = null, Guid? trabajadorId = null,
        Guid? evidenciaParaEmitir = null, Guid[]? contratosVisibles = null,
        IReadOnlyList<FiltroAsignacionesConfirmadas>? filtros = null)
    {
        if (evidenciaParaEmitir.HasValue && Database.CurrentTransaction is null)
            throw new InvalidOperationException("El cotejo para emitir la credencial requiere una transacción de escritura.");

        var centro = new NpgsqlParameter("centro", NpgsqlDbType.Uuid) { Value = (object?)centroId ?? DBNull.Value };
        var trabajador = new NpgsqlParameter("trabajador", NpgsqlDbType.Uuid) { Value = (object?)trabajadorId ?? DBNull.Value };
        var evidencia = new NpgsqlParameter("evidencia", NpgsqlDbType.Uuid) { Value = (object?)evidenciaParaEmitir ?? DBNull.Value };

        // Un único parámetro conserva juntos el Tenant de origen, sus filtros y sus contratos.
        // Las funciones siguen comprobando el contexto firmado. La emisión con bloqueo solo usa la vía individual.
        var lote = filtros is null ? null : JsonSerializer.Serialize(filtros.Where(f => f.ContratosVisibles.Length > 0).Select(f => new
        {
            tec = f.TenantTecId,
            centro = f.CentroId,
            trabajador = f.TrabajadorId,
            contratos = f.ContratosVisibles
        }));
        var filas = Database.SqlQuery<AsignacionIndividualConfirmada>(lote switch
        {
            null when cotejarIdentidad || evidenciaParaEmitir.HasValue => $"""
                SELECT NULL::uuid AS "TenantTecDelLote", a.* FROM public.app_inbound_tce_coteja_identidad({tenantTecId}, {centro}, {trabajador}, {evidencia}) a
                """,
            // Solo para contar plazas. La portería y el cotejo mantienen los filtros de acceso.
            null when conEmpresaDeBaja => $"""
                SELECT NULL::uuid AS "TenantTecDelLote", a.*, false AS "RequiereReemision", false AS "FaltaValidarDocumento"
                  FROM public.app_inbound_tce_asignaciones_confirmadas_para_cupo({tenantTecId}, {centro}, {trabajador}) a
                """,
            null => $"""
                SELECT NULL::uuid AS "TenantTecDelLote", a.*, false AS "RequiereReemision", false AS "FaltaValidarDocumento"
                  FROM public.app_inbound_tce_asignaciones_confirmadas({tenantTecId}, {centro}, {trabajador}) a
                """,
            _ when cotejarIdentidad => $"""
                SELECT f.tec AS "TenantTecDelLote", a.*
                  FROM jsonb_to_recordset({lote}::jsonb) f(tec uuid, centro uuid, trabajador uuid, contratos uuid[])
                 CROSS JOIN LATERAL public.app_inbound_tce_coteja_identidad(f.tec, f.centro, f.trabajador, NULL::uuid) a
                 WHERE a."ContratoAccesoId" = ANY(f.contratos)
                """,
            _ when conEmpresaDeBaja => $"""
                SELECT f.tec AS "TenantTecDelLote", a.*, false AS "RequiereReemision", false AS "FaltaValidarDocumento"
                  FROM jsonb_to_recordset({lote}::jsonb) f(tec uuid, centro uuid, trabajador uuid, contratos uuid[])
                 CROSS JOIN LATERAL public.app_inbound_tce_asignaciones_confirmadas_para_cupo(f.tec, f.centro, f.trabajador) a
                 WHERE a."ContratoAccesoId" = ANY(f.contratos)
                """,
            _ => $"""
                SELECT f.tec AS "TenantTecDelLote", a.*, false AS "RequiereReemision", false AS "FaltaValidarDocumento"
                  FROM jsonb_to_recordset({lote}::jsonb) f(tec uuid, centro uuid, trabajador uuid, contratos uuid[])
                 CROSS JOIN LATERAL public.app_inbound_tce_asignaciones_confirmadas(f.tec, f.centro, f.trabajador) a
                 WHERE a."ContratoAccesoId" = ANY(f.contratos)
                """
        });
        if (contratosVisibles is not null)
            filas = filas.Where(a => contratosVisibles.Contains(a.ContratoAccesoId));
        var asignaciones = await filas.ToListAsync(cancellationToken);
        if (asignaciones.Count == 0 || conEmpresaDeBaja)
            return asignaciones;

        // Un contrato puede tener varias Empresas participantes. Una cadena de alta solo habilita a su propio origen.
        (Guid Tec, Guid Contrato) Par(AsignacionIndividualConfirmada a) =>
            (a.TenantTecDelLote ?? tenantTecId ?? throw new InvalidOperationException("Falta el Tenant de origen de la asignación."),
                a.ContratoAccesoId);

        var pares = asignaciones.Select(Par).Distinct().ToArray();
        var conAcceso = await ContratosConLaEmpresaDeAltaAsync(pares, cancellationToken);
        return asignaciones.Where(a => conAcceso.Contains(Par(a))).ToList();
    }

    /// <summary>
    /// De esos contratos, los que dan acceso a la gente del Tenant TEC según el estado de su Empresa contratista en este Tenant: dar
    /// de baja la Empresa retira el acceso de inmediato, sin cerrar el
    /// contrato ni la participación. Restaurarla lo devuelve. Una Empresa subcontratada depende también de las que la subcontratan,
    /// hasta la que entró directamente: es la misma dependencia que impide retirar a la de arriba antes que a la de abajo.
    /// <para>
    /// La participación vigente se vuelve a exigir aquí porque, con varias en el contrato, tiene que ser la misma la que está
    /// vigente y la que tiene su Empresa de alta.
    /// </para>
    /// <para>
    /// El día es el de esta consulta, no el del inicio de la transacción: una entrada puede esperar un cerrojo y pasar la medianoche.
    /// </para>
    /// </summary>
    private async Task<HashSet<(Guid Tec, Guid Contrato)>> ContratosConLaEmpresaDeAltaAsync(
        (Guid Tec, Guid Contrato)[] pares, CancellationToken cancellationToken)
    {
        // El índice identifica el par completo aunque dos Tenants compartan contrato.
        var solicitados = JsonSerializer.Serialize(pares.Select((par, clave) => new { clave, tec = par.Tec, contrato = par.Contrato }));
        return
            (await Database.SqlQuery<int>($"""
            WITH RECURSIVE cadena AS (
              SELECT f.clave, pa."Id" AS origen, pa."TenantId", pa."EmpresaContratistaId", pa."ParticipacionPadreId"
                FROM jsonb_to_recordset({solicitados}::jsonb) f(clave integer, tec uuid, contrato uuid)
                JOIN public."ParticipacionesContratoAcceso" pa
                  ON pa."ContratoAccesoId" = f.contrato AND pa."TenantContratistaId" = f.tec
               WHERE NOT pa."EstaEliminado"
                 AND pa."FechaAlta" <= (statement_timestamp() AT TIME ZONE 'Europe/Madrid')::date
                 AND (pa."Estado" = 'Activa'
                      OR (pa."Estado" = 'Retirada' AND (statement_timestamp() AT TIME ZONE 'Europe/Madrid')::date < pa."FechaRetirada"))
              UNION
              SELECT h.clave, h.origen, padre."TenantId", padre."EmpresaContratistaId", padre."ParticipacionPadreId"
                FROM cadena h
                JOIN public."ParticipacionesContratoAcceso" padre
                  ON padre."TenantId" = h."TenantId" AND padre."Id" = h."ParticipacionPadreId"
            ), participaciones AS (
              SELECT h.clave,
                     bool_and(e."Id" IS NOT NULL AND NOT e."EstaEliminado") AS de_alta
                FROM cadena h
                LEFT JOIN public."Empresas" e ON e."TenantId" = h."TenantId" AND e."Id" = h."EmpresaContratistaId"
               GROUP BY h.origen, h.clave
            )
            SELECT DISTINCT p.clave AS "Value" FROM participaciones p WHERE p.de_alta
            """).ToListAsync(cancellationToken)).Select(clave => pares[clave]).ToHashSet();
    }
}
