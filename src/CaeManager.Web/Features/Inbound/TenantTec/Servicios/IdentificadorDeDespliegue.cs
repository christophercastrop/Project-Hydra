using System.Collections;
using CaeManager.Application.Inbound.ConsentimientoLectura;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>
/// Qué despliegue es este, para <see cref="DisponibilidadAutorizacionUnica"/> y
/// <see cref="CaeManager.Application.Inbound.AccesoFisico.Comprobar.DisponibilidadReconocimientoMedicoEnPorteria"/>. La configuración trata como la misma clave
/// <c>Despliegue__Identificador</c>, <c>DESPLIEGUE__IDENTIFICADOR</c> y <c>Despliegue:Identificador</c>, y en Linux pueden coexistir
/// con valores distintos: cuál gana depende del orden en que se lean. Por eso se miran todas las variables del proceso y todos
/// los orígenes de configuración, y si no dicen lo mismo se responde «produccion», que está siempre cerrado.
/// </summary>
public static class IdentificadorDeDespliegue
{
    // Los prefijos que el host recorta al leer el entorno.
    private static readonly string[] Prefijos = ["ASPNETCORE_", "DOTNET_"];

    public static string? Leer(IConfiguration configuracion, IDictionary variables)
    {
        var valores = new HashSet<string>(StringComparer.Ordinal);
        foreach (DictionaryEntry variable in variables)
            if (EsLaClave((string)variable.Key))
                valores.Add((string?)variable.Value ?? string.Empty);

        if (configuracion is IConfigurationRoot raiz)
            foreach (var origen in raiz.Providers)
                if (origen.TryGet(DisponibilidadAutorizacionUnica.ClaveDespliegue, out var valor))
                    valores.Add(valor ?? string.Empty);

        if (configuracion[DisponibilidadAutorizacionUnica.ClaveDespliegue] is { } efectivo)
            valores.Add(efectivo);

        return valores.Count > 1 ? DisponibilidadAutorizacionUnica.DespliegueProduccion : valores.SingleOrDefault();
    }

    private static bool EsLaClave(string variable)
    {
        var clave = variable.Replace("__", ":", StringComparison.Ordinal);
        return Prefijos.Append(string.Empty).Any(p =>
            string.Equals(clave, p + DisponibilidadAutorizacionUnica.ClaveDespliegue, StringComparison.OrdinalIgnoreCase));
    }
}
