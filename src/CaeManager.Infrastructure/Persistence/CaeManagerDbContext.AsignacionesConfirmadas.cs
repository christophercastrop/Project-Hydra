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

    async Task<IReadOnlyList<AsignacionIndividualConfirmada>> IContratosAccesoQueryContext.ListarAsignacionesConfirmadasAsync(
        Guid tenantTecId, Guid? centroId, Guid? trabajadorId, CancellationToken cancellationToken,
        bool cotejarIdentidad, Guid? evidenciaParaEmitir, Guid[]? contratosVisibles, bool conEmpresaDeBaja)
    {
        var centro = new NpgsqlParameter("centro", NpgsqlDbType.Uuid) { Value = (object?)centroId ?? DBNull.Value };
        var trabajador = new NpgsqlParameter("trabajador", NpgsqlDbType.Uuid) { Value = (object?)trabajadorId ?? DBNull.Value };
        FormattableString consulta;
        if (cotejarIdentidad || evidenciaParaEmitir.HasValue)
        {
            if (evidenciaParaEmitir.HasValue && Database.CurrentTransaction is null)
                throw new InvalidOperationException("El cotejo para emitir la credencial requiere una transacción de escritura.");

            var evidencia = new NpgsqlParameter("evidencia", NpgsqlDbType.Uuid) { Value = (object?)evidenciaParaEmitir ?? DBNull.Value };
            consulta = $"""
                SELECT * FROM public.app_inbound_tce_coteja_identidad({tenantTecId}, {centro}, {trabajador}, {evidencia})
                """;
        }
        else if (conEmpresaDeBaja)
        {
            // Solo para contar plazas. La portería y el cotejo mantienen los filtros de acceso.
            consulta = $"""
                SELECT a.*, false AS "RequiereReemision", false AS "FaltaValidarDocumento"
                  FROM public.app_inbound_tce_asignaciones_confirmadas_para_cupo({tenantTecId}, {centro}, {trabajador}) a
                """;
        }
        else
        {
            consulta = $"""
                SELECT a.*, false AS "RequiereReemision", false AS "FaltaValidarDocumento"
                  FROM public.app_inbound_tce_asignaciones_confirmadas({tenantTecId}, {centro}, {trabajador}) a
                """;
        }

        var filas = Database.SqlQuery<AsignacionIndividualConfirmada>(consulta);
        if (contratosVisibles is not null)
            filas = filas.Where(a => contratosVisibles.Contains(a.ContratoAccesoId));
        var asignaciones = await filas.ToListAsync(cancellationToken);
        if (asignaciones.Count == 0 || conEmpresaDeBaja)
            return asignaciones;

        var conAcceso = await ContratosConLaEmpresaDeAltaAsync(
            tenantTecId, asignaciones.Select(a => a.ContratoAccesoId).Distinct().ToArray(), cancellationToken);
        return asignaciones.Where(a => conAcceso.Contains(a.ContratoAccesoId)).ToList();
    }

    /// <summary>
    /// De esos contratos, los que dan acceso a la gente del Tenant TEC según el estado de su Empresa contratista en este Tenant: dar
    /// de baja la Empresa retira el acceso desde el día siguiente (el de la baja todavía cuenta, en días de Madrid), sin cerrar el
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
    private async Task<HashSet<Guid>> ContratosConLaEmpresaDeAltaAsync(
        Guid tenantTecId, Guid[] contratoIds, CancellationToken cancellationToken) =>
        (await Database.SqlQuery<Guid>($"""
            WITH RECURSIVE cadena AS (
              SELECT pa."Id" AS origen, pa."ContratoAccesoId", pa."TenantId", pa."EmpresaContratistaId", pa."ParticipacionPadreId"
                FROM public."ParticipacionesContratoAcceso" pa
               WHERE pa."ContratoAccesoId" = ANY({contratoIds})
                 AND pa."TenantContratistaId" = {tenantTecId}
                 AND NOT pa."EstaEliminado"
                 AND pa."FechaAlta" <= (statement_timestamp() AT TIME ZONE 'Europe/Madrid')::date
                 AND (pa."Estado" = 'Activa'
                      OR (pa."Estado" = 'Retirada' AND (statement_timestamp() AT TIME ZONE 'Europe/Madrid')::date < pa."FechaRetirada"))
              UNION
              SELECT h.origen, h."ContratoAccesoId", padre."TenantId", padre."EmpresaContratistaId", padre."ParticipacionPadreId"
                FROM cadena h
                JOIN public."ParticipacionesContratoAcceso" padre
                  ON padre."TenantId" = h."TenantId" AND padre."Id" = h."ParticipacionPadreId"
            ), participaciones AS (
              SELECT h."ContratoAccesoId",
                     bool_and(e."Id" IS NOT NULL
                              AND (NOT e."EstaEliminado"
                                   OR COALESCE((e."EliminadoEnUtc" AT TIME ZONE 'Europe/Madrid')::date
                                               >= (statement_timestamp() AT TIME ZONE 'Europe/Madrid')::date, false))) AS de_alta
                FROM cadena h
                LEFT JOIN public."Empresas" e ON e."TenantId" = h."TenantId" AND e."Id" = h."EmpresaContratistaId"
               GROUP BY h.origen, h."ContratoAccesoId"
            )
            SELECT DISTINCT p."ContratoAccesoId" AS "Value" FROM participaciones p WHERE p.de_alta
            """).ToListAsync(cancellationToken)).ToHashSet();
}
