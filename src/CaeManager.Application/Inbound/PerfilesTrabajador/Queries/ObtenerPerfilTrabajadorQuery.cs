using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using MediatR;

namespace CaeManager.Application.Inbound.PerfilesTrabajador.Queries;

[AreaDelEncargo("AutorizacionesLectura")]
public record ObtenerPerfilTrabajadorQuery(Guid TrabajadorId) : IRequest<PerfilTrabajadorDto?>;

public record PerfilTrabajadorDto(DeclaracionPerfilTrabajador? Vigente, DeclaracionPerfilTrabajador? Proxima, bool PuedeDeclarar);

public class ObtenerPerfilTrabajadorQueryHandler(
    IAutorizacionInbound autorizacionInbound,
    ICurrentUserService usuario,
    IAlcanceDatosService alcanceDatos,
    IPerfilTrabajadorRepository repositorio,
    TimeProvider reloj) : IRequestHandler<ObtenerPerfilTrabajadorQuery, PerfilTrabajadorDto?>
{
    public async Task<PerfilTrabajadorDto?> Handle(ObtenerPerfilTrabajadorQuery request, CancellationToken cancellationToken)
    {
        // Solo la ficha visible en el Tenant propietario. Esta lectura no cruza al Tenant TCE.
        if (await usuario.ObtenerPapelActivoAsync() is not (PapelActivo.TenantDeOrigen or PapelActivo.Outbound)
            || await usuario.ObtenerRolEfectivoAsync() is null
            || !await repositorio.ExisteTrabajadorDelTenantAsync(request.TrabajadorId, cancellationToken)
            || !await alcanceDatos.TrabajadorVisibleAsync(request.TrabajadorId, cancellationToken)
            || !await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return null;

        var puedeDeclarar = await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken)
            && await AutorizacionLecturaAutoridad.EsAdministradorAsync(usuario);
        var versiones = await repositorio.ObtenerDosUltimasAsync(request.TrabajadorId, cancellationToken);
        var hoy = DiaDeNegocio.Hoy(reloj);
        return new(versiones.FirstOrDefault(p => p.VigenteDesde <= hoy),
            versiones.FirstOrDefault(p => p.VigenteDesde > hoy), puedeDeclarar);
    }
}
