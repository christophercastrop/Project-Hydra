using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Usuarios;
using CaeManager.Domain.Inbound.ControlAcceso;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ControlAcceso.Queries.ObtenerMisCentrosDeControlAcceso;

/// <summary>La portería de un Centro asignado. Tras la baja solo se pueden cerrar entradas abiertas.</summary>
public record CentroDeControlAccesoDto(Guid CentroId, string Nombre)
{
    public bool SoloSalida { get; init; }
    /// <summary>Aviso de gestión. Su ausencia no garantiza que el Centro esté vacío.</summary>
    public bool HayEntradasAbiertas { get; init; }
}

/// <summary>
/// Los Centros de portería de quien consulta (AF-01): solo los que el Gestor CAE le asignó (<c>UsuarioControlAccesoCentro</c>) y que
/// siguen vigentes o tienen entradas abiertas en el Tenant activo. Sin el rol efectivo de portería, sin <see cref="CapacidadInbound.ControlarAcceso"/>,
/// sin usuario o sin asignaciones, lista vacía, sin decir cuál de las condiciones falla. Nunca aparece un Centro sin asignar. Es el
/// usuario actual, nunca un parámetro: nadie pregunta por los Centros de otro.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerMisCentrosDeControlAccesoQuery : IRequest<IReadOnlyList<CentroDeControlAccesoDto>>;

public class ObtenerMisCentrosDeControlAccesoQueryHandler(
    IUsuarioControlAccesoCentroRepository repositorio,
    ICentrosQueryContext centros,
    ICurrentUserService currentUserService,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerMisCentrosDeControlAccesoQuery, IReadOnlyList<CentroDeControlAccesoDto>>
{
    public async Task<IReadOnlyList<CentroDeControlAccesoDto>> Handle(
        ObtenerMisCentrosDeControlAccesoQuery request, CancellationToken cancellationToken)
    {
        // Los roles con escritura también pueden controlar el acceso, pero no heredan la portería de un rol anterior.
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ControlarAcceso, cancellationToken)
            || await currentUserService.ObtenerRolEfectivoAsync() != AutoridadSobreCuentas.RolControlAcceso)
            return [];

        if (await currentUserService.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return [];

        var asignados = (await repositorio.ObtenerDeUsuarioAsync(usuarioId, cancellationToken))
            .Select(a => a.CentroId)
            .ToList();
        if (asignados.Count == 0)
            return [];

        var resultado = await centros.Centros
            .Where(c => asignados.Contains(c.Id) && !c.EstaEliminado)
            .OrderBy(c => c.Nombre)
            .Select(c => new CentroDeControlAccesoDto(c.Id, c.Nombre))
            .ToListAsync(cancellationToken);

        var pendientes = asignados.Except(resultado.Select(c => c.CentroId)).ToArray();
        if (pendientes.Length == 0)
            return resultado;

        var deBaja = await repositorio.CentrosDeBajaConEntradasAbiertasAsync(pendientes, cancellationToken);
        foreach (var id in pendientes)
            if (deBaja.TryGetValue(id, out var nombre))
                resultado.Add(new CentroDeControlAccesoDto(id, nombre) { SoloSalida = true });

        return resultado.OrderBy(c => c.Nombre).ToList();
    }
}
