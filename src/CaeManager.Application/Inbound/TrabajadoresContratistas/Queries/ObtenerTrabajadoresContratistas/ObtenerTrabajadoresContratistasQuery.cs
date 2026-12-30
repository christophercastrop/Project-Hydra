using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.TrabajadoresContratistas.Queries.ObtenerTrabajadoresContratistas;

/// <summary>Una asignación del Trabajador a un contrato de acceso visible para el actor.</summary>
public sealed record AsignacionDeTrabajadorContratistaDto(
    Guid AsignacionId, Guid ContratoAccesoId, Guid CentroId, EstadoAsignacionTrabajadorContrato Estado)
{
    public bool Retirada { get; init; }
}

/// <summary>Lo que hace falta para corregir la ficha.</summary>
/// <param name="ContratoAccesoId">El contrato que da la relación con el Trabajador.</param>
/// <param name="Version">La versión leída: si cambia antes de guardar, la corrección se rechaza.</param>
/// <param name="AdmiteAsignar">
/// Falso si la única relación es una asignación por confirmar: permite corregir, no asignarlo a otro contrato (R2).
/// </param>
public sealed record CorreccionDeTrabajadorContratistaDto(Guid ContratoAccesoId, Guid Version, bool AdmiteAsignar);

/// <param name="EmpresaContratistaId">La Empresa contratista del contrato, en el Tenant TCE.</param>
/// <param name="Dni">
/// Completo si alguna de sus asignaciones está Confirmada (D7). Con la escritura disponible, también si espera confirmación o es
/// un alta propia sin asignar (R2). Null si no.
/// </param>
/// <param name="Asignaciones">Vacía en un alta propia que aún no se ha asignado.</param>
/// <param name="Correccion">Null si no se puede corregir, siempre así con la escritura apagada.</param>
public sealed record TrabajadorContratistaDto(
    Guid TrabajadorId, Guid EmpresaContratistaId, string Nombre, string Apellidos, string? Dni,
    IReadOnlyList<AsignacionDeTrabajadorContratistaDto> Asignaciones, string? Puesto = null,
    CorreccionDeTrabajadorContratistaDto? Correccion = null);

/// <summary>Los Trabajadores de las Empresas contratistas asignados a los contratos de acceso visibles del Tenant TCE.</summary>
[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerTrabajadoresContratistasQuery : IRequest<IReadOnlyList<TrabajadorContratistaDto>?>;

/// <summary>
/// Reúne los Trabajadores de cada contrato vinculado del ámbito efectivo. Con la escritura apagada
/// (<see cref="DisponibilidadEscrituraTrabajadoresContratistas"/>, o sin registrar) pide cada contrato a
/// <see cref="ObtenerAsignacionesContratoAccesoQuery"/>, que comprueba otra vez la capacidad, el lado de gestión, el contrato y
/// el Centro. Este listado solo copia el DNI de una asignación Confirmada. Encendida, comprueba el Centro y lee por
/// <see cref="ILectorTrabajadoresContratistas"/>. Las dos dejan su traza. Sin <see cref="CapacidadInbound.GestionarInbound"/> o
/// fuera del lado de gestión responde <c>null</c>. Un contrato que deja de verse a mitad de la lectura no aporta filas. No
/// puede ir dentro de una transacción.
/// </summary>
public sealed class ObtenerTrabajadoresContratistasQueryHandler(
    IContratosAccesoQueryContext contratosContext,
    IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound,
    ISender mediador,
    ILectorTrabajadoresContratistas lector,
    DisponibilidadEscrituraTrabajadoresContratistas? disponibilidad = null)
    : IRequestHandler<ObtenerTrabajadoresContratistasQuery, IReadOnlyList<TrabajadorContratistaDto>?>
{
    public async Task<IReadOnlyList<TrabajadorContratistaDto>?> Handle(
        ObtenerTrabajadoresContratistasQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return null;
        if (!await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return null;

        var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(
            contratosContext.ContratosAcceso.AsNoTracking().Where(c => c.TenantContratistaId != null),
            alcanceDatos, cancellationToken);
        var contratos = await visibles
            .OrderBy(c => c.Id)
            .Select(c => new { c.Id, c.EmpresaContratistaId, c.CentroId })
            .ToListAsync(cancellationToken);

        var conEscritura = disponibilidad is { Disponible: true };
        var filas = new List<Fila>();
        foreach (var contrato in contratos)
        {
            // De una en una: cada lectura reserva y consume su propia traza sobre la misma conexión.
            if (conEscritura)
            {
                if (!await alcanceDatos.CentroVisibleAsync(contrato.CentroId, cancellationToken))
                    continue;
                var leidas = await lector.TrabajadoresDelContratoAsync(contrato.Id, cancellationToken);
                filas.AddRange(leidas.Select(l => DeLectura(contrato.Id, contrato.EmpresaContratistaId, l)));
            }
            else
            {
                var asignaciones = await mediador.Send(new ObtenerAsignacionesContratoAccesoQuery(contrato.Id), cancellationToken);
                filas.AddRange((asignaciones ?? []).Select(a => new Fila(contrato.EmpresaContratistaId, a.TrabajadorId, a.Nombre,
                    a.Apellidos, a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada ? a.Dni : null,
                    new AsignacionDeTrabajadorContratistaDto(a.AsignacionId, contrato.Id, a.CentroId, a.Estado))));
            }
        }

        return filas
            .GroupBy(f => (f.TrabajadorId, f.EmpresaId))
            .Select(g =>
            {
                // Los datos y la versión con la que se corrigen salen de la misma lectura: cada contrato se lee aparte y la Empresa
                // contratista puede cambiar al Trabajador entre dos. Primero, la relación que además permite asignar a otro contrato.
                var ficha = g.OrderByDescending(f => f.Correccion is not null)
                    .ThenByDescending(f => f.Correccion is { AdmiteAsignar: true })
                    .ThenBy(f => f.Correccion?.ContratoAccesoId)
                    .ThenByDescending(f => f.Dni is not null)
                    .First();
                return new TrabajadorContratistaDto(
                    g.Key.TrabajadorId, g.Key.EmpresaId, ficha.Nombre, ficha.Apellidos, ficha.Dni,
                    g.Select(f => f.Asignacion).OfType<AsignacionDeTrabajadorContratistaDto>().ToList(),
                    ficha.Puesto, ficha.Correccion);
            })
            .OrderBy(t => t.Apellidos, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(t => t.Nombre, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(t => t.TrabajadorId)
            .ToList();
    }

    private static Fila DeLectura(Guid contratoId, Guid empresaId, TrabajadorDelContratoLeido leida)
    {
        AsignacionDeTrabajadorContratistaDto? asignacion = null;
        if (leida is { AsignacionId: { } asignacionId, CentroId: { } centroId })
        {
            asignacion = Enum.TryParse<EstadoAsignacionTrabajadorContrato>(leida.Estado, out var estado)
                ? new AsignacionDeTrabajadorContratistaDto(asignacionId, contratoId, centroId, estado) { Retirada = leida.Retirada }
                : throw new InvalidOperationException($"La asignación {asignacionId} tiene un estado inesperado: {leida.Estado}.");
        }

        var correccion = leida is { Retirada: false, Corregible: true, Version: { } version }
            ? new CorreccionDeTrabajadorContratistaDto(
                contratoId, version, asignacion?.Estado != EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar)
            : null;
        return new Fila(empresaId, leida.TrabajadorId, leida.Nombre, leida.Apellidos,
            leida.Retirada ? null : leida.Dni, asignacion, leida.Retirada ? null : leida.Puesto, correccion);
    }

    private sealed record Fila(
        Guid EmpresaId, Guid TrabajadorId, string Nombre, string Apellidos, string? Dni,
        AsignacionDeTrabajadorContratistaDto? Asignacion, string? Puesto = null, CorreccionDeTrabajadorContratistaDto? Correccion = null);
}