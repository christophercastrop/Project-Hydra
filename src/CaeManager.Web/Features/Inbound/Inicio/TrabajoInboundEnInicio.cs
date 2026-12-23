using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.Inicio;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Features.Inbound.Validacion;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Features.Inbound.Inicio;

/// <summary>
/// Qué trabajo de Inbound tiene en el Inicio quien mira: validar documentos o controlar la entrada de sus Centros. Es la
/// única comprobación de los dos bloques del Inicio y del aviso de cartera (<see cref="ITrabajoPropioEnInicio"/>), para
/// que no puedan divergir. Las condiciones son las del menú y las de cada página de destino.
/// </summary>
public sealed class TrabajoInboundEnInicio(
    ILineaInboundVigente linea,
    IAutorizacionInbound autorizacion,
    PuertaAccesoDatos puerta,
    IOptions<OpcionesValidacionInbound> opciones,
    AuthenticationStateProvider autenticacion) : ITrabajoPropioEnInicio
{
    public async Task<bool> PuedeValidarAsync(CancellationToken token) =>
        opciones.Value.Habilitado && await linea.EstaVigenteAsync(token)
        && await puerta.EjecutarAsync(async () =>
            await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, token)
            && await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, token), token);

    public async Task<bool> ControlaLaEntradaAsync(CancellationToken token) =>
        (await autenticacion.GetAuthenticationStateAsync()).User.IsInRole(Roles.ControlAcceso)
        && await linea.EstaVigenteAsync(token);

    public async Task<bool> LoTieneAsync(CancellationToken cancellationToken) =>
        await ControlaLaEntradaAsync(cancellationToken) || await PuedeValidarAsync(cancellationToken);
}
