using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.InvitarAlAltaTec;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using MediatR;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEstadoInvitacionAltaTec;

[AreaDelEncargo("ContratosAcceso")]
public record ObtenerEstadoInvitacionAltaTecQuery(Guid ContratoAccesoId) : IRequest<EstadoInvitacionAltaTecDto?>;

/// <summary>Con <paramref name="Motivo"/>, qué falta para poder invitar además del contacto, que va en <paramref name="SinContacto"/>.</summary>
public sealed record EstadoInvitacionAltaTecDto(
    EstadoInvitacionAltaTecInbound? Estado, Guid? Version, bool SinContacto, bool PuedeEnviar, bool Habilitada,
    MotivoSinInvitacionAltaTec? Motivo = null);

public enum MotivoSinInvitacionAltaTec
{
    /// <summary>La Empresa contratista del contacto ya no participa en el contrato de acceso.</summary>
    EmpresaFuera,

    /// <summary>La Empresa contratista no tiene una identificación fiscal válida, o quien mira no puede leerla: no se dice cuál.</summary>
    SinIdentificacionFiscal,
}

public sealed class ObtenerEstadoInvitacionAltaTecQueryHandler(
    IContratoAccesoRepository contratos,
    IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound,
    PuedeConsultarInvitacionesAltaTec puedeConsultarInvitaciones,
    IInvitacionAltaTecRepository invitaciones,
    ICorreoInvitacionAltaTec correo,
    ISender sender)
    : IRequestHandler<ObtenerEstadoInvitacionAltaTecQuery, EstadoInvitacionAltaTecDto?>
{
    public async Task<EstadoInvitacionAltaTecDto?> Handle(
        ObtenerEstadoInvitacionAltaTecQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken)
            || !puedeConsultarInvitaciones()
            || !await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return null;

        var contrato = await contratos.ObtenerConParticipacionesPorIdAsync(request.ContratoAccesoId, cancellationToken);
        if (contrato is null || !await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken))
            return null;

        var invitacion = await invitaciones.ObtenerAsync(contrato.Id, cancellationToken);
        var sinContacto = contrato.ContactoCorreo is not { } direccion || !CorreoDeContacto.TieneFormatoValido(direccion);
        var habilitada = correo.Habilitado;
        var seOfrece = habilitada && contrato.EstaAbierto && contrato.TenantContratistaId is null
            && invitacion?.Estado is null or EstadoInvitacionAltaTecInbound.Pendiente or EstadoInvitacionAltaTecInbound.Fallida;
        MotivoSinInvitacionAltaTec? motivo = null;
        if (seOfrece && !contrato.SigueLaEmpresaDelContacto())
            motivo = MotivoSinInvitacionAltaTec.EmpresaFuera;
        // Sin una identificación fiscal válida el comando rechaza el envío: tampoco se ofrece. El CIF solo se lee si es lo que falta.
        else if (seOfrece && !sinContacto
            && await CifParaInvitarAlAltaTec.ObtenerAsync(sender, contrato.Id, cancellationToken) is null)
            motivo = MotivoSinInvitacionAltaTec.SinIdentificacionFiscal;
        return new(invitacion?.Estado, invitacion?.Version, sinContacto, seOfrece && !sinContacto && motivo is null, habilitada, motivo);
    }
}
