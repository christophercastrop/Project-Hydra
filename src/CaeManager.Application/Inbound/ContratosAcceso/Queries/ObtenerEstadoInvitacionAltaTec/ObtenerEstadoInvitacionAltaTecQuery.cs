using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using MediatR;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEstadoInvitacionAltaTec;

[AreaDelEncargo("ContratosAcceso")]
public record ObtenerEstadoInvitacionAltaTecQuery(Guid ContratoAccesoId) : IRequest<EstadoInvitacionAltaTecDto?>;

public sealed record EstadoInvitacionAltaTecDto(
    EstadoInvitacionAltaTecInbound? Estado, Guid? Version, bool SinContacto, bool PuedeEnviar, bool Habilitada);

public sealed class ObtenerEstadoInvitacionAltaTecQueryHandler(
    IContratoAccesoRepository contratos,
    IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound,
    PuedeConsultarInvitacionesAltaTec puedeConsultarInvitaciones,
    IInvitacionAltaTecRepository invitaciones,
    ICorreoInvitacionAltaTec correo)
    : IRequestHandler<ObtenerEstadoInvitacionAltaTecQuery, EstadoInvitacionAltaTecDto?>
{
    public async Task<EstadoInvitacionAltaTecDto?> Handle(
        ObtenerEstadoInvitacionAltaTecQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken)
            || !puedeConsultarInvitaciones()
            || !await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return null;

        var contrato = await contratos.ObtenerPorIdAsync(request.ContratoAccesoId, cancellationToken);
        if (contrato is null || !await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken))
            return null;

        var invitacion = await invitaciones.ObtenerAsync(contrato.Id, cancellationToken);
        var sinContacto = contrato.ContactoCorreo is not { } direccion || !CorreoDeContacto.TieneFormatoValido(direccion);
        var habilitada = correo.Habilitado;
        var puedeEnviar = habilitada && !sinContacto && contrato.EstaAbierto && contrato.TenantContratistaId is null
            && invitacion?.Estado is null or EstadoInvitacionAltaTecInbound.Pendiente or EstadoInvitacionAltaTecInbound.Fallida;
        return new(invitacion?.Estado, invitacion?.Version, sinContacto, puedeEnviar, habilitada);
    }
}
