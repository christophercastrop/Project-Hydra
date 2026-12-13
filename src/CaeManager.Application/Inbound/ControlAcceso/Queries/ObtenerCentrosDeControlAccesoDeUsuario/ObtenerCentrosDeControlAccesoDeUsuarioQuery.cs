using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ControlAcceso.Queries.ObtenerMisCentrosDeControlAcceso;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Inbound.ControlAcceso;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ControlAcceso.Queries.ObtenerCentrosDeControlAccesoDeUsuario;

/// <summary>
/// Los Centros asignados a una persona con el rol «Control de acceso», para el drawer de asignación de la gestión de usuarios
/// (AF-01). Pide <see cref="CapacidadInbound.GestionarInbound"/>, como el comando que los cambia; sin ella, lista vacía. Solo
/// devuelve Centros del Tenant activo dentro del ámbito efectivo, incluidas las bajas para poder retirar su asignación.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerCentrosDeControlAccesoDeUsuarioQuery(Guid UsuarioId) : IRequest<IReadOnlyList<CentroDeControlAccesoDto>>;

public class ObtenerCentrosDeControlAccesoDeUsuarioQueryHandler(
    IUsuarioControlAccesoCentroRepository repositorio,
    ICentrosQueryContext centros,
    IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerCentrosDeControlAccesoDeUsuarioQuery, IReadOnlyList<CentroDeControlAccesoDto>>
{
    public async Task<IReadOnlyList<CentroDeControlAccesoDto>> Handle(
        ObtenerCentrosDeControlAccesoDeUsuarioQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return [];

        var alcance = await alcanceDatos.ObtenerCentroIdsParaGestionAsync(cancellationToken);
        var asignados = (await repositorio.ObtenerDeUsuarioAsync(request.UsuarioId, cancellationToken))
            .Select(a => a.CentroId)
            .ToList();
        if (asignados.Count == 0)
            return [];

        var gestionables = asignados.Where(id => alcance is null || alcance.Contains(id)).ToList();
        var resultado = await centros.Centros
            .Where(c => gestionables.Contains(c.Id) && !c.EstaEliminado)
            .OrderBy(c => c.Nombre)
            .Select(c => new CentroDeControlAccesoDto(c.Id, c.Nombre))
            .ToListAsync(cancellationToken);

        var pendientes = asignados.Except(resultado.Select(c => c.CentroId)).ToArray();
        if (pendientes.Length == 0)
            return resultado;

        var bajas = await CentrosDeBajaDePorteria.GestionablesAsync(repositorio, alcanceDatos, pendientes, cancellationToken);
        // El indicador abarca todo el Centro. Solo se puede mostrar a quien ya puede leer la bitácora sin recorte por contrato.
        var abiertas = bajas.Count > 0
            && await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken)
            && await alcanceDatos.ClientesEmpresarialesVisiblesAsync(cancellationToken) is null
            ? await repositorio.CentrosDeBajaConEntradasAbiertasAsync(bajas.Keys.ToArray(), cancellationToken)
            : null;
        foreach (var (id, nombre) in bajas)
            resultado.Add(new CentroDeControlAccesoDto(id, nombre)
            {
                SoloSalida = true,
                HayEntradasAbiertas = abiertas?.ContainsKey(id) == true
            });

        return resultado.OrderBy(c => c.Nombre).ToList();
    }
}
