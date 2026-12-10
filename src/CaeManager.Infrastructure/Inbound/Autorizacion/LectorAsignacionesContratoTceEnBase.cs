using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

/// <inheritdoc cref="ILectorAsignacionesContratoTce" />
/// <remarks>
/// Por la función <c>SECURITY DEFINER</c> <c>app_inbound_tce_asignaciones_del_contrato(uuid)</c> y no por EF: la asignación y
/// el Trabajador son del Tenant TEC y la RLS los oculta a la conexión del Tenant TCE. Solo pasa el identificador del
/// contrato, parametrizado por EF; el Tenant lector y el usuario los toma la función del contexto firmado. La función deja
/// traza en <c>AccesosLecturaInbound</c> (tipo <c>Asignaciones</c>, DN-c), así que, como <see cref="LectorPerfilesInboundEnBase"/>,
/// rechaza toda transacción del llamante (<c>LectoresInboundGuardadosTests</c>).
/// </remarks>
public class LectorAsignacionesContratoTceEnBase(CaeManagerDbContext dbContext) : ILectorAsignacionesContratoTce
{
    public async Task<IReadOnlyList<AsignacionContratoTceLeida>> AsignacionesDelContratoAsync(
        Guid contratoAccesoId, CancellationToken cancellationToken = default)
    {
        ExigirFueraDeTransaccion();
        var filas = await dbContext.Database.SqlQuery<FilaAsignacion>($"SELECT * FROM public.app_inbound_tce_asignaciones_del_contrato({contratoAccesoId})").ToListAsync(cancellationToken);
        return filas
            .Select(f => new AsignacionContratoTceLeida(
                f.AsignacionId, f.TrabajadorId, f.Nombre, f.Apellidos, f.Dni, f.Estado, f.CentroId, f.AsignadaEnUtc, f.DecididaEnUtc))
            .ToList();
    }

    // La traza de AccesosLecturaInbound la inserta la propia función en la sentencia que da la lectura. Dentro de una
    // transacción del llamante, su rollback la borraría y quedaría una lectura sin registro: se rechaza antes de llamar,
    // tanto la transacción de EF como una ambiental (System.Transactions), en la que Npgsql se alista solo.
    private void ExigirFueraDeTransaccion()
    {
        if (dbContext.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException(
                "La lectura Inbound entre Tenants deja su traza en AccesosLecturaInbound y no puede ir dentro de una " +
                "transacción: un rollback del llamante borraría la traza de una lectura que sí se dio. Llámala fuera de la transacción.");
    }

    // Forma de las filas que devuelve la función: los nombres de propiedad son los de sus columnas de salida.
    private sealed class FilaAsignacion
    {
        public Guid AsignacionId { get; init; }
        public Guid TrabajadorId { get; init; }
        public string Nombre { get; init; } = string.Empty;
        public string Apellidos { get; init; } = string.Empty;
        public string? Dni { get; init; }
        public string Estado { get; init; } = string.Empty;
        public Guid CentroId { get; init; }
        public DateTime AsignadaEnUtc { get; init; }
        public DateTime? DecididaEnUtc { get; init; }
    }
}
