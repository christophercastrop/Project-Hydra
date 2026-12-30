using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

/// <inheritdoc cref="ILectorAsignacionesContratoTce" />
/// <remarks>
/// Por funciones <c>SECURITY DEFINER</c> y no por EF: la asignación y el Trabajador son del Tenant TEC y la RLS los oculta a la
/// conexión del Tenant TCE. Solo pasa el identificador del contrato, parametrizado por EF; el Tenant lector, el usuario y el
/// Tenant de origen los toman las funciones del contexto firmado. Traza confirmada antes de entregar datos
/// (<c>AnadeLecturaAsignacionesConTestigo</c>): primero reserva la traza con <c>app_inbound_reservar_lectura</c>, en una
/// sentencia en autocommit que la confirma, y después lee con <c>app_inbound_tce_asignaciones_del_contrato_v2</c> y el
/// testigo, que solo entrega filas si la reserva ya está confirmada y la consume. El testigo no sale de este método. Las dos
/// llamadas tienen que ir en transacciones distintas, así que, como <see cref="LectorDocumentosInboundEnBase"/>, rechaza toda
/// transacción del llamante (<c>LectoresInboundGuardadosTests</c>). Hueco declarado: las dos llamadas van por la estrategia de
/// reintentos de EF; si se pierde la respuesta de una lectura que ya consumió el testigo, el reintento lo encuentra consumido
/// y la lista sale vacía. Falla cerrado: una lista vacía, una traza confirmada y ningún dato de más.
/// </remarks>
public class LectorAsignacionesContratoTceEnBase(CaeManagerDbContext dbContext) : ILectorAsignacionesContratoTce
{
    public async Task<IReadOnlyList<AsignacionContratoTceLeida>> AsignacionesDelContratoAsync(
        Guid contratoAccesoId, CancellationToken cancellationToken = default)
    {
        ExigirFueraDeTransaccion();
        var testigo = (await dbContext.Database.SqlQuery<Guid?>($"SELECT public.app_inbound_reservar_lectura('Asignaciones', {contratoAccesoId}, NULL) AS \"Value\"").ToListAsync(cancellationToken)).Single();
        if (testigo is not { } reserva)
            return [];
        var filas = await dbContext.Database.SqlQuery<FilaAsignacion>($"SELECT * FROM public.app_inbound_tce_asignaciones_del_contrato_v2({contratoAccesoId}, {reserva})").ToListAsync(cancellationToken);
        return filas
            .Select(f => new AsignacionContratoTceLeida(
                f.AsignacionId, f.TrabajadorId, f.Nombre, f.Apellidos, f.Dni, f.Estado, f.CentroId, f.AsignadaEnUtc, f.DecididaEnUtc)
            {
                EmpresaEmpleadora = f.EmpresaEmpleadora,
                ReferenciaEmpleadora = f.ReferenciaEmpleadora,
            })
            .ToList();
    }

    // La reserva confirma la traza en su propia transacción y la lectura solo entrega datos si esa transacción ya terminó
    // confirmada. Dentro de una transacción del llamante las dos irían en la misma: la lectura no daría filas, y un rollback
    // borraría la traza. Se rechaza antes de llamar, tanto la transacción de EF como una ambiental (System.Transactions), en
    // la que Npgsql se alista solo.
    private void ExigirFueraDeTransaccion()
    {
        if (dbContext.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException(
                "La lectura Inbound entre Tenants reserva su traza en AccesosLecturaInbound antes de leer y no puede ir dentro " +
                "de una transacción: la reserva tiene que estar confirmada antes de la lectura. Llámala fuera de la transacción.");
    }

    // Forma de las filas que devuelve la función: los nombres de propiedad son los de sus columnas de salida.
    private sealed class FilaAsignacion
    {
        public Guid AsignacionId { get; init; }
        public Guid TrabajadorId { get; init; }
        public string Nombre { get; init; } = string.Empty;
        public string Apellidos { get; init; } = string.Empty;
        public string? Dni { get; init; }
        public string? EmpresaEmpleadora { get; init; }
        public string? ReferenciaEmpleadora { get; init; }
        public string Estado { get; init; } = string.Empty;
        public Guid CentroId { get; init; }
        public DateTime AsignadaEnUtc { get; init; }
        public DateTime? DecididaEnUtc { get; init; }
    }
}
