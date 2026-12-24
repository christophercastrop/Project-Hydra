using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Web.Components.Inicio;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Features.Inbound.Validacion;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Features.Inbound.Inicio;

/// <summary>
/// Si quien mira tiene en el Inicio las tareas de validación de Inbound. Es la única comprobación del bloque «Tu trabajo de
/// hoy» y del aviso de cartera (<see cref="ITrabajoPropioEnInicio"/>), para que no puedan divergir.
/// </summary>
public sealed class TrabajoInboundEnInicio(
    ILineaInboundVigente linea,
    IAutorizacionInbound autorizacion,
    PuertaAccesoDatos puerta,
    IOptions<OpcionesValidacionInbound> opciones) : ITrabajoPropioEnInicio
{
    public async Task<bool> LoTieneAsync(CancellationToken cancellationToken) =>
        opciones.Value.Habilitado && await linea.EstaVigenteAsync(cancellationToken)
        && await puerta.EjecutarAsync(async () =>
            await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken)
            && await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken), cancellationToken);
}