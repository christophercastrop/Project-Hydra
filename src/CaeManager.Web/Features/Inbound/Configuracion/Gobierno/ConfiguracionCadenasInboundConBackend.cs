using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial;
using CaeManager.Application.Inbound.ConfiguracionTenant;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Web.Features.Inbound.Configuracion.Recursos;
using MediatR;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.Configuracion.Gobierno;

public sealed class ConfiguracionCadenasInboundConBackend(
    ISender mediador, IAutorizacionInbound autorizacion, PuertaAccesoDatos puerta,
    IStringLocalizer<TextosCadenasInbound> textos) : IConfiguracionCadenasInbound
{
    public async Task<ConfiguracionCadenasInbound?> ObtenerAsync(int? antesDeVersion = null, CancellationToken cancellationToken = default)
    {
        var datos = await mediador.Send(new ObtenerConfiguracionInboundQuery { AntesDeVersion = antesDeVersion }, cancellationToken);
        if (datos is null) return null;

        var puedeCambiar = await puerta.EjecutarAsync(
            () => autorizacion.TieneAsync(CapacidadInbound.GobernarInbound, cancellationToken), cancellationToken);
        var nombres = datos.Cadenas.ToDictionary(c => c.Codigo, c => Rotulo(c.Cadena.ToString()));
        nombres[CambioConfiguracionInbound.CodigoAltaPorCif] = textos["AltaPorCif"];
        nombres[CambioConfiguracionInbound.CodigoRechazoNoVisualizables] = textos["RechazoNoVisualizables"];
        var cadenas = datos.Cadenas.Select(c => new CadenaConfigurada(
            c.Cadena, nombres[c.Codigo], c.Modo, Rotulo(c.Modo.ToString()),
            c.Cadena != CadenaInbound.DocumentoCaducado ? textos["Pendiente"]
                : c.Modo == ModoCadena.Apagada ? textos["SinRegistro"] : textos["SoloRegistro"])).ToList();

        var historial = datos.Historial.Select(c => new CambioDeAjusteInbound(
            c.VersionNueva, c.CambiadoEnUtc, nombres.GetValueOrDefault(c.Ajuste) ?? textos["Desconocido"],
            Rotulo(c.ValorAnterior), Rotulo(c.ValorNuevo))).ToList();
        return new ConfiguracionCadenasInbound(datos.NumeroVersion, datos.EsPorOmision, cadenas, historial,
            historial.Count == ObtenerConfiguracionInboundQuery.MaximoCambiosHistorial && historial[^1].Version > 1
                ? historial[^1].Version : null, puedeCambiar, datos.RechazarAutomaticamenteDocumentosNoVisualizables);
    }

    public async Task<ResultadoCambioCadena> CambiarModoAsync(
        CadenaInbound cadena, ModoCadena modo, int versionEsperada, CancellationToken cancellationToken = default) =>
        Traducir(await mediador.Send(new CambiarInterruptorCadenaInboundCommand(cadena, modo, versionEsperada), cancellationToken));

    public async Task<ResultadoCambioCadena> CambiarRechazoNoVisualizablesAsync(
        bool rechazar, int versionEsperada, CancellationToken cancellationToken = default) =>
        Traducir(await mediador.Send(new CambiarRechazoNoVisualizablesCommand(rechazar, versionEsperada), cancellationToken));

    private static ResultadoCambioCadena Traducir(CaeManager.Domain.Common.Result resultado)
    {
        if (resultado.EsExitoso) return ResultadoCambioCadena.Guardado;
        if (resultado.Error.Equals(ConfiguracionInboundErrores.Conflicto)) return ResultadoCambioCadena.Conflicto;
        if (resultado.Error.Equals(AutorizacionInboundErrores.SinCapacidad)) return ResultadoCambioCadena.SinPermiso;
        if (resultado.Error.Equals(ErroresPuertaLineaInbound.SinLineaInbound) || resultado.Error.Equals(ConfiguracionInboundErrores.SinLineaInbound))
            return ResultadoCambioCadena.SinLineaInbound;
        return resultado.Error.Codigo switch
        {
            "Contexto.SeleccionObsoleta" => ResultadoCambioCadena.SeleccionObsoleta,
            "Tenant.Suspendido" or "Comercial.Suspendido" => ResultadoCambioCadena.OrganizacionSuspendida,
            "Comercial.SoloLectura" => ResultadoCambioCadena.SoloLecturaComercial,
            "Autorizacion.SoloLectura" => ResultadoCambioCadena.RolSoloLectura,
            "Autorizacion.SesionPrivilegiadaSoloLectura" => ResultadoCambioCadena.SesionPrivilegiadaSoloLectura,
            _ => ResultadoCambioCadena.Rechazado,
        };
    }

    private string Rotulo(string clave)
    {
        var texto = textos[clave];
        return texto.ResourceNotFound ? textos["Desconocido"] : texto;
    }
}
