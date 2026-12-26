using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CaeManager.Application.AsistenteIa.Preparacion;
using CaeManager.Application.Common;
using CaeManager.Application.Cumplimiento;
using CaeManager.Application.Centros;
using CaeManager.Application.Empresas;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Comunicaciones.Deteccion;

public record PropuestaIntencionCae(IntencionCae Intencion, ConfianzaIntencion Confianza);

public interface IDeteccionIntencionCaeService
{
    /// <param name="asuntoYCuerpo">
    /// Asunto, sin marcado, y cuerpo tal como llegó, sin recortar. Quien implementa los pasa a texto plano, los enmascara y
    /// después acota lo que sale.
    /// </param>
    Task<Result<PropuestaIntencionCae>> DetectarAsync(string asuntoYCuerpo, CancellationToken cancellationToken = default);
}

public interface IIntencionConversacionService
{
    Task ProcesarAsync(Conversacion conversacion, CancellationToken cancellationToken = default);
}

public class IntencionConversacionService(
    IDeteccionIntencionCaeService deteccion,
    IIntencionConversacionRepository repositorio,
    IInstruccionTratamientoIaService instruccionTratamientoIa,
    ITenantActual tenantActual,
    ITrabajadoresQueryContext trabajadores,
    IEmpresasQueryContext empresas,
    ICentrosQueryContext centros,
    ITiposDocumentoQueryContext tiposDocumento,
    ILogger<IntencionConversacionService> logger) : IIntencionConversacionService
{
    // Nunca rompe la ingesta: un fallo de la detección se registra con un diagnóstico sin texto libre.
    // La ingesta del mensaje continúa.
    public async Task ProcesarAsync(Conversacion conversacion, CancellationToken cancellationToken = default)
    {
        try { await ProcesarSinAislarAsync(conversacion, cancellationToken); }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                "La detección de intención CAE de la conversación {ConversacionId} falló; la ingesta sigue. {Diagnostico}",
                conversacion.Id, DiagnosticoExcepcion.Describir(ex));
        }
    }

    private async Task ProcesarSinAislarAsync(Conversacion conversacion, CancellationToken cancellationToken)
    {
        if (tenantActual.TenantId is not { } tenantId) return;
        // Solo lo que la cartera atiende: no sale al proveedor un hilo sin Cliente empresarial ni Empresa.
        if (conversacion.ClienteId is null && conversacion.EmpresaId is null)
            return;
        var entrantes = conversacion.Mensajes.Where(m => m.Direccion == DireccionMensaje.Entrante).ToList();
        if (entrantes.Count != 1 || entrantes[0].EsAutomatico
            || await repositorio.ObtenerPorConversacionIdAsync(conversacion.Id, cancellationToken) is not null)
            return;

        // El asunto es texto. Si trae ángulos o algo que parezca una entidad HTML no se sabe qué es marcado y qué es texto: no se
        // envía ni se propone nada.
        if (TieneMarcado(conversacion.Asunto))
            return;

        var mensaje = entrantes[0];
        var asuntoYCuerpo = conversacion.Asunto + "\n" + mensaje.CuerpoHtml;
        // Fallo cerrado: sin Nivel 0 o sin respuesta del proveedor no se propone nada. Las reglas por palabras
        // no sustituyen a la IA: con confianza Alta contaminarían las métricas sin que nadie las confirmara.
        if (!await instruccionTratamientoIa.EstaHabilitadaAsync(tenantId, cancellationToken))
            return;
        var resultado = await deteccion.DetectarAsync(asuntoYCuerpo, cancellationToken);
        if (resultado.EsFallido) return;
        var propuesta = resultado.Valor;

        var candidatos = new List<CandidatoEntidadIntencion>();
        candidatos.AddRange(await trabajadores.Trabajadores.Select(t => new CandidatoEntidadIntencion(t.Id, TipoEntidadIntencion.Trabajador, t.Nombre + " " + t.Apellidos)).ToListAsync(cancellationToken));
        candidatos.AddRange(await empresas.Empresas.Select(e => new CandidatoEntidadIntencion(e.Id, TipoEntidadIntencion.Empresa, e.RazonSocial)).ToListAsync(cancellationToken));
        candidatos.AddRange(await centros.Centros.Select(c => new CandidatoEntidadIntencion(c.Id, TipoEntidadIntencion.Centro, c.Nombre)).ToListAsync(cancellationToken));
        candidatos.AddRange(await tiposDocumento.TiposDocumento.Select(t => new CandidatoEntidadIntencion(t.Id, TipoEntidadIntencion.TipoDocumento, t.Nombre)).ToListAsync(cancellationToken));
        var entidad = TextoPlanoDeCorreoEntrante.ParaBuscarNombres(asuntoYCuerpo) is { } texto ? ResolverEntidad(texto, candidatos) : null;
        repositorio.Agregar(new IntencionConversacion(conversacion.Id, mensaje.Id, propuesta.Intencion, propuesta.Confianza, entidad?.Tipo, entidad?.Id));
    }

    private static bool TieneMarcado(string asunto) =>
        asunto.Contains('<') || asunto.Contains('>') || (asunto.Contains('&') && asunto.Contains(';'));

    public static PropuestaIntencionCae ClasificarPorReglas(string texto)
    {
        var normalizado = Normalizar(texto);
        var reglas = new (IntencionCae Intencion, string[] Palabras)[]
        {
            (IntencionCae.UrgenciaAcceso, ["emergencia", "acceso bloqueado", "urgencia de acceso"]),
            (IntencionCae.AltaContratoAccesoCentro, ["alta de contrato", "procedimiento de acceso"]),
            (IntencionCae.DocumentacionMensual, ["documentacion mensual", "documentos mensuales"]),
            (IntencionCae.ConsultaRequisitos, ["que falta", "trabajador extranjero", "consulta de requisitos"]),
            (IntencionCae.CopiaProyectoObra, ["en copia", "hilo de proyecto", "hilo de obra"]),
            (IntencionCae.CoordinacionAcceso, ["coordinar acceso", "coordinacion de acceso", "solicitud de acceso"])
        };
        var coincidencias = reglas.Where(r => r.Palabras.Any(normalizado.Contains)).ToList();
        if (coincidencias.Count == 0) return new(IntencionCae.Otras, ConfianzaIntencion.Baja);
        return new(coincidencias[0].Intencion, coincidencias.Count == 1 ? ConfianzaIntencion.Alta : ConfianzaIntencion.Media);
    }

    public record CandidatoEntidadIntencion(Guid Id, TipoEntidadIntencion Tipo, string Nombre);

    public static CandidatoEntidadIntencion? ResolverEntidad(string texto, IReadOnlyList<CandidatoEntidadIntencion> candidatos)
    {
        var normalizado = Normalizar(texto);
        var coincidencias = candidatos.Where(c => c.Nombre.Trim().Length >= 4 &&
            Regex.IsMatch(normalizado, @"(?<!\w)" + Regex.Escape(Normalizar(TextoPlanoDeCorreoEntrante.ColapsarEspacios(c.Nombre.Trim()))) + @"(?!\w)", RegexOptions.None, TimeSpan.FromSeconds(1))).ToList();
        return coincidencias.Count == 1 ? coincidencias[0] : null;
    }

    private static string Normalizar(string texto) => new string(NeutralizadorTextoExterno.RepararSustitutos(texto).Normalize(NormalizationForm.FormD)
        .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray()).ToLowerInvariant();
}
