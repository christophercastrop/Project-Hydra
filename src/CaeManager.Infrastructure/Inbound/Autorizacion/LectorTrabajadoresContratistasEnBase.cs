using CaeManager.Application.Inbound.TrabajadoresContratistas.Queries.ObtenerTrabajadoresContratistas;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

/// <inheritdoc cref="ILectorTrabajadoresContratistas" />
/// <remarks>
/// Con el mismo mecanismo que <see cref="LectorAsignacionesContratoTceEnBase"/>: reserva la traza en una sentencia en
/// autocommit, que la confirma, y lee con el testigo, que la función consume. Las dos llamadas tienen que ir en transacciones
/// distintas, así que rechaza toda transacción del llamante (<c>LectoresInboundGuardadosTests</c>). Si se pierde la respuesta
/// de una lectura que ya consumió el testigo, el reintento sale vacío: falla cerrado.
/// </remarks>
public class LectorTrabajadoresContratistasEnBase(CaeManagerDbContext dbContext) : ILectorTrabajadoresContratistas
{
    public async Task<IReadOnlyList<TrabajadorDelContratoLeido>> TrabajadoresDelContratoAsync(
        Guid contratoAccesoId, CancellationToken cancellationToken = default)
    {
        ExigirFueraDeTransaccion();
        var testigo = (await dbContext.Database.SqlQuery<Guid?>($"SELECT public.app_inbound_reservar_lectura('Asignaciones', {contratoAccesoId}, NULL) AS \"Value\"").ToListAsync(cancellationToken)).Single();
        if (testigo is not { } reserva)
            return [];
        var filas = await dbContext.Database.SqlQuery<FilaTrabajador>($"SELECT * FROM public.app_inbound_tce_trabajadores_del_contrato({contratoAccesoId}, {reserva})").ToListAsync(cancellationToken);
        return filas
            .Select(f => new TrabajadorDelContratoLeido(
                f.AsignacionId, f.TrabajadorId, f.Nombre, f.Apellidos, f.Dni, f.Estado, f.CentroId, f.Puesto, f.Version, f.Corregible)
            {
                Retirada = f.Retirada,
            })
            .ToList();
    }

    private void ExigirFueraDeTransaccion()
    {
        if (dbContext.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException(
                "La lectura Inbound entre Tenants reserva su traza en AccesosLecturaInbound antes de leer y no puede ir dentro " +
                "de una transacción: la reserva tiene que estar confirmada antes de la lectura. Llámala fuera de la transacción.");
    }

    // Forma de las filas que devuelve la función: los nombres de propiedad son los de sus columnas de salida.
    private sealed class FilaTrabajador
    {
        public Guid? AsignacionId { get; init; }
        public Guid TrabajadorId { get; init; }
        public string Nombre { get; init; } = string.Empty;
        public string Apellidos { get; init; } = string.Empty;
        public string? Dni { get; init; }
        public string? Estado { get; init; }
        public Guid? CentroId { get; init; }
        public string? Puesto { get; init; }
        public Guid? Version { get; init; }
        public bool Corregible { get; init; }
        public bool Retirada { get; init; }
    }
}