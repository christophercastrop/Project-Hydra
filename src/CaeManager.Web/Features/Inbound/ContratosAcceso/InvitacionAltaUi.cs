using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEstadoInvitacionAltaTec;
using CaeManager.Domain.Inbound.ContratosAcceso;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso;

/// <summary>
/// Cómo se presenta la invitación al alta de la Empresa contratista en la ficha y en la Vista rápida: cuándo se ofrece, con qué rótulo
/// y qué se dice de su estado. Una sola tabla para que las dos no se contradigan. No comprueba el rol ni el estado del contrato.
/// </summary>
public static class InvitacionAltaUi
{
    /// <summary>Una fallida solo se reintenta con su versión: sin ella el servidor no distingue el reintento de un duplicado.</summary>
    public static bool PuedeEnviar(EstadoInvitacionAltaTecDto? invitacion) =>
        invitacion is { Habilitada: true, PuedeEnviar: true, SinContacto: false }
        && (invitacion.Estado is null or EstadoInvitacionAltaTecInbound.Pendiente
            || invitacion is { Estado: EstadoInvitacionAltaTecInbound.Fallida, Version: not null });

    public static bool EsReintento(EstadoInvitacionAltaTecDto? invitacion) => invitacion?.Estado == EstadoInvitacionAltaTecInbound.Fallida;

    public static string ClaveBoton(EstadoInvitacionAltaTecDto? invitacion) => EsReintento(invitacion) ? "InvReintentar" : "InvEnviar";

    /// <summary>Por qué no se puede enviar una invitación que aún no salió. Nulo si se puede, si ya salió o si la opción está apagada.</summary>
    public static string? ClaveMotivo(EstadoInvitacionAltaTecDto? invitacion) => invitacion switch
    {
        not { Habilitada: true, Estado: null or EstadoInvitacionAltaTecInbound.Pendiente or EstadoInvitacionAltaTecInbound.Fallida } => null,
        { Motivo: MotivoSinInvitacionAltaTec.EmpresaFuera } => "InvEmpresaFuera",
        { SinContacto: true } => "InvSinContacto",
        { Motivo: MotivoSinInvitacionAltaTec.SinIdentificacionFiscal } => "InvSinIdentificacion",
        _ => null,
    };

    public static string? ClaveEstado(EstadoInvitacionAltaTecDto? invitacion, bool puedeInvitar) => invitacion?.Estado switch
    {
        EstadoInvitacionAltaTecInbound.Pendiente when puedeInvitar => "InvPendiente",
        EstadoInvitacionAltaTecInbound.Enviada => "InvEnviada",
        EstadoInvitacionAltaTecInbound.Fallida => "InvFallida",
        EstadoInvitacionAltaTecInbound.ResultadoIncierto => "InvIncierta",
        _ => null,
    };
}
