using CaeManager.Application.Inbound.ConfiguracionTenant;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Web.Features.Inbound.Configuracion.Recursos;
using MediatR;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.Configuracion.Gobierno;

public sealed class ConfiguracionCadenasInboundConBackend(
    ISender mediador, IStringLocalizer<TextosCadenasInbound> textos) : IConfiguracionCadenasInbound
{
    public async Task<ConfiguracionCadenasInbound?> ObtenerAsync(int? antesDeVersion = null, CancellationToken cancellationToken = default)
    {
        var datos = await mediador.Send(new ObtenerConfiguracionInboundQuery { AntesDeVersion = antesDeVersion }, cancellationToken);
        if (datos is null) return null;

        var nombres = datos.Cadenas.ToDictionary(c => c.Codigo, c => Rotulo(c.Cadena.ToString()));
        nombres[CambioConfiguracionInbound.CodigoAltaPorCif] = textos["AltaPorCif"];
        var cadenas = datos.Cadenas.Select(c => new CadenaConfigurada(
            c.Cadena, nombres[c.Codigo], Rotulo(c.Modo.ToString()),
            c.Cadena != CadenaInbound.DocumentoCaducado ? textos["Pendiente"]
                : c.Modo == ModoCadena.Apagada ? textos["SinRegistro"] : textos["SoloRegistro"])).ToList();

        var historial = datos.Historial.Select(c => new CambioDeAjusteInbound(
            c.VersionNueva, c.CambiadoEnUtc, nombres.GetValueOrDefault(c.Ajuste) ?? textos["Desconocido"],
            Rotulo(c.ValorAnterior), Rotulo(c.ValorNuevo))).ToList();
        return new ConfiguracionCadenasInbound(datos.NumeroVersion, datos.EsPorOmision, cadenas, historial,
            historial.Count == ObtenerConfiguracionInboundQuery.MaximoCambiosHistorial && historial[^1].Version > 1
                ? historial[^1].Version : null);
    }

    private string Rotulo(string clave)
    {
        var texto = textos[clave];
        return texto.ResourceNotFound ? textos["Desconocido"] : texto;
    }
}
