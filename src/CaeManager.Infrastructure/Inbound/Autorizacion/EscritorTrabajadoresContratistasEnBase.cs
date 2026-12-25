using CaeManager.Application.Inbound.TrabajadoresContratistas.Commands;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

/// <inheritdoc cref="IEscritorTrabajadoresContratistas" />
/// <remarks>
/// Por funciones <c>SECURITY DEFINER</c> y no por EF: el Trabajador es del Tenant TEC y la RLS lo oculta a la conexión del
/// Tenant TCE. Todos los valores van como parámetros. Corre en la conexión y la transacción del contexto, así que el cambio, su
/// registro y la comprobación posterior del ámbito se confirman o se deshacen juntos. Traduce 42501 a
/// <see cref="RespuestaEscrituraTrabajador.Denegado"/> y 54000 a <see cref="RespuestaEscrituraTrabajador.LimiteDeIntentos"/>;
/// cualquier otro error se propaga, incluido el interbloqueo que repite <c>ITransaccionDeComando</c>.
/// </remarks>
public class EscritorTrabajadoresContratistasEnBase(CaeManagerDbContext dbContext) : IEscritorTrabajadoresContratistas
{
    // Las mismas claves y en el mismo orden que la decisión de una asignación: un solo sitio para el bloqueo de cartera.
    public Task<IReadOnlySet<Guid>> BloquearCarteraAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
        new DecisorAsignacionTrabajadorTceEnBase(dbContext).BloquearCarteraAsync(usuarioId, cancellationToken);

    public Task<EscrituraTrabajadorLeida> DarDeAltaAsync(
        Guid contratoAccesoId, Guid trabajadorId, DatosTrabajadorContratista datos, TipoContratacion tipoContratacion,
        IReadOnlyList<DestinoTrabajadorContratista> destinos, ViaDeRegistro via, CancellationToken cancellationToken = default)
    {
        var (contratos, asignaciones) = Separar(destinos);
        var tipo = (int)tipoContratacion;
        var nombreVia = via.Via.ToString();
        return LeerAsync(dbContext.Database.SqlQuery<FilaEscritura>($"SELECT resultado AS \"Resultado\", destinos_pendientes AS \"DestinosPendientes\" FROM public.app_inbound_tce_alta_trabajador({contratoAccesoId}, {trabajadorId}, {datos.Nombre}, {datos.Apellidos}, {datos.Dni}, {datos.Puesto}::text, {tipo}, {contratos}, {asignaciones}, {nombreVia}, {via.Id}::uuid)"), cancellationToken);
    }

    public Task<EscrituraTrabajadorLeida> CorregirAsync(
        Guid contratoAccesoId, Guid trabajadorId, Guid version, DatosTrabajadorContratista datos,
        IReadOnlyList<DestinoTrabajadorContratista> destinos, ViaDeRegistro via, CancellationToken cancellationToken = default)
    {
        var (contratos, asignaciones) = Separar(destinos);
        var nombreVia = via.Via.ToString();
        return LeerAsync(dbContext.Database.SqlQuery<FilaEscritura>($"SELECT resultado AS \"Resultado\", destinos_pendientes AS \"DestinosPendientes\" FROM public.app_inbound_tce_corregir_trabajador({contratoAccesoId}, {trabajadorId}, {version}, {datos.Nombre}, {datos.Apellidos}, {datos.Dni}, {datos.Puesto}::text, {contratos}, {asignaciones}, {nombreVia}, {via.Id}::uuid)"), cancellationToken);
    }

    private static (Guid[] Contratos, Guid[] Asignaciones) Separar(IReadOnlyList<DestinoTrabajadorContratista> destinos) =>
        ([.. destinos.Select(d => d.ContratoAccesoId)], [.. destinos.Select(d => d.AsignacionId)]);

    private static async Task<EscrituraTrabajadorLeida> LeerAsync(
        IQueryable<FilaEscritura> consulta, CancellationToken cancellationToken)
    {
        FilaEscritura fila;
        try
        {
            fila = (await consulta.ToListAsync(cancellationToken)).Single();
        }
        catch (PostgresException excepcion) when (excepcion.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            return new EscrituraTrabajadorLeida(RespuestaEscrituraTrabajador.Denegado, []);
        }
        catch (PostgresException excepcion) when (excepcion.SqlState == PostgresErrorCodes.ProgramLimitExceeded)
        {
            return new EscrituraTrabajadorLeida(RespuestaEscrituraTrabajador.LimiteDeIntentos, []);
        }

        return Enum.TryParse<RespuestaEscrituraTrabajador>(fila.Resultado, out var leida)
            && leida is not (RespuestaEscrituraTrabajador.Denegado or RespuestaEscrituraTrabajador.LimiteDeIntentos)
                ? new EscrituraTrabajadorLeida(leida, fila.DestinosPendientes ?? [])
                : throw new InvalidOperationException($"La escritura del Trabajador devolvió una respuesta inesperada: {fila.Resultado}.");
    }

    // Forma de la fila que devuelven las dos funciones.
    private sealed class FilaEscritura
    {
        public string Resultado { get; init; } = string.Empty;
        public Guid[]? DestinosPendientes { get; init; }
    }
}