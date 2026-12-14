using System.Reflection;
using CaeManager.Domain.Operaciones;
using CaeManager.Web.Services.Autorizacion;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Components.Layout;

/// <summary>
/// A dónde vuelve el selector de Tenant de la cabecera tras cambiar de Tenant beneficiario
/// (contrato del selector, § 4.4: «Cambiar desde una ficha lleva a la lista de esa entidad en el
/// Tenant nuevo, nunca a la misma ficha»).
/// <para>
/// Una ruta con un Id en el camino (<c>/trabajadores/{id}</c>, <c>/clientes/{id}/lectura-ia</c>,
/// <c>/documentos/tipos/{id}</c>, <c>/plantillas/{id}/editar</c>…) es una ficha del Tenant que se
/// deja: en el nuevo no existe, y volver a ella pintaba el estado vacío de «sin acceso». Se vuelve a
/// la lista del mismo árbol, que es el primer segmento del camino. Cualquier otra ruta se conserva tal
/// cual. La consulta nunca sobrevive: los filtros con Ids del Tenant anterior no valen en el nuevo (I14).
/// </para>
/// <para>
/// Solo decide la navegación tras un cambio de contexto pedido por el usuario. No es autoridad ni
/// toca la autorización: el POST a <c>/cuenta/cliente-activo</c> revalida el Tenant igual que antes,
/// y abrir una ficha de otro Tenant pegando su URL sigue pintando el mismo estado vacío (§ 4.5).
/// </para>
/// </summary>
public static class RutaTrasCambioDeTenant
{
    /// <summary>
    /// La ruta local a la que volver, sin consulta ni fragmento. <paramref name="camino"/> es el
    /// camino absoluto de la página actual (p. ej. <c>new Uri(NavigationManager.Uri).AbsolutePath</c>);
    /// si trae consulta o fragmento, se descartan.
    /// </summary>
    public static string Calcular(string? camino)
    {
        if (string.IsNullOrWhiteSpace(camino))
            return "/";

        var sinConsulta = camino.Split('?', '#')[0];
        var segmentos = sinConsulta.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (!segmentos.Any(s => Guid.TryParse(s, out _)))
            return sinConsulta.StartsWith('/') ? sinConsulta : "/" + sinConsulta;

        // El árbol /plataforma/… (Plano de Plataforma) no tiene página propia en /plataforma ni lista de
        // incidentes de seguridad todavía: una ficha suya vuelve al inicio.
        if (Guid.TryParse(segmentos[0], out _) || segmentos[0].Equals(ArbolPlataforma, StringComparison.OrdinalIgnoreCase))
            return "/";

        // El árbol /inbound/… no tiene página en /inbound: agrupa varias listas (/inbound/contratos,
        // /inbound/requerimientos, /inbound/quien-lee) que cuelgan del segundo segmento. La ficha de una de ellas
        // (/inbound/contratos/{id}, /inbound/requerimientos/{id}/subir) vuelve a su lista; /inbound/{guid} o /inbound
        // a secas vuelven al inicio, porque /inbound no es una página. La portería de un Centro (/inbound/porteria/{id},
        // AF-07) no cuelga de una lista /inbound/porteria: su única entrada es «Mis Centros» (/inbound/control-acceso),
        // y a ella vuelve.
        if (segmentos[0].Equals(ArbolInbound, StringComparison.OrdinalIgnoreCase))
        {
            if (segmentos.Length > 1 && segmentos[1].Equals(RamaPorteria, StringComparison.OrdinalIgnoreCase))
                return ListaDeLaPorteria;
            return segmentos.Length > 1 && !Guid.TryParse(segmentos[1], out _) ? "/" + segmentos[0] + "/" + segmentos[1] : "/";
        }

        return "/" + segmentos[0];
    }

    /// <summary>
    /// La ruta de <see cref="Calcular(string?)"/> para una entrada del selector con su papel (D-4). Con papel Inbound,
    /// solo se conserva si la página de esa ruta se abre con papel Inbound (las de Inbound y las marcadas como abiertas,
    /// el mismo criterio que <see cref="NucleoCerradoConPapelInboundAuthorizationHandler"/> y
    /// <see cref="PaginaDeOutboundPorPapelAuthorizationHandler"/>); si no, o si la ruta no es de una página conocida,
    /// se vuelve al inicio, que está abierto con papel Inbound. Así elegir «Empresa X · Inbound» desde /trabajadores no
    /// aterriza en «Acceso denegado». Sin papel o con Outbound, la de siempre. Como el resto de esta clase, solo decide
    /// la navegación: los handlers siguen siendo los que niegan.
    /// </summary>
    public static string Calcular(string? camino, ServicioCae? papelDestino)
    {
        var ruta = Calcular(camino);
        return papelDestino == ServicioCae.Inbound && !SeAbreConPapelInbound(ruta) ? "/" : ruta;
    }

    /// <summary>
    /// La plantilla literal tiene prioridad sobre una con parámetros opcionales omitidos.
    /// Las fichas de la paleta se resuelven por su propio Id, nunca por la página del listado.
    /// </summary>
    public static Type? PaginaDe(string ruta)
    {
        var camino = "/" + AdmisionDeDestinos.Normalizar(ruta);
        if (Paginas.Value.TryGetValue(camino, out var exacta)) return exacta;

        var barra = camino.LastIndexOf('/');
        return Guid.TryParse(camino.AsSpan(barra + 1), out _)
            ? Paginas.Value.GetValueOrDefault(camino[..barra] + "/{guid}")
            : null;
    }

    public static bool SeAbreConPapelInbound(string ruta) =>
        PaginaDe(ruta) is { } pagina
        && !NucleoCerradoConPapelInboundAuthorizationHandler.SeCierraConPapelInbound(pagina)
        && !PaginaDeOutboundPorPapelAuthorizationHandler.EsPaginaDeOutbound(pagina);

    private static readonly Lazy<IReadOnlyDictionary<string, Type>> Paginas = new(() =>
    {
        var paginas = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);
        var opcionales = new List<(string Ruta, Type Tipo)>();
        foreach (var tipo in typeof(RutaTrasCambioDeTenant).Assembly.GetTypes())
            foreach (var ruta in tipo.GetCustomAttributes<RouteAttribute>(inherit: false))
            {
                var segmentos = ruta.Template.Split('/', StringSplitOptions.RemoveEmptyEntries);
                var primero = Array.FindIndex(segmentos, s => s.StartsWith('{'));
                if (primero < 0)
                    paginas.TryAdd("/" + string.Join('/', segmentos), tipo);
                else if (primero == segmentos.Length - 1 && segmentos[primero].EndsWith(":guid}", StringComparison.OrdinalIgnoreCase))
                    paginas.TryAdd("/" + string.Join('/', segmentos[..primero]) + "/{guid}", tipo);
                else if (segmentos[primero..].All(s => s.StartsWith('{') && s.EndsWith("?}", StringComparison.Ordinal)))
                    opcionales.Add(("/" + string.Join('/', segmentos[..primero]), tipo));
            }
        foreach (var grupo in opcionales.GroupBy(p => p.Ruta, StringComparer.OrdinalIgnoreCase))
            if (grupo.Count() == 1) paginas.TryAdd(grupo.Key, grupo.Single().Tipo);
        return paginas;
    });

    private const string ArbolPlataforma = "plataforma";
    private const string ArbolInbound = "inbound";
    private const string RamaPorteria = "porteria";
    private const string ListaDeLaPorteria = "/inbound/control-acceso";
}
