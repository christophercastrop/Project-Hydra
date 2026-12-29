using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerLecturaInbound;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Services;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace CaeManager.Web.Features.Inbound.Validacion;

/// <summary>
/// El archivo de un Documento original del Tenant de la Empresa contratista (Tenant TEC), pedido desde la pantalla de
/// validación del Gestor CAE del Tenant TCE (demo Inbound P6). Es una ruta aparte de <c>/documentos/{id}/archivo</c>: esa
/// sirve Documentos del propio Tenant y, con papel Inbound, sigue cerrada (B-02b, O-1 (b)); esta solo sirve lo que la
/// autorización de lectura del Tenant TEC concede, por <see cref="ObtenerArchivoParaValidarInboundQuery"/>.
///
/// <para>
/// Falla cerrado con 404 en todo lo que dependa del Documento, sin un byte del archivo ni cabecera de descarga (en la
/// aplicación, <c>UseStatusCodePagesWithReExecute</c> pinta la página genérica de «no encontrado», igual para toda negativa
/// y para un Id que no existe, como en <c>/documentos/{id}/archivo</c>): la validación apagada
/// (<see cref="OpcionesValidacionInbound"/>), sin <c>ValidarInbound</c> o <c>LeerInbound</c>, fuera de la Asignación de
/// Cartera, o un Documento no autorizado, revocado, sustituido, de un tipo de salud sin marca o de un contrato de otro
/// Tenant TCE: la respuesta no dice si existe. Cada apertura que da lectura deja su fila <c>Apertura</c> en
/// <c>AccesosLecturaInbound</c> del Tenant TEC, escrita por la propia función de la base, con los mismos datos que el
/// <c>Listado</c>. Cabeceras como la de Outbound: sin caché, <c>inline</c> con nombre, y el <c>nosniff</c> de toda la
/// aplicación.
/// </para>
///
/// <para>
/// El visor de la pantalla (<c>VisorDocumentoValidacion</c>) pide esta misma ruta con <c>visor</c>: misma consulta, mismo acceso
/// y misma fila <c>Apertura</c> que la descarga. Solo la respuesta que le entrega un PDF, un JPEG o un PNG se puede incrustar, y
/// solo en el mismo origen; la descarga, toda negativa y cualquier otro tipo siguen con el <c>X-Frame-Options: DENY</c> de la
/// aplicación. Sin <c>Accept-Ranges</c>, para que el lector de PDF del navegador no vuelva a pedir el archivo por trozos: cada
/// petición es una apertura registrada.
/// </para>
/// </summary>
public static class ArchivoValidacionInboundEndpoints
{
    public const string Plantilla = "/inbound/validacion/contratos/{contratoAccesoId:guid}/documentos/{documentoId:guid}/archivo";

    /// <summary>Los roles de la pantalla de validación (<c>PaginaValidacionDocumento</c>); Application vuelve a decidir con el rol efectivo.</summary>
    public const string RolesQueValidan = $"{Roles.Administrador},{Roles.DireccionCae},{Roles.CoordinadorCae},{Roles.GestorCae}";

    /// <summary>
    /// La ruta concreta, a partir de <see cref="Plantilla"/>: un único literal de ruta en el fichero, el que cataloga
    /// <c>EndpointsQueSirvenBinariosEstanCatalogadosTests</c>.
    /// </summary>
    public static string Ruta(Guid contratoAccesoId, Guid documentoId) =>
        Plantilla
            .Replace("{contratoAccesoId:guid}", contratoAccesoId.ToString(), StringComparison.Ordinal)
            .Replace("{documentoId:guid}", documentoId.ToString(), StringComparison.Ordinal);

    /// <summary>
    /// La misma ruta con el identificador de apertura de una pantalla: al terminar de entregar el archivo se anota su huella en
    /// <see cref="AperturasValidacionInbound"/>. No concede nada; sin él se sirve igual y no se anota.
    /// </summary>
    public static string Ruta(Guid contratoAccesoId, Guid documentoId, Guid apertura) =>
        $"{Ruta(contratoAccesoId, documentoId)}?apertura={apertura}";

    /// <summary>
    /// La dirección de descarga de una pantalla (la que lleva su apertura), pedida por su visor. El identificador solo sirve
    /// para contarle a ese visor qué ha pasado con su petición (<see cref="AperturasValidacionInbound.AvisarAlVisor"/>): no concede nada.
    /// </summary>
    public static string ParaVisor(string rutaConApertura, Guid visor) => $"{rutaConApertura}&visor={visor}";

    /// <summary>
    /// Lista cerrada: el PDF y las imágenes que admite la subida, según el tipo que entrega el servidor. Un tipo que pueda
    /// ejecutar contenido (HTML, SVG, XML) o desconocido no se incrusta.
    /// </summary>
    private static bool SeIncrusta(string tipoMime) => tipoMime is "application/pdf" or "image/jpeg" or "image/png";

    public static IEndpointRouteBuilder MapArchivoValidacionInboundEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // Solo la cookie de sesión, como /documentos/{id}/archivo: ni token de extensión ni clave de la API.
        endpoints.MapGet(Plantilla, ServirAsync)
            .RequireAuthorization(new AuthorizeAttribute
            {
                AuthenticationSchemes = IdentityConstants.ApplicationScheme,
                Roles = RolesQueValidan,
            });
        return endpoints;
    }

    /// <summary>Manejador con nombre, y no una lambda, para probarlo sin levantar el host (como <c>DocumentosEndpoints</c>).</summary>
    public static async Task<IResult> ServirAsync(
        Guid contratoAccesoId, Guid documentoId, HttpContext contexto, ISender mediator,
        IOptions<OpcionesValidacionInbound> opciones, ILoggerFactory fabricaRegistro,
        [FromServices] AperturasValidacionInbound aperturas, [FromServices] ICurrentUserService usuarioActual,
        [FromServices] IMedidorPaginasPdf medidor, CancellationToken cancellationToken, Guid? apertura = null, Guid? visor = null)
    {
        // Apagada, ni se lee: la apertura deja traza en el Tenant TEC, como el listado de la cola.
        if (!opciones.Value.Habilitado)
            return Results.NotFound();

        ContenidoArchivoInboundDto? archivo;
        try
        {
            archivo = await mediator.Send(new ObtenerArchivoParaValidarInboundQuery(contratoAccesoId, documentoId), cancellationToken);
        }
        catch (Exception ex) when (ErroresLecturaSensible.EsMapeable(ex))
        {
            // Sin contexto firmado (42501) o un fallo transitorio: 403 o 503 sin cuerpo, como Outbound. No depende del Documento.
            return ErroresLecturaSensible.Responder(contexto, ex, documentoId,
                fabricaRegistro.CreateLogger(typeof(ArchivoValidacionInboundEndpoints).FullName!));
        }

        if (archivo is null)
            return Results.NotFound();

        // Dentro de un iframe, un tipo que el navegador no pinta se descargaría solo: no sale ningún byte y la pantalla ofrece
        // la descarga, que sí lo entrega. La lectura ya ha dejado su apertura, y la descarga deja otra: el tipo
        // solo se conoce al leer. Es el caso de un DOCX, que la subida admite.
        if (visor is { } sinIncrustar && !SeIncrusta(archivo.TipoMime))
        {
            aperturas.AvisarAlVisor(sinIncrustar, EntregaAlVisor.NoSeIncrusta);
            // Sin esto la canalización volvería a ejecutar la petición y pintaría la página de «no encontrado» dentro del iframe.
            if (contexto.Features.Get<IStatusCodePagesFeature>() is { } paginasDeEstado)
                paginasDeEstado.Enabled = false;
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        }

        // El lector nativo también emite load con ciertos PDF dañados o protegidos.
        // Comprobar la apertura en el proceso aislado. Un fallo deja pendiente la decisión.
        if (visor is { } lector && apertura.HasValue && archivo.TipoMime == "application/pdf")
        {
            var paginas = await medidor.MedirAsync(archivo.Contenido, cancellationToken);
            if (paginas.EsFallido || paginas.Valor.Count == 0)
            {
                aperturas.AvisarAlVisor(lector, EntregaAlVisor.Cortada);
                return Results.StatusCode(StatusCodes.Status422UnprocessableEntity);
            }
        }

        CabecerasArchivoSensible.ProhibirCache(contexto);

        // En línea y con nombre propio, como Outbound: el enlace de descarga lleva el atributo download y el navegador lo
        // aplica sobre inline. El nombre no lleva nada del Tenant TEC: ni la referencia del almacén ni el Trabajador o la Empresa a la que se refiere
        // el Documento.
        var disposicion = new ContentDispositionHeaderValue("inline");
        disposicion.SetHttpFileName("documento" + Extension(archivo.TipoMime));
        contexto.Response.Headers.ContentDisposition = disposicion.ToString();

        var entrega = Results.File(archivo.Contenido, archivo.TipoMime);
        Action? alTerminar = null, alCortarse = null;
        string? huellaEntregada = null;
        if (apertura is { } pantalla && await usuarioActual.ObtenerUsuarioActualIdAsync() is { } usuarioId)
        {
            var huella = aperturas.Empezar(usuarioId, pantalla, contratoAccesoId, documentoId, archivo.Contenido);
            huellaEntregada = huella;
            var completar = visor is { } id
                ? aperturas.PrepararVisor(id, usuarioId, pantalla, documentoId, huella) : null;
            alTerminar = () =>
            {
                aperturas.Terminar(usuarioId, pantalla, contratoAccesoId, documentoId, huella);
                completar?.Invoke();
            };
        }

        if (visor is { } incrustado)
        {
            contexto.PermitirIncrustacionEnMismoOrigen();
            var inicio = archivo.TipoMime == "application/pdf" ? EntregaAlVisor.Empezada : EntregaAlVisor.ImagenEmpezada;
            aperturas.AvisarAlVisor(incrustado, inicio, huellaEntregada);
            alCortarse = () => aperturas.AvisarAlVisor(incrustado, EntregaAlVisor.Cortada);
        }

        return new EntregaCompleta(entrega, alTerminar, alCortarse);
    }

    /// <summary>
    /// Avisa de que terminó solo si el servidor acabó de escribir la respuesta. Si la conexión se corta antes, la entrega lanza o
    /// deja cancelada la petición, y avisa del corte. Los últimos bytes pueden quedar en el búfer de salida: no prueba que llegaran al navegador.
    /// </summary>
    private sealed class EntregaCompleta(IResult entrega, Action? alTerminar, Action? alCortarse) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            var completa = false;
            try
            {
                await entrega.ExecuteAsync(httpContext);
                if (httpContext.RequestAborted.IsCancellationRequested)
                    return;
                await httpContext.Response.Body.FlushAsync(httpContext.RequestAborted);
                completa = !httpContext.RequestAborted.IsCancellationRequested;
            }
            finally
            {
                (completa ? alTerminar : alCortarse)?.Invoke();
            }
        }
    }

    internal static string Extension(string tipoMime) => tipoMime switch
    {
        "application/pdf" => ".pdf",
        "image/jpeg" => ".jpg",
        "image/png" => ".png",
        _ => string.Empty,
    };
}
