using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso;

/// <summary>
/// Punto de entrada a la Vista rápida de un contrato de acceso para quien no es la lista (el alta, al terminar). El panel decide con sus
/// propias lecturas qué puede ver y hacer quien lo abre.
/// </summary>
public static class VistaRapidaContratoAcceso
{
    public static Task AbrirVistaRapidaDeContratoAsync(
        this ContextWorkspaceService workspace, Guid contratoAccesoId, IStringLocalizer<TextosContratosAcceso> textos) =>
        workspace.AbrirAsync(EntidadWorkspace.ContratoAcceso, contratoAccesoId, textos["Kicker"].Value, "informacion");
}
