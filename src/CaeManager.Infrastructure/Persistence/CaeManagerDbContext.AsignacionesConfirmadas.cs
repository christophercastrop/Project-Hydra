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
        bool cotejarIdentidad, Guid? evidenciaParaEmitir, Guid[]? contratosVisibles)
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
        return await filas.ToListAsync(cancellationToken);
    }
}
