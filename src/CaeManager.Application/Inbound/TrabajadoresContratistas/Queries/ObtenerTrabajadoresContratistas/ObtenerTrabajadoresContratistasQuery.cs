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
    Guid AsignacionId, Guid ContratoAccesoId, Guid CentroId, EstadoAsignacionTrabajadorContrato Estado);

/// <param name="EmpresaContratistaId">La Empresa contratista del contrato, en el Tenant TCE.</param>
/// <param name="Dni">Completo si alguna de sus asignaciones está Confirmada (D7); null si no.</param>
public sealed record TrabajadorContratistaDto(
    Guid TrabajadorId, Guid EmpresaContratistaId, string Nombre, string Apellidos, string? Dni,
    IReadOnlyList<AsignacionDeTrabajadorContratistaDto> Asignaciones);

/// <summary>Los Trabajadores de las Empresas contratistas asignados a los contratos de acceso visibles del Tenant TCE.</summary>
[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerTrabajadoresContratistasQuery : IRequest<IReadOnlyList<TrabajadorContratistaDto>?>;

/// <summary>
/// Reúne las asignaciones de cada contrato vinculado del ámbito efectivo. No lee el Tenant TEC por su cuenta: pide cada contrato
/// a <see cref="ObtenerAsignacionesContratoAccesoQuery"/>, que comprueba otra vez la capacidad, el lado de gestión, el contrato
/// y el Centro, y deja su traza. Sin <see cref="CapacidadInbound.GestionarInbound"/> o fuera del lado de gestión responde
/// <c>null</c>. Un contrato que deja de verse a mitad de la lectura no aporta filas. No puede ir dentro de una transacción.
/// </summary>
public sealed class ObtenerTrabajadoresContratistasQueryHandler(
    IContratosAccesoQueryContext contratosContext,
    IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound,
    ISender mediador)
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
            .Select(c => new { c.Id, c.EmpresaContratistaId })
            .ToListAsync(cancellationToken);

        var filas = new List<(Guid ContratoId, Guid EmpresaId, AsignacionContratoAccesoDto Fila)>();
        foreach (var contrato in contratos)
        {
            // De una en una: cada lectura reserva y consume su propia traza sobre la misma conexión.
            var asignaciones = await mediador.Send(new ObtenerAsignacionesContratoAccesoQuery(contrato.Id), cancellationToken);
            filas.AddRange((asignaciones ?? []).Select(a => (contrato.Id, contrato.EmpresaContratistaId, a)));
        }

        return filas
            .GroupBy(f => (f.Fila.TrabajadorId, f.EmpresaId))
            .Select(g => new TrabajadorContratistaDto(
                g.Key.TrabajadorId, g.Key.EmpresaId, g.First().Fila.Nombre, g.First().Fila.Apellidos,
                g.Select(f => f.Fila.Dni).FirstOrDefault(d => d is not null),
                g.Select(f => new AsignacionDeTrabajadorContratistaDto(
                    f.Fila.AsignacionId, f.ContratoId, f.Fila.CentroId, f.Fila.Estado)).ToList()))
            .OrderBy(t => t.Apellidos, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(t => t.Nombre, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(t => t.TrabajadorId)
            .ToList();
    }
}
