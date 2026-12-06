using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Cumplimiento;
using CaeManager.Application.DocumentosIa;
using CaeManager.Application.DocumentosIa.ValidacionPrevia;
using CaeManager.Application.Empresas;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CaeManager.Application.Comunicaciones.LecturaVega;

/// <summary>
/// Lo que Vega lee de un adjunto. Por debajo de <see cref="LectorVegaAdjunto.UmbralConfianzaSugerencia"/> no se
/// propone tipo ni dueño. El dueño se fija solo por DNI (Trabajador) o CIF (Empresa), nunca por el nombre;
/// <c>Coincidencias…</c> dice con cuántos casó el identificador, para quien exija un dueño único (DN-K, D3).
/// </summary>
public sealed record LecturaVegaDto(
    bool? EsCae, string? TipoDetectado, int Confianza,
    Guid? TipoDocumentoId, string? TipoDocumentoNombre, AmbitoAplicacion? Ambito,
    Guid? TrabajadorId, string? TrabajadorNombre, int CoincidenciasTrabajador,
    Guid? EmpresaId, string? EmpresaNombre, int CoincidenciasEmpresa,
    DateOnly? FechaEmision, DateOnly? FechaVencimiento, string? Modelo);

/// <summary>
/// La lectura de un adjunto por Vega que comparten la detección a demanda (F-05,
/// <c>DetectarActualizacionDocumentoDesdeAdjuntoQuery</c>) y la lectura en segundo plano de los adjuntos de entrada
/// (<see cref="LecturaVegaAdjuntosEntrantesService"/>). Ambas rutas comprueban C0 localmente antes de llamar al router.
///
/// <para>
/// No comprueba el acceso de nadie al adjunto: eso es del llamador (F-05 lo hace con <c>AccesoATriage</c>; el segundo
/// plano corre como plataforma dentro del Tenant propietario). Sí comprueba las dos puertas antes de abrir el archivo:
/// Nivel 0 del Tenant propietario (DEC-33, REC-035) y <see cref="ExtraccionDocumentoAdjuntoOptions.Activa"/>.
/// </para>
/// </summary>
public sealed class LectorVegaAdjunto(
    IFileStorageService almacenamiento, IPresupuestoMemoriaDocumentos presupuestoMemoria,
    IDocumentAIRouterService router, IOptions<ExtraccionDocumentoAdjuntoOptions> opciones,
    IInstruccionTratamientoIaService instruccionTratamientoIa, ITenantActual tenantActual,
    ITiposDocumentoQueryContext tiposDocumentoContext, ITrabajadoresQueryContext trabajadoresContext,
    IEmpresasQueryContext empresasContext, IAperturaAcotadaPdf aperturaPdf)
{
    /// <summary>Mismo umbral que DetectarCamposDocumentoQuery. También es el de «no CAE» (DN-K, D2).</summary>
    public const int UmbralConfianzaSugerencia = 70;

    /// <summary>
    /// Lee el adjunto. Valor null si alguna de las dos puertas está cerrada: entonces no se abrió el archivo ni se llamó
    /// al router. Devuelve un fallo si el formato no supera C0, si falla la apertura local o si falla el router.
    /// <paramref name="usarCache"/> pasa al router: F-05 a demanda usa la caché
    /// documental; la lectura en segundo plano no la lee ni la escribe (DN-K, decisión de la subcoordinadora de
    /// Comunicaciones del 2026-11-22).
    /// </summary>
    public async Task<Result<LecturaVegaDto?>> LeerAsync(
        string archivoUrl, string nombreArchivo, string tipoEsperado, bool usarCache, CancellationToken cancellationToken)
    {
        // Nivel 0 por delante del kill-switch de despliegue, como en VerificacionIaDocumentoService.
        if (tenantActual.TenantId is not { } tenantId || !await instruccionTratamientoIa.EstaHabilitadaAsync(tenantId, cancellationToken))
            return Result.Exito<LecturaVegaDto?>(null);

        // Apagado por defecto (ver ExtraccionDocumentoAdjuntoOptions).
        if (!opciones.Value.Activa)
            return Result.Exito<LecturaVegaDto?>(null);

        // La reserva del análisis se toma antes de copiar y dura hasta que acaba la extracción (OWASP API4:2023,
        // ASVS 4.0.3 V12.1.1); sin hueco falla cerrado con PresupuestoMemoriaAgotadoException, sin copiarlo.
        Result<CaeManager.Application.DocumentosIa.Common.ExtraccionEstructuradaDto> resultado;
        try
        {
            using var lectura = await LecturaAlmacenadaParaAnalisis.LeerHastaAsync(
                almacenamiento, presupuestoMemoria, archivoUrl, LimitesArchivoSubido.TamanoMaximoBytes,
                LecturaAlmacenadaParaAnalisis.FactorMemoriaAnalisis, cancellationToken);
            if (await ComprobarFormatoAsync(lectura, nombreArchivo, cancellationToken) is { } error)
                return Result.Fallo<LecturaVegaDto?>(error);

            resultado = await router.ProcesarAsync(
                lectura.Contenido, nombreArchivo, tipoEsperado, cancellationToken: cancellationToken, usarCache: usarCache);
        }
        catch (ArchivoAlmacenadoDemasiadoGrandeException)
        {
            return Result.Fallo<LecturaVegaDto?>(RepartoAdjuntos.ArchivoNoValido());
        }

        if (resultado.EsFallido)
            return Result.Fallo<LecturaVegaDto?>(resultado.Error);

        var extraccion = resultado.Valor;
        if (extraccion.ConfianzaGeneral < UmbralConfianzaSugerencia)
        {
            return Result.Exito<LecturaVegaDto?>(new LecturaVegaDto(
                extraccion.EsDocumentoCae, extraccion.TipoDetectado, extraccion.ConfianzaGeneral,
                null, null, null, null, null, 0, null, null, 0, null, null, extraccion.ModeloExacto));
        }

        var tipoDocumento = await DetectarTipoDocumentoAsync(extraccion.TipoDetectado, cancellationToken);

        var trabajador = new Identificado(null, null, 0);
        var empresa = new Identificado(null, null, 0);

        if (tipoDocumento?.Ambito == AmbitoAplicacion.Trabajador)
            trabajador = await DetectarTrabajadorAsync(extraccion.Campos, cancellationToken);
        else if (tipoDocumento?.Ambito == AmbitoAplicacion.Empresa)
            empresa = await DetectarEmpresaAsync(extraccion.Campos, cancellationToken);

        return Result.Exito<LecturaVegaDto?>(new LecturaVegaDto(
            extraccion.EsDocumentoCae, extraccion.TipoDetectado, extraccion.ConfianzaGeneral,
            tipoDocumento?.Id, tipoDocumento?.Nombre, tipoDocumento?.Ambito,
            trabajador.Id, trabajador.Nombre, trabajador.Coincidencias,
            empresa.Id, empresa.Nombre, empresa.Coincidencias,
            ParsearFecha(extraccion.Campos.GetValueOrDefault("fechaEmision")),
            ParsearFecha(extraccion.Campos.GetValueOrDefault("fechaVencimiento")),
            extraccion.ModeloExacto));
    }

    private async Task<Error?> ComprobarFormatoAsync(
        LecturaAlmacenadaParaAnalisis lectura, string nombreArchivo, CancellationToken cancellationToken)
    {
        var formato = new DatosFormatoValidacionPrevia(
            lectura.Contenido.LongLength, ValidadorFirmaArchivo.TieneFormatoDeDocumento(lectura.Contenido, nombreArchivo),
            Path.GetExtension(nombreArchivo).Equals(".pdf", StringComparison.OrdinalIgnoreCase), PdfAbre: false, NumeroPaginas: 0);

        if (formato is { EsPdf: true, FirmaCoincideConFormatoAdmitido: true })
        {
            var apertura = await aperturaPdf.ContarPaginasAsync(lectura, cancellationToken);
            if (apertura.EsFallido)
                return apertura.Error;

            formato = formato with { PdfAbre = apertura.Valor.HasValue, NumeroPaginas = apertura.Valor.GetValueOrDefault() };
        }

        return ValidacionesDeterministasDocumento.EvaluarFormato(formato).Resultado == ResultadoReglaValidacionPrevia.Superada
            ? null
            : RepartoAdjuntos.ArchivoNoValido();
    }

    /// <summary>Solo sugiere ante una única coincidencia razonable — mismo criterio que DetectarCamposDocumentoQueryHandler.</summary>
    private async Task<TipoDocumentoDetectado?> DetectarTipoDocumentoAsync(string? tipoDetectado, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(tipoDetectado))
            return null;

        var tipos = await tiposDocumentoContext.TiposDocumento
            .Where(t => t.AmbitoAplicacion == AmbitoAplicacion.Trabajador || t.AmbitoAplicacion == AmbitoAplicacion.Empresa)
            .Select(t => new { t.Id, t.Nombre, t.AmbitoAplicacion })
            .ToListAsync(cancellationToken);

        var coincidencias = tipos
            .Where(t => t.Nombre.Contains(tipoDetectado, StringComparison.OrdinalIgnoreCase)
                || tipoDetectado.Contains(t.Nombre, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return coincidencias.Count == 1
            ? new TipoDocumentoDetectado(coincidencias[0].Id, coincidencias[0].Nombre, coincidencias[0].AmbitoAplicacion)
            : null;
    }

    /// <summary>
    /// La identidad se confirma por DNI, nunca por el nombre — mismo criterio que DetectarCamposDocumentoQueryHandler.
    /// Id y nombre son los del primero que casa, como siempre ha hecho F-05; las coincidencias dicen si es único.
    /// </summary>
    private async Task<Identificado> DetectarTrabajadorAsync(
        IReadOnlyDictionary<string, string?> campos, CancellationToken cancellationToken)
    {
        var dniDetectado = campos.GetValueOrDefault("documentoIdentidadTrabajador");
        if (string.IsNullOrWhiteSpace(dniDetectado))
            return new Identificado(null, null, 0);

        var dniNormalizado = NormalizarIdentificador(dniDetectado);
        var trabajadores = await trabajadoresContext.Trabajadores
            .Select(t => new { t.Id, t.Dni, t.Nombre, t.Apellidos })
            .ToListAsync(cancellationToken);

        var coinciden = trabajadores.Where(t => NormalizarIdentificador(t.Dni) == dniNormalizado).ToList();
        return coinciden.Count == 0
            ? new Identificado(null, null, 0)
            : new Identificado(coinciden[0].Id, $"{coinciden[0].Nombre} {coinciden[0].Apellidos}", coinciden.Count);
    }

    /// <summary>
    /// Análogo a DetectarTrabajadorAsync pero por la identificación fiscal de la Empresa emisora o afectada: su CIF, o
    /// el DNI o NIE si es un autónomo. La comparación es por valor normalizado.
    /// </summary>
    private async Task<Identificado> DetectarEmpresaAsync(
        IReadOnlyDictionary<string, string?> campos, CancellationToken cancellationToken)
    {
        var cifDetectado = campos.GetValueOrDefault("cifEmpresa");
        if (string.IsNullOrWhiteSpace(cifDetectado))
            return new Identificado(null, null, 0);

        var cifNormalizado = NormalizarIdentificador(cifDetectado);
        var empresas = await empresasContext.Empresas
            .Where(e => e.Cif != null)
            .Select(e => new { e.Id, e.Cif, e.RazonSocial })
            .ToListAsync(cancellationToken);

        var coinciden = empresas.Where(e => NormalizarIdentificador(e.Cif!) == cifNormalizado).ToList();
        return coinciden.Count == 0
            ? new Identificado(null, null, 0)
            : new Identificado(coinciden[0].Id, coinciden[0].RazonSocial, coinciden.Count);
    }

    // string? — un trabajador anonimizado (Dni null) nunca debe casar con un identificador detectado por IA: normaliza
    // a "", que ninguna detección real produce.
    private static string NormalizarIdentificador(string? valor) =>
        valor is null ? string.Empty : new string(valor.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    private static DateOnly? ParsearFecha(string? valor) =>
        !string.IsNullOrWhiteSpace(valor) && DateOnly.TryParse(valor, out var fecha) ? fecha : null;

    private sealed record TipoDocumentoDetectado(Guid Id, string Nombre, AmbitoAplicacion Ambito);

    private sealed record Identificado(Guid? Id, string? Nombre, int Coincidencias);
}
