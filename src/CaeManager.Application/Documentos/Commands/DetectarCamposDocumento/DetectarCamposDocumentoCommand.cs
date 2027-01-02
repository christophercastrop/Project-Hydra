using CaeManager.Application.Common;
using CaeManager.Application.Cumplimiento;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.DocumentosIa;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CaeManager.Application.Documentos.Commands.DetectarCamposDocumento;

/// <summary>
/// Se dispara al subir el archivo en el formulario de alta de Documento,
/// antes de que el usuario haya elegido Trabajador ni TipoDocumento — a
/// diferencia de <c>VerificacionIaDocumentoService</c> (que verifica un
/// Documento ya creado contra un TipoDocumento ya conocido), aquí el tipo
/// esperado todavía no existe, así que se le pasa al router una descripción
/// genérica y se interpreta "tipoDetectado" libremente. Solo sugiere — el
/// usuario conserva ambos campos editables y puede corregir la sugerencia
/// antes de guardar (ver Issue #19, ninguna lectura IA corrige nada sola).
/// La detección requiere escritura porque el router guarda la auditoría y puede guardar
/// la extracción en caché. Crear o renovar el Documento exige otra acción explícita.
/// </summary>
[AreaDelEncargo("Documentos")]
public record DetectarCamposDocumentoCommand(byte[] Contenido, string NombreArchivo, AmbitoAplicacion Ambito)
    : ICommand<DeteccionCamposDocumentoDto>;

/// <summary>
/// <see cref="FechaEmisionLeida"/> es lo que el proveedor leyó DEL ARCHIVO: null
/// significa "no se leyó", nunca un valor por defecto. <see cref="FechaVencimientoPropuesta"/>
/// es distinta: el modelo puede haberla CALCULADO desde una vigencia ("válido
/// por 2 años") en lugar de leerla, así que se muestra como propuesta y no
/// como dato leído. Ambas solo alimentan una propuesta que una persona confirma
/// o corrige antes de que exista el Documento (decisión del propietario,
/// 2026-09-19); ninguna ruta puede convertirlas en un Documento por sí sola.
/// <see cref="PaginasSinLeer"/> permite avisar de una lectura parcial antes
/// de confirmar, incluso cuando la confianza no basta para sugerir campos.
/// </summary>
public record DeteccionCamposDocumentoDto(
    Guid? TipoDocumentoId, Guid? TrabajadorId, int ConfianzaGeneral, string? AliasSugerido = null,
    DateOnly? FechaEmisionLeida = null, DateOnly? FechaVencimientoPropuesta = null, int PaginasSinLeer = 0);

public class DetectarCamposDocumentoCommandHandler(
    IDocumentAIRouterService router,
    ITiposDocumentoQueryContext tiposDocumentoContext,
    ITrabajadoresQueryContext trabajadoresContext,
    IOptions<DeteccionPreviaDocumentoOptions> opciones,
    IInstruccionTratamientoIaService instruccionTratamientoIa,
    ITenantActual tenantActual,
    ISesionPrivilegiadaActual sesionPrivilegiadaActual,
    IAlcanceDatosService alcanceDatos)
    : IRequestHandler<DetectarCamposDocumentoCommand, Result<DeteccionCamposDocumentoDto>>
{
    private const string TipoEsperadoDesconocido = "documento CAE (tipo todavía no seleccionado por el usuario, infiérelo libremente del contenido)";

    /// <summary>El umbral de confianza baja de VerificacionIaDocumentoService solo limita las sugerencias de campos.</summary>
    private const int UmbralConfianzaSugerencia = 70;

    public async Task<Result<DeteccionCamposDocumentoDto>> Handle(
        DetectarCamposDocumentoCommand request, CancellationToken cancellationToken)
    {
        // Soporte TALVEG no da de alta Documentos y cae_app_soporte no lee
        // ExtraccionesIaCache.ExtraccionJson (OWASP ASVS V4.1.3): en Sesión Privilegiada
        // el formulario sigue sin sugerencia, igual que con la detección apagada.
        if (await sesionPrivilegiadaActual.ObtenerAsync(cancellationToken) is not null)
            return Result.Exito(new DeteccionCamposDocumentoDto(null, null, 0));

        // Nivel 0 (DEC-33, REC-035), por delante del kill-switch de
        // despliegue de abajo — ver el mismo gate en VerificacionIaDocumentoService.
        if (tenantActual.TenantId is not { } tenantId || !await instruccionTratamientoIa.EstaHabilitadaAsync(tenantId, cancellationToken))
            return Result.Exito(new DeteccionCamposDocumentoDto(null, null, 0));

        // Apagado por defecto (ver DeteccionPreviaDocumentoOptions): sin esto,
        // el PDF completo de cualquier Documento de Trabajador —incluido un
        // reconocimiento médico— viajaba a un proveedor de IA externo antes
        // de que existiera un TipoDocumento que lo protegiera con
        // VerificacionIaActiva/LecturaIaActiva. Devolver "sin sugerencia" deja
        // el alta manual intacta, solo sin el autorrelleno.
        if (!opciones.Value.Activa)
            return Result.Exito(new DeteccionCamposDocumentoDto(null, null, 0));

        var resultado = await router.ProcesarAsync(request.Contenido, request.NombreArchivo, TipoEsperadoDesconocido, cancellationToken: cancellationToken);
        if (resultado.EsFallido)
            return Result.Fallo<DeteccionCamposDocumentoDto>(resultado.Error);

        var extraccion = resultado.Valor;
        if (extraccion.ConfianzaGeneral < UmbralConfianzaSugerencia)
            return Result.Exito(new DeteccionCamposDocumentoDto(null, null, extraccion.ConfianzaGeneral,
                PaginasSinLeer: extraccion.PaginasSinLeer));

        var tipoDocumentoId = await DetectarTipoDocumentoAsync(extraccion.TipoDetectado, request.Ambito, cancellationToken);
        (Guid? trabajadorId, string? aliasSugerido) = request.Ambito == AmbitoAplicacion.Trabajador
            ? await DetectarTrabajadorAsync(extraccion.Campos, cancellationToken)
            : (null, null);

        return Result.Exito(new DeteccionCamposDocumentoDto(
            tipoDocumentoId, trabajadorId, extraccion.ConfianzaGeneral, aliasSugerido,
            ParsearFechaLeida(extraccion.Campos.GetValueOrDefault("fechaEmision")),
            ParsearFechaLeida(extraccion.Campos.GetValueOrDefault("fechaVencimiento")),
            extraccion.PaginasSinLeer));
    }

    /// <summary>
    /// ISO primero (lo que piden los prompts de los proveedores); si no, día/mes/año
    /// a la española. Nunca la cultura del hilo: el mismo texto no debe dar dos
    /// fechas según la configuración del servidor. Lo que no se pueda leer queda
    /// en null — una fecha inventada sería peor que ninguna.
    /// </summary>
    private static DateOnly? ParsearFechaLeida(string? valor)
    {
        if (string.IsNullOrWhiteSpace(valor))
            return null;

        var texto = valor.Trim();
        if (DateOnly.TryParseExact(texto, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var iso))
            return iso;
        if (DateOnly.TryParseExact(texto, ["dd/MM/yyyy", "d/M/yyyy", "dd-MM-yyyy", "d-M-yyyy"], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var es))
            return es;
        return null;
    }

    /// <summary>Solo sugiere si hay una única coincidencia razonable — ante cualquier ambigüedad, mejor dejarlo en blanco que arriesgar una mala sugerencia.</summary>
    private async Task<Guid?> DetectarTipoDocumentoAsync(string? tipoDetectado, AmbitoAplicacion ambito, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(tipoDetectado))
            return null;

        var tipos = await tiposDocumentoContext.TiposDocumento
            .Where(t => t.AmbitoAplicacion == ambito)
            .Select(t => new { t.Id, t.Nombre })
            .ToListAsync(cancellationToken);

        var coincidencias = tipos
            .Where(t => t.Nombre.Contains(tipoDetectado, StringComparison.OrdinalIgnoreCase)
                || tipoDetectado.Contains(t.Nombre, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return coincidencias.Count == 1 ? coincidencias[0].Id : null;
    }

    /// <summary>
    /// La identidad siempre se confirma por DNI, nunca por el nombre — pero
    /// si el campo "nombreTrabajador" que ya extraen los proveedores de IA
    /// (ver AnthropicDocumentAIProvider et al.) no coincide ni con el
    /// Nombre+Apellidos oficiales ni con el Alias ya guardado, se devuelve
    /// como sugerencia de alias — un clic del Gestor en vez de tener que ir
    /// a Trabajadores a añadirlo a mano (ver Trabajador.AsignarAlias).
    ///
    /// <para>
    /// El DNI solo se cruza con los Trabajadores de la cartera de quien sube el archivo
    /// (<see cref="IAlcanceDatosService.ObtenerTrabajadorIdsVisiblesAsync"/>; ASVS 4.0.3 V4.2.1, OWASP API1). Es el
    /// mismo universo que el selector de Trabajador de los dos llamadores, <c>DrawerGestionDocumento</c> y
    /// <c>SubidaMasiva</c> (<c>AlcanceSelectorTrabajadores.Cartera</c>), así que nunca se sugiere a alguien que el
    /// formulario no deja elegir. Un DNI de un Trabajador fuera de la Asignación de Cartera devuelve lo mismo que un DNI
    /// desconocido —ni Id ni alias—, sin confirmar que exista en el Tenant. Cartera vacía: nadie (fallo cerrado).
    /// </para>
    /// </summary>
    private async Task<(Guid? TrabajadorId, string? AliasSugerido)> DetectarTrabajadorAsync(
        IReadOnlyDictionary<string, string?> campos, CancellationToken cancellationToken)
    {
        var dniDetectado = campos.GetValueOrDefault("documentoIdentidadTrabajador");
        if (string.IsNullOrWhiteSpace(dniDetectado))
            return (null, null);

        var dniNormalizado = NormalizarDni(dniDetectado);
        var trabajadorIdsVisibles = await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);
        var candidatos = trabajadorIdsVisibles is null
            ? trabajadoresContext.Trabajadores
            : trabajadoresContext.Trabajadores.Where(t => trabajadorIdsVisibles.Contains(t.Id));
        var trabajadores = await candidatos
            .Select(t => new { t.Id, t.Dni, t.Nombre, t.Apellidos, t.Alias })
            .ToListAsync(cancellationToken);

        var trabajador = trabajadores.FirstOrDefault(t => NormalizarDni(t.Dni) == dniNormalizado);
        if (trabajador is null)
            return (null, null);

        var nombreDetectado = campos.GetValueOrDefault("nombreTrabajador")?.Trim();
        if (string.IsNullOrWhiteSpace(nombreDetectado))
            return (trabajador.Id, null);

        var nombreOficial = $"{trabajador.Nombre} {trabajador.Apellidos}";
        var coincideConOficial = string.Equals(nombreDetectado, nombreOficial, StringComparison.OrdinalIgnoreCase);
        var coincideConAlias = trabajador.Alias is not null
            && string.Equals(nombreDetectado, trabajador.Alias, StringComparison.OrdinalIgnoreCase);

        var aliasSugerido = coincideConOficial || coincideConAlias ? null : nombreDetectado;

        return (trabajador.Id, aliasSugerido);
    }

    // string? — un trabajador anonimizado (Dni null) nunca debe casar con un
    // Dni detectado por IA: normaliza a "", que ninguna detección real produce.
    private static string NormalizarDni(string? dni) =>
        dni is null ? string.Empty : new string(dni.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
}
