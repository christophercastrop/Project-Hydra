using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Cumplimiento;
using CaeManager.Application.Documentos;
using CaeManager.Application.DocumentosIa;
using CaeManager.Application.Empresas;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Notificaciones;
using CaeManager.Domain.Trabajadores;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Trabajadores.Deteccion;

/// <summary>
/// Compara el listado de trabajadores extraído por IA de un Documento de
/// Empresa (p. ej. ITA, RNT/TC2) contra los Trabajadores activos de esa
/// misma Empresa (nunca de Subcontrata — tiene su propia documentación
/// separada, y no aparece en documentos de Seguridad Social de la Empresa
/// contratista), y registra una DeteccionTrabajador pendiente por cada
/// discrepancia: alguien en el documento sin alta (Nuevo), o alguien de
/// alta que ya no aparece (Ausente, solo en listados generales).
/// Un listado específico de un Tenant TCE o de un Centro de Trabajo solo permite proponer altas.
/// Solo corre si el Tenant propietario
/// tiene una instrucción documentada vigente de tratamiento con IA (Nivel 0,
/// DEC-33/REC-035, ver <see cref="IInstruccionTratamientoIaService"/>), si
/// el TipoDocumento tiene la lectura IA activa a Nivel 1 (Administrador) y,
/// cuando la Empresa presta servicio a algún Cliente, si al menos uno de
/// esos Clientes no la tiene desactivada a Nivel 2 — ver
/// ConfiguracionIaDocumentoCliente (Fase 35). Si ya hay una detección
/// pendiente sin resolver para el mismo documento, no duplica.
///
/// <b>No confundir "no aplica" con "falló"</b> (mismo criterio que
/// VerificacionIaDocumentoService, D3): los primeros chequeos de
/// <see cref="ProcesarDocumentoAsync"/> (Documento sin archivo/Empresa,
/// TipoDocumento sin detección activa, todos los Clientes la tienen
/// desactivada, detección ya pendiente) terminan devolviendo el motivo, sin
/// abrir el archivo ni lanzar — son casos legítimos donde no hay nada que
/// detectar, pero tampoco se ha leído nada, así que el trabajo queda
/// <c>Descartado</c> y no <c>Completado</c>. En cambio, no abrir el archivo o que el proveedor de IA devuelva un
/// <c>Result</c> fallido SÍ es un fallo real de la detección, y por eso
/// ambos casos lanzan en vez de retornar: dejan que
/// <c>ProcesadorAnalisisDocumentoHostedService</c> (Infrastructure, que ya
/// sabe reintentar, capturar en Sentry y avisar sin mentir) lo trate como lo
/// que es, en vez de que <c>MarcarCompletado()</c> + la campana "Detección
/// de personal terminada" mientan sobre un documento que nunca llegó a
/// leerse.
///
/// <b>El listado extraído no se trata como un hecho</b>: sale de un PDF que
/// un tercero pudo preparar y de una lectura que pudo fallar, así que antes
/// de decidir un alta o una baja se deduplica, se acota su tamaño (ver
/// <c>MaximoTrabajadoresPorDocumento</c>), se exige dígito de control válido
/// para proponer altas y se descarta como fallo de lectura un listado general
/// que no reconoce a ningún Trabajador de la plantilla activa.
/// </summary>
public class DeteccionTrabajadoresService(
    IDocumentosQueryContext documentosContext, IEmpresasQueryContext empresasContext, ITiposDocumentoQueryContext tiposDocumentoContext, ITrabajadoresQueryContext trabajadoresContext,
    IFileStorageService almacenamiento,
    IExtraccionTrabajadoresIaService extraccion,
    IDeteccionTrabajadorRepository deteccionRepositorio,
    INotificacionUsuarioRepository notificacionRepositorio,
    IInstruccionTratamientoIaService instruccionTratamientoIa,
    ITenantActual tenantActual,
    IUnitOfWork unitOfWork,
    IPresupuestoMemoriaDocumentos presupuestoMemoria) : IDeteccionTrabajadoresService
{
    public async Task<string?> ProcesarDocumentoAsync(Guid documentoId, CancellationToken cancellationToken = default)
    {
        // Nivel 0 (DEC-33, REC-035) — ver el mismo gate en VerificacionIaDocumentoService.
        if (tenantActual.TenantId is not { } tenantId || !await instruccionTratamientoIa.EstaHabilitadaAsync(tenantId, cancellationToken))
            return "No consta habilitado el tratamiento con IA para el Tenant propietario: no se buscaron altas ni bajas.";

        // Solo se analiza lo que está en uso: el análisis tardío de un documento que ya pasó al historial no lo toca.
        var documento = await documentosContext.Documentos.OperativosConEspecificos(incluirlos: true).FirstOrDefaultAsync(d => d.Id == documentoId, cancellationToken);

        if (documento is null || documento.EmpresaId is null || string.IsNullOrWhiteSpace(documento.ArchivoUrl))
            return "El Documento ya no está en uso, no es de una Empresa o no tiene archivo: no hay nada que leer.";

        var empresaId = documento.EmpresaId.Value;
        var clientesVinculados = await empresasContext.ClientesVinculadosAsync(empresaId, cancellationToken);
        if (await CondicionesDeteccionTrabajadores.MotivoParaNoLeerAsync(
                documento, clientesVinculados, tiposDocumentoContext, trabajadoresContext, cancellationToken) is { } motivo)
            return motivo;

        var tipoDocumento = await tiposDocumentoContext.TiposDocumento
            .FirstAsync(t => t.Id == documento.TipoDocumentoId, cancellationToken);

        // La copia que lee la IA sigue reservada en el presupuesto de memoria hasta que acaba la extracción
        // (OWASP API4:2023, ASVS 4.0.3 V12.1.1): el flujo del almacenamiento solo retiene la suya mientras está abierto.
        LecturaAlmacenadaParaAnalisis lectura;
        try
        {
            lectura = await LecturaAlmacenadaParaAnalisis.LeerAsync(almacenamiento, presupuestoMemoria, documento.ArchivoUrl, cancellationToken);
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
        catch (DocumentoMayorQueElPresupuestoException)
        {
            // Pesa más de lo que se puede leer aquí: esperar no lo cambia, así que acaba en manos de una persona.
            throw new DocumentoSinTextoException($"El Documento {documentoId} es demasiado grande para analizarlo automáticamente.");
        }
        // Sin memoria libre ahora mismo tampoco se envuelve: no es un fallo, y quien procesa la cola lo aplaza.
        catch (Exception ex) when (ex is not (OperationCanceledException or PresupuestoMemoriaAgotadoException))
        {
            // Cualquier otro fallo al abrir (red, el backend de
            // almacenamiento caído, un timeout) sí puede ser transitorio —
            // se envuelve para no perder el contexto, pero se deja
            // reintentar como el resto.
            throw new InvalidOperationException(
                $"No se pudo abrir el archivo del Documento {documentoId} para lectura IA.", ex);
        }

        var resultadoExtraccion = await lectura.AnalizarAsync(contenido =>
            extraccion.ExtraerAsync(contenido, cancellationToken, documentoId));

        if (resultadoExtraccion.EsFallido)
        {
            LimitesLecturasIa.LanzarSiEsUnLimite(resultadoExtraccion.Error);

            // Le faltan páginas al archivo, o leerlo pasó de los límites: repetirlo da lo mismo, y con parte del listado no se
            // propone ninguna baja.
            if (resultadoExtraccion.Error.Codigo is ErroresLecturaPdf.PaginasIncompletas or ErroresLecturaPdf.LimiteSuperado)
                throw new DocumentoSinTextoException($"No se pudieron leer todas las páginas del Documento {documentoId}.");

            // Mismo criterio que el catch de arriba: un Result fallido del
            // proveedor de IA no es "nada que detectar" — es un fallo real
            // de la detección.
            throw new InvalidOperationException(
                $"Lectura IA del Documento {documentoId} no disponible: {resultadoExtraccion.Error.Codigo} — {resultadoExtraccion.Error.Mensaje}");
        }

        // El listado que devuelve el modelo es una propuesta hostil, no un
        // hecho: sale de un PDF que un tercero pudo preparar y de un OCR que
        // pudo leer mal. Se deduplica y se acota antes de dejarle decidir
        // nada.
        var extraidos = resultadoExtraccion.Valor
            .Where(e => !string.IsNullOrWhiteSpace(e.Dni))
            .GroupBy(NormalizarDni)
            .Select(grupo => grupo.First())
            .ToList();

        if (extraidos.Count > MaximoTrabajadoresPorDocumento)
        {
            throw new InvalidOperationException(
                $"La lectura IA del Documento {documentoId} devolvió {extraidos.Count} trabajadores, " +
                $"por encima del máximo razonable de {MaximoTrabajadoresPorDocumento} para un documento de Seguridad Social.");
        }

        var dnisExtraidos = extraidos.Select(NormalizarDni).ToHashSet();

        var trabajadoresActivos = await trabajadoresContext.Trabajadores
            .Where(t => t.EmpresaId == empresaId && !t.EstaEliminado)
            .ToListAsync(cancellationToken);

        var sigueOperativo = await documentosContext.Documentos.OperativosConEspecificos(incluirlos: true)
            .AnyAsync(d => d.Id == documentoId && d.EmpresaId == empresaId, cancellationToken);
        if (!sigueOperativo)
            return "El documento dejó de estar en uso durante la lectura.";

        // Guarda contra la baja masiva. Antes, una extracción vacía —el
        // desenlace más común de un OCR que falla sobre un escaneado malo, y
        // también el que produciría un PDF preparado para que el modelo no
        // devuelva nada— dejaba dnisExtraidos vacío y marcaba como Ausente a
        // TODOS los trabajadores activos de la Empresa, con su notificación al
        // gestor. Que ninguno de los trabajadores de alta aparezca en un ITA o
        // un RNT de esa misma Empresa no es una plantilla que se ha ido
        // entera: es un documento que no se ha leído, o que no habla de esta
        // plantilla. Se trata como el fallo de detección que es, y así el
        // usuario recibe "Detección de personal no disponible — revísalo tú
        // manualmente" en vez de una cola de bajas inventadas.
        //
        // El criterio es la intersección vacía, no un porcentaje: no hace
        // falta elegir un umbral arbitrario para separar la rotación real
        // (donde los que siguen de alta sí aparecen) del fallo de lectura.
        // El listado específico puede cubrir solo a quienes entran en un Centro de Trabajo.
        // Si todos son nuevos tampoco cabe inferir bajas en el resto de la plantilla.
        var esGeneral = documento.Destinatario is null;
        if (trabajadoresActivos.Count > 0 && (esGeneral || extraidos.Count == 0)
            && !trabajadoresActivos.Any(t => dnisExtraidos.Contains(NormalizarDni(t.Dni))))
        {
            throw new InvalidOperationException(
                $"La lectura IA del Documento {documentoId} no reconoció a ninguno de los {trabajadoresActivos.Count} " +
                "trabajadores de alta de la Empresa: se descarta como fallo de lectura en vez de proponer su baja.");
        }

        // Altas solo con identificador verificable: un DNI/NIE con dígito de
        // control correcto es la prueba más barata de que la fila salió del
        // documento y no de una alucinación o de una instrucción incrustada.
        // Las bajas, en cambio, se calculan contra TODOS los DNI extraídos,
        // válidos o no — un pasaporte u otro identificador que este validador
        // no reconoce sigue sirviendo para confirmar que ese trabajador está
        // en el documento, y descartarlo lo convertiría en una baja falsa.
        var nuevos = extraidos
            .Where(e => EsDocumentoIdentidadValido(e.Dni))
            .Where(e => trabajadoresActivos.All(t => NormalizarDni(t.Dni) != NormalizarDni(e.Dni)))
            .ToList();

        List<Trabajador> ausentes = esGeneral
            ? trabajadoresActivos.Where(t => !dnisExtraidos.Contains(NormalizarDni(t.Dni))).ToList()
            : [];

        // Leído y comparado sin diferencias: es un análisis hecho, no un descarte.
        if (nuevos.Count == 0 && ausentes.Count == 0)
            return null;

        // El procesador guarda las propuestas y los avisos al cerrar el intento.
        // Si hay que reintentarlo, conserva el trabajo tal como estaba al empezar el lote.
        var restauracion = unitOfWork as IRestauracionCambiosDeComando
            ?? throw new InvalidOperationException("La unidad de trabajo debe permitir restaurar las detecciones.");
        using var lote = restauracion.CapturarRestauracion();
        try
        {
            foreach (var nuevo in nuevos)
                deteccionRepositorio.Agregar(DeteccionTrabajador.Nuevo(documentoId, empresaId, nuevo.Nombre, nuevo.Apellidos, nuevo.Dni));

            foreach (var ausente in ausentes)
                deteccionRepositorio.Agregar(DeteccionTrabajador.Ausente(documentoId, empresaId, ausente.Id, ausente.Nombre, ausente.Apellidos, ausente.Dni ?? string.Empty));

            await NotificarGestoresAsync(empresaId, tipoDocumento, clientesVinculados, nuevos.Count, ausentes.Count, cancellationToken);
            return null;
        }
        catch
        {
            lote.Restaurar();
            throw;
        }
    }

    private async Task NotificarGestoresAsync(
        Guid empresaId, TipoDocumento tipoDocumento, IReadOnlyList<Guid> clientesVinculados,
        int nuevos, int ausentes, CancellationToken cancellationToken)
    {
        var empresa = await empresasContext.Empresas.FirstOrDefaultAsync(e => e.Id == empresaId, cancellationToken);

        var gestoresANotificar = await empresasContext.GestoresDeReferenciaAsync(clientesVinculados, cancellationToken);

        var partes = new List<string>();
        if (nuevos > 0) partes.Add($"{nuevos} nuevo(s)");
        if (ausentes > 0) partes.Add($"{ausentes} ausente(s)");

        var mensaje = $"Se detectaron posibles cambios de personal en \"{empresa?.RazonSocial}\" a partir de un documento {tipoDocumento.Nombre}: {string.Join(", ", partes)}.";

        foreach (var gestorId in gestoresANotificar)
            notificacionRepositorio.Agregar(new NotificacionUsuario(
                gestorId, "Cambios de personal detectados", mensaje,
                urlAccion: $"/empresas/{empresaId}/deteccion-trabajadores", textoAccion: "Revisar"));
    }

    /// <summary>
    /// Tope de cardinalidad del listado extraído. Un ITA o un RNT de una sola
    /// Empresa no lista decenas de miles de personas; una respuesta así es una
    /// alucinación o una respuesta envenenada, y procesarla significaría
    /// insertar esas filas en la cola de revisión del gestor.
    /// </summary>
    private const int MaximoTrabajadoresPorDocumento = 2000;

    /// <summary>
    /// Dígito de control de DNI y NIE españoles, con el mismo
    /// <see cref="ValidadorIdentificacion"/> que usa el resto del dominio (p.
    /// ej. la columna «Comprobación» de la pantalla) — antes este servicio
    /// tenía su propia copia del algoritmo, que podía divergir en silencio de
    /// la del validador compartido.
    ///
    /// Solo se usa para decidir si se propone un ALTA — ver el comentario en
    /// <see cref="ProcesarDocumentoAsync"/> sobre por qué las bajas no pueden
    /// depender de esto. Un identificador que no sea DNI/NIE (pasaporte,
    /// documento extranjero, o un CIF/NIF de empresa) devuelve <c>false</c>
    /// aquí: es correcto para el uso que se le da, y por eso ese uso está
    /// acotado.
    ///
    /// Acepta <c>null</c> desde que un Trabajador anonimizado puede no tener
    /// Dni: <see cref="NormalizarDni"/> lo lleva a cadena vacía, que
    /// <see cref="ValidadorIdentificacion.Analizar"/> rechaza sin caso especial.
    /// </summary>
    private static bool EsDocumentoIdentidadValido(string? documentoIdentidad)
    {
        var resultado = ValidadorIdentificacion.Analizar(NormalizarDni(documentoIdentidad));
        return resultado.EsValido && resultado.Tipo is TipoIdentificacion.Dni or TipoIdentificacion.Nie;
    }

    // string? — un trabajador anonimizado (Dni null) nunca debe casar con un
    // Dni extraído de un documento: normaliza a "", que ninguna extracción
    // real produce tras el Trim(). Quita también guiones y espacios
    // intermedios (no solo los de los extremos): antes del ratchet de
    // 2026-09-11, "12345678Z" y "12345678-Z" sobrevivían como dos
    // identificadores distintos, tanto al deduplicar el listado extraído
    // como al compararlo con la plantilla — ver
    // DeteccionTrabajadoresServiceTests.Normaliza_guiones_y_espacios_al_deduplicar_y_comparar.
    private static string NormalizarDni(string? dni) =>
        dni?.Trim().ToUpperInvariant().Replace("-", string.Empty).Replace(" ", string.Empty) ?? string.Empty;
    private static string NormalizarDni(TrabajadorExtraidoDto trabajador) => NormalizarDni(trabajador.Dni);
}
