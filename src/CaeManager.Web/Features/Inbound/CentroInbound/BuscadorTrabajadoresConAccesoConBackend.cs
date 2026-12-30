using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Web.Features.BusquedaGlobal;
using CaeManager.Web.Features.Inbound.CentroInbound.Recursos;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using MediatR;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.CentroInbound;

/// <summary>
/// Trabajadores de Empresas contratistas para la paleta, con <see cref="BuscarTrabajadoresConAccesoQuery"/>, que decide el alcance.
/// Un fallo se propaga para que la paleta no lo muestre como «sin resultados». Si falta valorar el Perfil del Trabajador,
/// la fila remite a la ficha del Centro.
/// </summary>
public sealed class BuscadorTrabajadoresConAccesoConBackend(
    IMediator mediator, IStringLocalizer<TextosContratosAcceso> textos, IStringLocalizer<TextosCentroInbound> textosDelCentro)
    : IBuscadorTrabajadoresConAcceso
{
    public async Task<TrabajadoresConAccesoEncontrados> BuscarAsync(string termino, CancellationToken cancellationToken)
    {
        var resultado = await mediator.Send(new BuscarTrabajadoresConAccesoQuery(termino), cancellationToken);
        return new TrabajadoresConAccesoEncontrados(
            resultado.Trabajadores.Select(t => new TrabajadorConAccesoEncontrado(
                t.TrabajadorId, t.CentroId, t.Nombre, t.EmpresaContratista ?? textos["EmpresaNoDisponible"].Value, t.Centro,
                textosDelCentro[t.Estado switch
                {
                    null => "ConsultarEnLaFicha",
                    EstadoAptitudInbound.Apto => nameof(EstadoAptitudInbound.Apto),
                    EstadoAptitudInbound.EnTolerancia => "VencidoEnTolerancia",
                    _ => "NoApto",
                }].Value)).ToList(),
            resultado.HayMas)
        {
            Incompleta = resultado.Incompleta,
            SoloPorNombre = resultado.SoloPorNombre,
        };
    }
}
