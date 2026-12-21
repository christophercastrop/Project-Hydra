using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Inbound.TenantTec.Recursos;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.TenantTec;

/// <summary>Cómo dicen la lista de «Mis contratos de acceso» y su Vista rápida lo que sabe un contrato recibido.</summary>
internal static class ContratoRecibidoUi
{
    /// <summary>
    /// La Vista rápida abierta vuelve a leer. Lo llama todo el que envía una decisión sobre contratos recibidos (la lista y el aviso
    /// de Inicio): el estado del contrato o la confirmación del Cliente empresarial pueden haber cambiado.
    /// </summary>
    public static void RefrescarVistaRapidaDeContratoRecibido(this ContextWorkspaceService workspace)
    {
        if (workspace.FrameActual is { Tipo: EntidadWorkspace.ContratoAccesoRecibido } abierta)
            workspace.NotificarEntidadGuardada(abierta.Tipo, abierta.EntidadId);
    }

    public static string ClaveEstado(EstadoContratoTec estado) => estado switch
    {
        EstadoContratoTec.PendienteDeAceptar => "McEstadoPendiente",
        EstadoContratoTec.Activo => "McEstadoActivo",
        EstadoContratoTec.Suspendido => "McEstadoSuspendido",
        EstadoContratoTec.Finalizado => "McEstadoFinalizado",
        EstadoContratoTec.Cancelado => "McEstadoCancelado",
        _ => "McEstadoRechazado",
    };

    public static string ClaveConfirmacion(ConfirmacionClienteTec confirmacion) => confirmacion switch
    {
        ConfirmacionClienteTec.Confirmado => "McClienteConfirmado",
        ConfirmacionClienteTec.Declinado => "McClienteDeclinado",
        _ => "McClienteSinConfirmar",
    };

    public static string Vigencia(ContratoAccesoTec contrato, IStringLocalizer<TextosInboundTenantTec> textos) => contrato.FechaFin is { } fin
        ? textos["McVigencia", PresentacionTenantTec.Fecha(contrato.FechaInicio), PresentacionTenantTec.Fecha(fin)]
        : textos["McVigenciaDesde", PresentacionTenantTec.Fecha(contrato.FechaInicio)];

    /// <summary>
    /// El motivo dice lo que el rótulo del estado no dice. Sin dato en la fila (por qué se suspendió, canceló o rechazó) no
    /// hay motivo. «Confirma antes al Cliente» es una instrucción: solo para quien puede decidir.
    /// </summary>
    public static string? Motivo(ContratoAccesoTec contrato, ConfirmacionClienteTec confirmacion, bool puedeDecidir, DateOnly hoy,
        IStringLocalizer<TextosInboundTenantTec> textos, IStringLocalizer<TextosVistaContratoRecibido> vista) => contrato.Estado switch
        {
            EstadoContratoTec.PendienteDeAceptar when puedeDecidir && confirmacion == ConfirmacionClienteTec.Declinado => textos["McConfirmaAntes"].Value,
            EstadoContratoTec.Activo or EstadoContratoTec.Suspendido when contrato.FechaFin < hoy => vista["MotivoFinPasado"].Value,
            _ => null,
        };
}
