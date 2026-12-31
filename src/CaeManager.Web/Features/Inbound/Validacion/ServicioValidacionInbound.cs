using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using CaeManager.Web.Features.Inbound.Validacion.Components;
using CaeManager.Web.Features.Inbound.Validacion.Recursos;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.Validacion;

/// <summary>
/// Puerto de las pantallas «Documentos por validar» y «Validación» (Tenant TCE). En la demo mínima
/// (<see cref="ServicioValidacionInboundConBackend"/>) tienen backend la cola, Validar, Rechazar y Marcar incompleto
/// uno a uno. Siguen sin él el veredicto del sistema (B-24), la propuesta de
/// la IA (B-26) y el lote (B-27). Antes de conectar el lote, hay que adaptar la barra y el diálogo de confirmación
/// para que exijan revisar el original completo en lugar de una muestra.
/// </summary>
public interface IServicioValidacionInbound
{
    /// <summary>La cola pendiente del Gestor CAE, filtrada, agrupada y paginada en el servidor.</summary>
    Task<RespuestaValidacion<ColaValidacion>> ObtenerColaAsync(ConsultaCola? consulta = null, CancellationToken cancellationToken = default);

    /// <summary>El documento abierto con su lectura previa, su historial y su propuesta.</summary>
    Task<RespuestaValidacion<DocumentoAValidar>> ObtenerDocumentoAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// La huella del archivo que esta pantalla tiene descargado completo, o nulo. La conclusión de un certificado se liga a ella
    /// al elegirla, y <see cref="ValidarAsync"/> la rechaza si después cambia.
    /// </summary>
    Task<string?> ObtenerHuellaDescargadaAsync(Guid id);

    /// <summary>La huella del último archivo que se empezó a entregar a esta pantalla, aunque no haya terminado, o nulo.</summary>
    Task<string?> ObtenerHuellaPedidaAsync(Guid id);

    /// <summary>
    /// La huella del último archivo de un documento sin conclusión que recibió completo esta pantalla, o nulo. El veredicto se liga
    /// a ella: sin huella no se registra, y tampoco si el original es ya otro.
    /// </summary>
    Task<string?> ObtenerHuellaEntregadaAsync(Guid id);

    /// <summary>La persona confirmó haber visto ese original en esta apertura del visor.</summary>
    Task<bool> LecturaConfirmadaAsync(Guid id, string huella);

    /// <summary>
    /// Avisa de cambios en las entregas y en la confirmación de lectura, hasta desechar lo que devuelve.
    /// El aviso puede llegar desde el hilo de la descarga, fuera del circuito.
    /// </summary>
    IDisposable AlCambiarDescarga(Action aviso);

    Task<RespuestaValidacion<VeredictoRegistrado>> ValidarAsync(SolicitudValidar solicitud, CancellationToken cancellationToken = default);

    Task<RespuestaValidacion<VeredictoRegistrado>> RechazarAsync(SolicitudRechazar solicitud, CancellationToken cancellationToken = default);

    /// <summary>Solo para un certificado de aptitud. Es firme, como su validación: no tiene plazo de Deshacer.</summary>
    Task<RespuestaValidacion<VeredictoRegistrado>> DevolverCertificadoAsync(SolicitudDevolverCertificado solicitud, CancellationToken cancellationToken = default);

    Task<RespuestaValidacion<VeredictoRegistrado>> MarcarIncompletoAsync(SolicitudMarcarIncompleto solicitud, CancellationToken cancellationToken = default);

    /// <summary>Deshace un veredicto dentro de los 10 s de plazo; pasado el plazo, el servidor lo rechaza.</summary>
    Task<RespuestaValidacion<VeredictoRegistrado>> DeshacerAsync(Guid veredictoId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Pide al servidor que aplique un veredicto cuyo plazo de Deshacer venció y lee en qué quedó. No lanza: si no se puede leer,
    /// <see cref="AplicacionVeredicto.SinComprobar"/>.
    /// </summary>
    Task<AplicacionVeredicto> AplicarVencidoAsync(Guid veredictoId);

    /// <summary>Las decisiones de la cartera que siguen sin aplicarse. Sin leer nada si la validación está apagada.</summary>
    Task<RespuestaValidacion<VeredictosSinAplicarInboundDto>> ObtenerSinAplicarAsync(int tramos = 1, CancellationToken cancellationToken = default);

    /// <summary>
    /// Pide cerrar una decisión que no se puede aplicar: el servidor intenta aplicarla antes. Si la respuesta se pierde, dice en qué
    /// quedó según el estado guardado.
    /// </summary>
    Task<RespuestaValidacion<CierreVeredictoInbound?>> CerrarSinAplicarAsync(Guid veredictoId);

    Task<RespuestaValidacion<LoteRegistrado>> ValidarLoteAsync(IReadOnlyList<Guid> documentoIds, CancellationToken cancellationToken = default);

    Task<RespuestaValidacion<LoteRegistrado>> DeshacerLoteAsync(Guid loteId, CancellationToken cancellationToken = default);
}

/// <summary>
/// La cola que el Gestor CAE tiene abierta: los documentos que dejó la lista tras filtrar y agrupar, en el orden en que los
/// ve. «Empezar a validar» y abrir una fila la rellenan; la pantalla de validación la recorre con Anterior y Siguiente.
/// Vive en el circuito del usuario y no guarda ningún dato del documento, solo identificadores.
/// </summary>
public sealed class ColaEnCursoValidacion
{
    private IReadOnlyList<Guid> _ids = [];

    public IReadOnlyList<Guid> Ids => _ids;

    public void Fijar(IEnumerable<Guid> ids) => _ids = [.. ids];

    public bool AbrirPrimero(IReadOnlyList<Guid> ids, NavigationManager navegacion)
    {
        if (ids.Count == 0)
            return false;

        Fijar(ids);
        navegacion.NavigateTo($"/inbound/validacion/{ids[0]}");
        return true;
    }

    public void Quitar(Guid id) => _ids = [.. _ids.Where(x => x != id)];
}

/// <summary>
/// Habilita la cola, el documento y los veredictos de Inbound. Apagado por defecto, lo enciende solo la clave
/// <c>Inbound:Validacion:Habilitado=true</c> (<c>Inbound__Validacion__Habilitado</c> en el entorno), en cualquier entorno,
/// sin mirar su nombre (DECISION_LOG 2026-11-17, entradas de los commits 2757bac y cc7e68e: «solo con la variable»; la
/// opción de arrancar staging como entorno «Staging» quedó sin efecto). Apagado, todo responde «no disponible» y no se lee
/// nada.
/// También abre la descarga del original del Tenant TEC desde la validación (<see cref="ArchivoValidacionInboundEndpoints"/>,
/// demo P6): apagado, esa ruta responde 404 sin leer nada, porque cada apertura deja traza en el Tenant TEC.
/// <para>
/// HUECO DECLARADO: la guarda de Development se quitó sin que se cumplan las dos condiciones que pedía, y de ellas queda
/// una. D-12 (quien subió un documento no puede validarlo) ya se aplica en el servidor: <c>app_inbound_documentos_autorizados</c>
/// marca la versión que subió quien lee (usuario efectivo o Actor real del autor, D-12.2; un autor nulo se puede validar,
/// D-12.1), y <c>RegistrarVeredictoInboundCommand</c>, <c>RegistrarEvidenciaInboundCommand</c> y
/// <c>ValidarEvidenciaInboundCommand</c> rechazan Validar con esa marca o bajo impersonación (<c>GuardaD12</c>, provisional
/// hasta que el contexto firmado lleve el Actor real). La decisión sobre el certificado es firme. Validar conserva la
/// conclusión y la copia. Devolver por fechas solo guarda el motivo fijo. Para los demás documentos, Validar, Rechazar y Marcar incompleto
/// dan un veredicto previo que se deshace en 10 s sin efectos; pasada la ventana, al materializarse, se registra la
/// evidencia y se copia el binario al Tenant TCE en el mismo guardado (DN-12 (a)), y esa copia no se borra. Producción usa
/// la misma imagen y queda protegida solo porque allí nunca se pone la clave: es una consecuencia
/// aceptada por Chris en 2757bac, no una propiedad del código.
/// </para>
/// </summary>
public sealed class OpcionesValidacionInbound
{
    public const string Seccion = "Inbound:Validacion";

    public bool Habilitado { get; set; }

    internal AplicacionDecisionesEnServidor? Servidor { get; set; }

    /// <summary>La pantalla consulta el mismo interruptor que el servicio incluso en un circuito ya abierto.</summary>
    public bool AplicarEnServidor { get => Servidor?.Encendida ?? field; set; }
}

public static class ValidacionInboundServiceCollectionExtensions
{
    /// <summary>
    /// Registra la cola y la validación individual de documentos detrás de <see cref="OpcionesValidacionInbound"/>.
    /// </summary>
    public static IServiceCollection AddValidacionInbound(
        this IServiceCollection services, IConfiguration configuration)
    {
        // Solo la clave, sin mirar el entorno (DECISION_LOG 2026-11-17, 2757bac y cc7e68e). Sin clave, false.
        var habilitado = configuration.GetValue<bool>(
            $"{OpcionesValidacionInbound.Seccion}:{nameof(OpcionesValidacionInbound.Habilitado)}");
        var servidor = new AplicacionDecisionesEnServidor(
            () => IdentificadorDeDespliegue.Leer(configuration, Environment.GetEnvironmentVariables()), clave => configuration[clave]);
        services.AddSingleton(servidor);
        services.Configure<OpcionesValidacionInbound>(o =>
        {
            o.Habilitado = habilitado;
            o.Servidor = servidor;
        });
        services.AddSingleton<AperturasValidacionInbound>();
        services.AddScoped<IServicioValidacionInbound, ServicioValidacionInboundConBackend>();
        services.AddScoped<ColaEnCursoValidacion>();
        services.AddScoped<FilasPorValidarEnPantalla>();
        services.AddSingleton(sp => new PanelDeWorkspace(EntidadWorkspace.DocumentoPorValidar, typeof(DocumentoPorValidarWorkspacePanel),
            () => sp.GetRequiredService<IStringLocalizer<TextosValidacionInbound>>()["VistaRapidaDocumento"].Value));
        return services;
    }
}
