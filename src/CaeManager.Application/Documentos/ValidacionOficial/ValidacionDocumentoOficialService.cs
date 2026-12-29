using CaeManager.Application.Common;
using CaeManager.Application.Documentos.ValidacionOficial.Parsers;
using CaeManager.Application.Empresas;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Documentos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Documentos.ValidacionOficial;

/// <summary>
/// El pipeline de la épica "Documentación mensual auto-validada"
/// (Project-Hydra-Negocio/tecnico/PLAN-FIRMA-DIGITAL-PDF.md): verifica criptográficamente la firma del
/// PDF, extrae los campos del perfil con un parser determinista (sin IA) y
/// coteja contra lo registrado. El resultado queda pendiente de
/// confirmación humana, también cuando el cotejo coincide.
///
/// Mismo criterio de "mejor esfuerzo" que el resto de la cola: un fallo
/// aquí jamás invalida el Documento ya guardado. Y el resultado siempre
/// refleja el archivo vigente: se borra el anterior y se recrea en la misma
/// transacción (delete-and-recreate).
/// </summary>
public class ValidacionDocumentoOficialService(
    IDocumentosQueryContext documentosContext,
    ITiposDocumentoQueryContext tiposDocumentoContext,
    IEmpresasQueryContext empresasContext,
    IFileStorageService almacenamiento,
    IVerificadorFirmaPdfService verificadorFirma,
    IExtractorTextoDigitalService extractorTexto,
    IParserDocumentoOficialRegistry parsers,
    IFirmaDigitalDocumentoRepository firmasRepositorio,
    IVerificacionDocumentoOficialRepository verificacionesRepositorio,
    IRevisionIaDocumentoRepository revisionRepositorio,
    IUnitOfWork unitOfWork,
    ILogger<ValidacionDocumentoOficialService> logger) : IValidacionDocumentoOficialService
{
    /// <summary>
    /// Umbral mínimo para dar el cotejo por bueno (la decisión final siempre es
    /// humana, S-C-1). Revisado tras auditoría de seguridad del
    /// módulo (2026-08-30): la degradación original (§ 6.1/§ 4.4 del plan) a
    /// <see cref="NivelConfianzaDocumental.FirmaValidaSinRevocacion"/>
    /// permitía que un certificado robado o revocado siguiera auto-validando
    /// documentos durante una caída de OCSP/CRL — se prioriza integridad
    /// sobre disponibilidad: sin revocación comprobada en línea, a revisión
    /// humana, nunca auto-validación.
    /// </summary>
    private const NivelConfianzaDocumental NivelMinimoParaAutoValidar = NivelConfianzaDocumental.FirmaValida;

    public async Task ProcesarDocumentoAsync(Guid documentoId, CancellationToken cancellationToken = default)
    {
        // Solo se valida lo que está en uso: la validación tardía de un documento que ya pasó al historial no lo muta.
        var documento = await documentosContext.Documentos.OperativosConEspecificos(incluirlos: true).FirstOrDefaultAsync(d => d.Id == documentoId, cancellationToken);
        if (documento is null || string.IsNullOrWhiteSpace(documento.ArchivoUrl))
            return;

        var tipoDocumento = await tiposDocumentoContext.TiposDocumento
            .FirstOrDefaultAsync(t => t.Id == documento.TipoDocumentoId, cancellationToken);
        if (tipoDocumento is null || tipoDocumento.PerfilDocumentoOficial == PerfilDocumentoOficial.Ninguno)
            return;

        byte[] contenido;
        try
        {
            await using var archivo = await almacenamiento.AbrirAsync(documento.ArchivoUrl, cancellationToken);
            using var buffer = new MemoryStream();
            await archivo.CopyToAsync(buffer, cancellationToken);
            contenido = buffer.ToArray();
        }
        catch (FileNotFoundException)
        {
            // Se relanza SIN envolver, a propósito: ver el mismo catch en
            // VerificacionIaDocumentoService (D3) — DiskFileStorageService
            // ya normaliza a FileNotFoundException el único caso realmente
            // determinista (el archivo no existe o no resuelve a este
            // tenant), y no va a aparecer en un segundo intento.
            throw;
        }
        // Sin memoria libre ahora mismo tampoco se envuelve: no es un fallo, y quien procesa la cola lo aplaza.
        catch (Exception ex) when (ex is not (OperationCanceledException or PresupuestoMemoriaAgotadoException))
        {
            // Cualquier otro fallo al abrir (red, el backend de
            // almacenamiento caído, un timeout) sí puede ser transitorio —
            // se envuelve para no perder el contexto, pero se deja
            // reintentar como el resto.
            throw new InvalidOperationException(
                $"No se pudo abrir el archivo del Documento {documentoId} para validación oficial.", ex);
        }

        var perfil = tipoDocumento.PerfilDocumentoOficial;
        var resultadoFirmas = await verificadorFirma.VerificarAsync(contenido, cancellationToken);

        VerificacionDocumentoOficial verificacion;
        IReadOnlyList<FirmaPdfVerificada> firmas = [];

        if (resultadoFirmas.EsFallido)
        {
            verificacion = new VerificacionDocumentoOficial(
                documentoId, perfil, NivelConfianzaDocumental.SoloLectura,
                codigoVerificacion: null, cifDetectado: null, razonSocialDetectada: null,
                fechaEmisionDetectada: null, periodoDetectado: null,
                ResultadoCotejoDocumentoOficial.NoAplicable, DecisionValidacionOficial.SinFirmaValida,
                "El archivo no se pudo leer como PDF.", contenido);
        }
        else
        {
            firmas = resultadoFirmas.Valor.Firmas;
            verificacion = await DecidirAsync(
                documento, perfil, resultadoFirmas.Valor, contenido,
                await ObtenerCifPropietarioAsync(documento, cancellationToken), cancellationToken);
        }

        await ReemplazarResultadosAsync(documentoId, verificacion, firmas, cancellationToken);

        // La comprobación oficial también requiere una decisión humana.
        var pendientes = await documentosContext.RevisionesIaDocumento.AsTracking()
            .Where(r => r.DocumentoId == documentoId && !r.Resuelta).ToListAsync(cancellationToken);
        foreach (var pendiente in pendientes)
            pendiente.ActualizarLecturaOficial(verificacion.Motivos, verificacion.FechaEmisionDetectada);
        if (pendientes.Count == 0)
        {
            revisionRepositorio.Agregar(RevisionIaDocumento.Crear(
                documentoId, confianzaGeneral: 0, tipoDetectado: null,
                verificacion.FechaEmisionDetectada, fechaVencimientoDetectada: null,
                tieneFirmaDetectada: verificacion.NivelConfianza > NivelConfianzaDocumental.SoloLectura
                    || verificacion.NivelConfianza == NivelConfianzaDocumental.Manipulado,
                verificacion.Motivos));
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);
    }

    private async Task<VerificacionDocumentoOficial> DecidirAsync(
        Documento documento, PerfilDocumentoOficial perfil, ResultadoVerificacionFirmasPdf firmas,
        byte[] contenido, string? cifPropietario, CancellationToken cancellationToken)
    {
        var documentoId = documento.Id;
        var nivel = firmas.Nivel;

        // Auditoría de seguridad del módulo (2026-08-30): una cadena
        // confiable solo demuestra integridad y posesión de una clave, no
        // que el firmante sea el organismo del perfil (TGSS/AEAT). Sin este
        // filtro, el certificado personal de cualquier ciudadano con FNMT
        // basta para auto-validar un RNT/RLC/ITA falso — el almacén de
        // confianza ancla en la raíz FNMT-RCM completa, no solo en las
        // intermedias de sello de órgano (AlmacenConfianzaFirmas). Exigir
        // EsSelloDeOrgano cierra ese caso concreto pero es una cota parcial,
        // no una política de firmantes por perfil: cualquier sello de
        // órgano de CUALQUIER entidad —no solo TGSS/AEAT— sigue pasando.
        // Restringir a los sellos reales de TGSS/AEAT exige su CIF/subject
        // conocido, que Project-Hydra-Negocio/tecnico/PLAN-FIRMA-DIGITAL-PDF.md § 7 deja fuera de alcance
        // (pendiente de REASS/TGSS) — hueco conocido, no una omisión.
        if (nivel >= NivelMinimoParaAutoValidar
            && !firmas.Firmas.Any(f => f.Estado == EstadoFirmaPdf.Valida && f.CubreDocumentoCompleto && f.EsSelloDeOrgano))
            nivel = NivelConfianzaDocumental.FirmaIntegraEmisorNoConfiable;

        // La extracción corre SIEMPRE que haya capa de texto, también sin
        // firma suficiente: el CEA/huella/periodo extraídos son el insumo de
        // la verificación oficial contra el organismo (épica 3) — decisión
        // del usuario: una reimpresión cuyo código el API del organismo
        // confirme podrá llegar a VerificadoOficialmente. Calibrado con
        // muestras reales de gestorías, donde la reimpresión es la norma.
        DatosDocumentoOficialExtraidos? extraidoPrevio = null;
        var parserDelPerfil = parsers.Obtener(perfil);
        var textoPrevio = await extractorTexto.ExtraerTextoPorPaginaAsync(contenido, cancellationToken);
        if (textoPrevio.EsExitoso && parserDelPerfil is not null)
        {
            var normalizado = ParserDocumentoOficialBase.NormalizarTexto(textoPrevio.Valor);
            if (normalizado.Length > 0)
                extraidoPrevio = parserDelPerfil.Extraer(normalizado);
        }

        if (nivel < NivelMinimoParaAutoValidar)
        {
            var motivo = nivel switch
            {
                NivelConfianzaDocumental.Manipulado => MotivosRevisionIa.FirmaNoCuadraConElContenido,
                _ when NingunaFirmaCubreElDocumento(firmas) => FirmaPdfVerificada.MotivoNoCubreDocumentoCompleto,
                NivelConfianzaDocumental.FirmaIntegraEmisorNoConfiable =>
                    "La firma es íntegra pero su emisor no es una CA reconocida de la Administración.",
                _ => firmas.AparentaReimpresion
                    ? "El archivo es una reimpresión o escaneo (imprimir a PDF destruye la firma digital) — pide el original descargado de la Sede."
                    : "El documento no está firmado digitalmente.",
            };
            motivo = AnteponerAlertasSinFirma(motivo, extraidoPrevio, cifPropietario);
            return new VerificacionDocumentoOficial(
                documentoId, perfil, nivel,
                extraidoPrevio?.CodigoVerificacion, extraidoPrevio?.Cif, extraidoPrevio?.RazonSocial,
                extraidoPrevio?.FechaEmision, extraidoPrevio?.Periodo,
                ResultadoCotejoDocumentoOficial.NoAplicable, DecisionValidacionOficial.SinFirmaValida, motivo, contenido);
        }

        var resultadoTexto = textoPrevio;
        if (resultadoTexto.EsFallido)
        {
            return new VerificacionDocumentoOficial(
                documentoId, perfil, nivel, codigoVerificacion: null, cifDetectado: null,
                razonSocialDetectada: null, fechaEmisionDetectada: null, periodoDetectado: null,
                ResultadoCotejoDocumentoOficial.ParserSinDatos, DecisionValidacionOficial.RevisionRequerida,
                "No se pudo extraer el texto digital del documento.", contenido);
        }

        if (parserDelPerfil is null)
        {
            logger.LogError("No hay parser registrado para el perfil {Perfil}.", perfil);
            return new VerificacionDocumentoOficial(
                documentoId, perfil, nivel, codigoVerificacion: null, cifDetectado: null,
                razonSocialDetectada: null, fechaEmisionDetectada: null, periodoDetectado: null,
                ResultadoCotejoDocumentoOficial.ParserSinDatos, DecisionValidacionOficial.RevisionRequerida,
                "El perfil de documento oficial no tiene parser disponible.", contenido);
        }

        if (extraidoPrevio is null)
        {
            // Firmado pero sin ninguna capa de texto: no debería pasar con un
            // original de la Sede — a revisión, nunca auto-validar a ciegas.
            return new VerificacionDocumentoOficial(
                documentoId, perfil, nivel, codigoVerificacion: null, cifDetectado: null,
                razonSocialDetectada: null, fechaEmisionDetectada: null, periodoDetectado: null,
                ResultadoCotejoDocumentoOficial.ParserSinDatos, DecisionValidacionOficial.RevisionRequerida,
                "El documento firmado no tiene capa de texto que cotejar.", contenido);
        }

        var extraido = extraidoPrevio;
        // Las alertas deterministas (MotivosRevisionIa) se añaden antes que los demás motivos: el motivo de la revisión
        // se recorta por el final, y de ellas depende que la revisión no se acepte en bloque.
        var motivos = new List<string>();
        var cotejo = ResultadoCotejoDocumentoOficial.Coincide;

        if (extraido.ResultadoPositivo == false)
        {
            cotejo = ResultadoCotejoDocumentoOficial.Discrepancia;
            motivos.Add(MotivosRevisionIa.CertificadoEnNegativo);
        }

        // La ausencia de otro campo no debe ocultar un CIF legible de otra Empresa.
        if (AlertaCif(extraido.Cif, cifPropietario) is { } alerta)
        {
            cotejo = ResultadoCotejoDocumentoOficial.Discrepancia;
            motivos.Add(alerta);
        }

        if (extraido.CamposObligatoriosFaltantes.Count > 0)
        {
            cotejo = ResultadoCotejoDocumentoOficial.ParserSinDatos;
            motivos.Add($"No se reconocieron en el documento: {string.Join(", ", extraido.CamposObligatoriosFaltantes)}.");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(cifPropietario))
            {
                // El cotejo de identidad es el corazón de la auto-validación
                // — sin CIF registrado no hay contra qué cotejar, así que
                // nunca se auto-valida (plan § 3.2).
                cotejo = ResultadoCotejoDocumentoOficial.NoAplicable;
                motivos.Add("El propietario del documento no tiene CIF registrado en la plataforma.");
            }
            else if (extraido.Cif is null)
            {
                // Calibración con muestras reales: RNT/RLC/ITA identifican a
                // la empresa por CCC, no traen CIF en el texto. Sin CIF
                // legible no hay cotejo de identidad — a revisión hasta que
                // exista el cotejo por CCC (pendiente: añadir CCC a Empresa).
                cotejo = ResultadoCotejoDocumentoOficial.NoAplicable;
                motivos.Add("El documento no trae un CIF legible con el que cotejar la identidad del propietario.");
            }

            if (extraido.FechaEmision is { } fechaDetectada && fechaDetectada != documento.FechaEmision)
            {
                cotejo = ResultadoCotejoDocumentoOficial.Discrepancia;
                motivos.Add("La fecha de emisión introducida no coincide con la del documento.");
            }
        }

        if (!parserDelPerfil.Calibrado && motivos.Count == 0)
            motivos.Add("El parser de este perfil de documento oficial aún no está calibrado con muestras reales — se revisa manualmente.");
        if (motivos.Count == 0)
            motivos.Add("Cotejo oficial completado; pendiente de confirmación humana.");
        var decision = DecisionValidacionOficial.RevisionRequerida;

        return new VerificacionDocumentoOficial(
            documentoId, perfil, nivel, extraido.CodigoVerificacion, extraido.Cif,
            extraido.RazonSocial, extraido.FechaEmision, extraido.Periodo,
            cotejo, decision, string.Join(" ", motivos), contenido);
    }

    /// <summary>Hay firmas, ninguna cubre el documento completo y al menos una lo dice en su motivo.</summary>
    private static bool NingunaFirmaCubreElDocumento(ResultadoVerificacionFirmasPdf firmas) =>
        !firmas.Firmas.Any(f => f.CubreDocumentoCompleto)
        && firmas.Firmas.Any(f => f.MotivoInvalidez?.StartsWith(
            FirmaPdfVerificada.MotivoNoCubreDocumentoCompleto, StringComparison.Ordinal) == true);

    private static string? AlertaCif(string? cif, string? cifPropietario) =>
        cif is not null && !string.IsNullOrWhiteSpace(cifPropietario)
            && !string.Equals(cif, ParserDocumentoOficialBase.NormalizarCif(cifPropietario), StringComparison.OrdinalIgnoreCase)
            ? MotivosRevisionIa.CifNoCoincideConElPropietario(cif, cifPropietario)
            : null;

    internal static string AnteponerAlertasSinFirma(string motivo, DatosDocumentoOficialExtraidos? extraido, string? cifPropietario)
    {
        if (AlertaCif(extraido?.Cif, cifPropietario) is { } alerta)
            motivo = $"{alerta} {motivo}";
        if (extraido?.CamposObligatoriosFaltantes.Contains(MotivosRevisionIa.IdentidadFiscalAmbiguaEnLista) == true)
            motivo = $"{MotivosRevisionIa.IdentidadFiscalAmbigua} {motivo}";
        if (extraido?.ResultadoPositivo == false)
            motivo = $"{MotivosRevisionIa.CertificadoEnNegativo} {motivo}";
        return motivo;
    }

    /// <summary>Los perfiles oficiales viven en tipos de Ámbito Empresa o Cliente empresarial. El CIF sale de la Empresa correspondiente.</summary>
    private async Task<string?> ObtenerCifPropietarioAsync(Documento documento, CancellationToken cancellationToken) =>
        documento.EmpresaId is { } empresaId
            ? await empresasContext.Empresas.Where(e => e.Id == empresaId).Select(e => e.Cif).FirstOrDefaultAsync(cancellationToken)
            // Documento.ClienteId ya apunta a Empresas (F3).
            : documento.ClienteId is { } clienteId
                ? await empresasContext.Empresas.Where(e => e.Id == clienteId).Select(e => e.Cif).FirstOrDefaultAsync(cancellationToken)
                : null;

    private async Task ReemplazarResultadosAsync(
        Guid documentoId, VerificacionDocumentoOficial verificacion,
        IReadOnlyList<FirmaPdfVerificada> firmas, CancellationToken cancellationToken)
    {
        var verificacionAnterior = await verificacionesRepositorio.ObtenerPorDocumentoAsync(documentoId, cancellationToken);
        if (verificacionAnterior is not null)
            verificacionesRepositorio.Eliminar(verificacionAnterior);

        var firmasAnteriores = await firmasRepositorio.ObtenerPorDocumentoAsync(documentoId, cancellationToken);
        if (firmasAnteriores.Count > 0)
            firmasRepositorio.EliminarDeDocumento(firmasAnteriores);

        verificacionesRepositorio.Agregar(verificacion);

        foreach (var firma in firmas)
        {
            // Restricción RGPD del plan (PR-4): nombre/NIF del firmante solo
            // se persisten cuando el certificado es un sello de órgano —
            // dato del organismo, no de una persona física. Al confirmarse
            // el tratamiento, esta condición desaparece.
            var esPersistible = firma.EsSelloDeOrgano;
            firmasRepositorio.Agregar(new FirmaDigitalDocumento(
                documentoId, firma.Indice, firma.Estado, firma.CadenaConfiable, firma.Revocacion,
                firma.EmisorCertificado, firma.NumeroSerieCertificado, firma.EsSelloDeOrgano,
                esPersistible ? firma.FirmanteNombre : null,
                esPersistible ? firma.FirmanteNif : null,
                firma.FechaFirmaUtc, firma.TieneSelloDeTiempo, firma.CubreDocumentoCompleto, firma.MotivoInvalidez));
        }
    }
}
