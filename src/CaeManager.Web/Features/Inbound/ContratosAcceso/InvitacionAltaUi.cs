using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEstadoInvitacionAltaTec;
using CaeManager.Domain.Inbound.ContratosAcceso;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso;

/// <summary>
/// Cómo se presenta la invitación al alta de la Empresa contratista en la ficha y en la Vista rápida: cuándo se ofrece, con qué rótulo
/// y qué se dice tras un fallo. Una sola tabla para que las dos no se contradigan. No comprueba el rol ni el estado del contrato.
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

    public static bool FaltaContacto(EstadoInvitacionAltaTecDto? invitacion) => invitacion is
    { Habilitada: true, SinContacto: true, Estado: null or EstadoInvitacionAltaTecInbound.Pendiente or EstadoInvitacionAltaTecInbound.Fallida };

    public static string? ClaveEstado(EstadoInvitacionAltaTecDto? invitacion, bool puedeInvitar) => invitacion?.Estado switch
    {
        EstadoInvitacionAltaTecInbound.Pendiente when puedeInvitar => "InvPendiente",
        EstadoInvitacionAltaTecInbound.Enviada => "InvEnviada",
        EstadoInvitacionAltaTecInbound.Fallida => "InvFallida",
        EstadoInvitacionAltaTecInbound.ResultadoIncierto => "InvIncierta",
        _ => null,
    };

    /// <summary>El aviso tras un envío fallido y su relectura. Un fallo que el estado releído ya cuenta no lleva aviso propio.</summary>
    public static string? ClaveAvisoTrasFallo(string? codigoFallo, EstadoInvitacionAltaTecDto? releida) => codigoFallo switch
    {
        null => null,
        _ when releida is null => "InvNoDisponible",
        "Email.EnvioCerrado" or "Email.NoConfigurado" or "Email.ErrorApi" or "InvitacionAltaTec.YaSolicitada" => null,
        _ => "InvErrorEnvio",
    };

    /// <summary>Los fallos que cierran la invitación sin releer, con su aviso; null si hay que releer para saber si cabe un reintento.</summary>
    public static string? ClaveCierre(string codigoFallo) => codigoFallo switch
    {
        "InvitacionAltaTec.ResultadoIncierto" => "InvIncierta",
        "AutorizacionInbound.SinCapacidad" or "ContratoAcceso.NoEncontrado" or "Autorizacion.SoloLectura"
            or "Autorizacion.SesionPrivilegiadaSoloLectura" or "InvitacionAltaTec.NoDisponible" => "InvNoDisponible",
        _ => null,
    };
}
