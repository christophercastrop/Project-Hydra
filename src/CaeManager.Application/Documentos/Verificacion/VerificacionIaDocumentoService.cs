using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Cumplimiento;
using CaeManager.Application.Documentos;
using CaeManager.Application.DocumentosIa;
using CaeManager.Application.DocumentosIa.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Documentos.Verificacion;

/// <summary>
/// Lee por IA el archivo real de un Documento de Trabajador y genera una
/// revisión pendiente para confirmación humana (ver <see cref="ComputarMotivos"/>).
/// Nunca
/// corrige nada automáticamente (ver Issue #19, "corrección automática" es
/// una pieza con componente legal, pendiente de confirmación explícita del
/// usuario). Solo corre si el Tenant propietario tiene una instrucción
/// documentada vigente de tratamiento con IA (Nivel 0, DEC-33/REC-035, ver
/// <see cref="IInstruccionTratamientoIaService"/>), si el TipoDocumento
/// tiene la lectura IA activa a Nivel 1 (Administrador) y la verificación
/// activa (ver TipoDocumento.VerificacionIaActiva) — a diferencia de
/// DeteccionTrabajadoresService (Fase 36), esta primera versión no
/// comprueba el Nivel 2 (ConfiguracionIaDocumentoCliente): un Documento de
/// Trabajador no tiene un ClienteId directo, y derivarlo exige recorrer sus
/// Asignaciones a Centro — deliberadamente fuera de alcance de esta fase
/// (ver Project-Hydra-Negocio/tecnico/ROADMAP.md).
///
/// <b>Fuente de referencia pendiente de usar</b> (Project-Hydra-Negocio/tecnico/docs/ux-audit/PLAN-EJECUCION-UX.md § 0.7,
/// Lote 0-E): <see cref="TipoDocumento.CriteriosValidacion"/> es el texto de
/// criterios de aceptación copiado de la plataforma documental del cliente —
/// el campo que dice qué hace válido un documento de este tipo, en las
/// palabras del portal que lo va a aceptar o rechazar. Hoy esta comparación
/// solo mira fecha y firma; cuando se automatice la lectura contra los
/// criterios reales, ese campo es el insumo, no uno nuevo que haya que
/// modelar. Anotado aquí para que la sesión que lo implemente no tenga que
/// redescubrirlo.
///
/// <b>No confundir "no aplica" con "falló"</b> (D3): los primeros chequeos
/// de <see cref="ProcesarDocumentoAsync"/> (Documento sin archivo/Trabajador,
/// TipoDocumento sin verificación activa, revisión ya pendiente) terminan
/// devolviendo el motivo, sin abrir el archivo ni lanzar — son casos legítimos
/// donde no hay nada que verificar, pero tampoco se ha verificado nada, así
/// que el trabajo queda <c>Descartado</c> y no <c>Completado</c>. En cambio, no abrir el archivo o que el proveedor de IA
/// devuelva un <c>Result</c> fallido SÍ es un fallo real de la verificación,
/// y por eso ambos casos lanzan en vez de retornar: dejan que
/// <c>ProcesadorAnalisisDocumentoHostedService</c> (Infrastructure, que ya
/// sabe reintentar, capturar en Sentry y avisar sin mentir) lo trate como lo
/// que es, en vez de que <c>MarcarCompletado()</c> + la campana "ya está
/// revisado" mientan sobre un documento que nunca llegó a leerse.
///
/// <b>Una decisión manual siempre prevalece</b>: si entre el encolado y la
/// escritura alguien decidió el Documento a mano (una AprobacionDocumento
/// manual) o el Documento dejó de ser el que se encoló (otra
/// <c>Version</c>: renovación, corrección, archivo nuevo, eliminación,
/// anonimización), el resultado se descarta sin escribir nada y se devuelve
/// el motivo, con el que <c>ProcesadorAnalisisDocumentoHostedService</c>
/// marca el trabajo <c>Descartado</c>. Se comprueba dos veces: antes de leer
/// el archivo (para no pagar la IA) y dentro de la transacción que escribe,
/// con la fila del Documento bloqueada (ver
/// <see cref="ITransaccionDocumentoBloqueado"/>) — la que cuenta.
/// </summary>
public class VerificacionIaDocumentoService(
    IDocumentosQueryContext documentosContext, ITiposDocumentoQueryContext tiposDocumentoContext,
    ITrabajadoresQueryContext trabajadoresContext,
    IEmpresasQueryContext empresasContext,
    IFileStorageService almacenamiento,
    IExtraccionMetadatosDocumentoIaService extraccion,
    IRevisionIaDocumentoRepository revisionRepositorio,
    IInstruccionTratamientoIaService instruccionTratamientoIa,
    ITenantActual tenantActual,
    ITransaccionDocumentoBloqueado transaccion,
    IUnitOfWork unitOfWork,
    IPresupuestoMemoriaDocumentos presupuestoMemoria) : IVerificacionIaDocumentoService
{
    /// <summary>Por debajo de este umbral, la confianza general por sí sola ya justifica revisión humana (ver Issue #19, "70-95% revisar").</summary>
    private const int UmbralConfianzaBaja = 70;

    public async Task<string?> ProcesarDocumentoAsync(EncargoVerificacionIa encargo, CancellationToken cancellationToken = default)
    {
        var documentoId = encargo.DocumentoId;

        // Nivel 0 (DEC-33, REC-035), por delante de los niveles 1 y 2 que ya
        // existían: sin instrucción documentada vigente para este tenant, el
        // tratamiento con IA no se activa — sea cual sea la configuración de
        // TipoDocumento/ConfiguracionIaDocumentoCliente. tenantActual.TenantId
        // nulo (sin tenant resuelto) también falla cerrado, mismo criterio
        // que el resto del sistema.
        if (tenantActual.TenantId is not { } tenantId || !await instruccionTratamientoIa.EstaHabilitadaAsync(tenantId, cancellationToken))
            return "No consta habilitado el tratamiento con IA para el Tenant propietario: el Documento no se verificó.";

        var documento = await documentosContext.Documentos.FirstOrDefaultAsync(d => d.Id == documentoId, cancellationToken);

        if (documento is null || documento.TrabajadorId is null || string.IsNullOrWhiteSpace(documento.ArchivoUrl))
            return "El Documento ya no existe, no es de un Trabajador o no tiene archivo: no hay nada que verificar.";

        var tipoDocumento = await tiposDocumentoContext.TiposDocumento
            .Include(t => t.Aliases)
            .FirstOrDefaultAsync(t => t.Id == documento.TipoDocumentoId, cancellationToken);

        if (tipoDocumento is null || !tipoDocumento.LecturaIaActiva || !tipoDocumento.VerificacionIaActiva)
            return "El Tipo de Documento no existe o no tiene activa la lectura con IA o la verificación con IA.";

        var yaHayRevisionPendiente = await documentosContext.RevisionesIaDocumento
            .AnyAsync(r => r.DocumentoId == documentoId && !r.Resuelta, cancellationToken);

        // Puede ser la que dejó este mismo trabajo si el proceso cayó, o falló
        // el guardado, entre escribirla y cerrar el trabajo: la revisión no
        // guarda qué trabajo la creó, así que no se distingue de una ajena. Se
        // descarta igual: la revisión sigue en su bandeja, y lo que falta es la
        // campana y, si no llegó a contarse, la unidad de la métrica.
        if (yaHayRevisionPendiente)
            return "El Documento ya tenía una revisión por resolver: no se verificó de nuevo.";

        // Primera comprobación, sin bloqueo: si el resultado ya se sabe
        // descartable, no se paga la llamada al proveedor de IA. No sustituye
        // a la de dentro de la transacción, que es la que cuenta.
        var motivoDescartePrevio = await MotivoDescarteAsync(encargo, documento.Version, cancellationToken);
        if (motivoDescartePrevio is not null)
            return motivoDescartePrevio;

        // La copia que analiza la IA sigue reservada en el presupuesto de memoria hasta que acaba la extracción
        // (OWASP API4:2023, ASVS 4.0.3 V12.1.1): el flujo del almacenamiento solo retiene la suya mientras está abierto.
        LecturaAlmacenadaParaAnalisis lectura;
        try
        {
            lectura = await LecturaAlmacenadaParaAnalisis.LeerAsync(almacenamiento, presupuestoMemoria, documento.ArchivoUrl, cancellationToken);
        }
        catch (FileNotFoundException)
        {
            // Se relanza SIN envolver, a propósito: DiskFileStorageService
            // ya normaliza a FileNotFoundException el
            // único caso realmente determinista de este catch (el archivo no
            // existe o no resuelve a este tenant) — no va a aparecer en un
            // segundo intento. Dejar pasar el tipo intacto es lo que permite
            // a ProcesadorAnalisisDocumentoHostedService reconocerlo y no
            // gastar los reintentos de TrabajoAnalisisDocumento.MaximoIntentos
            // (cada uno sería otro evento de Sentry sin ninguna posibilidad
            // de éxito) en vez de tragárselo como antes.
            throw;
        }
        catch (DocumentoMayorQueElPresupuestoException)
        {
            // Pesa más de lo que se puede leer aquí: esperar no lo cambia, así que acaba en manos de una persona.
            throw new DocumentoSinTextoException($"El Documento {documentoId} es demasiado grande para verificarlo automáticamente.");
        }
        // Sin memoria libre ahora mismo tampoco se envuelve: no es un fallo, y quien procesa la cola lo aplaza.
        catch (Exception ex) when (ex is not (OperationCanceledException or PresupuestoMemoriaAgotadoException))
        {
            // Cualquier otro fallo al abrir (red, el backend de almacenamiento
            // caído, un timeout) sí puede ser transitorio — se envuelve para
            // no perder el contexto, pero se deja reintentar como el resto.
            // No se traga el fallo: antes moría aquí con solo un log y el
            // trabajo seguía su curso hasta MarcarCompletado() como si el
            // documento sí se hubiera revisado (ver
            // ProcesadorAnalisisDocumentoHostedService, que interpreta "no
            // lanzó" como éxito y avisa al usuario "ya está revisado" sin que
            // se haya revisado nada — la trampa que Issue de D3 identificó).
            throw new InvalidOperationException(
                $"No se pudo abrir el archivo del Documento {documentoId} para verificación IA.", ex);
        }

        Result<MetadatosDocumentoExtraidosDto> resultadoExtraccion;
        using (lectura)
        {
            resultadoExtraccion = await extraccion.ExtraerAsync(lectura.Contenido, tipoDocumento.Nombre, documentoId, cancellationToken);
        }

        if (resultadoExtraccion.EsFallido)
        {
            LimitesLecturasIa.LanzarSiEsUnLimite(resultadoExtraccion.Error);

            // Sin texto en ninguna página, otro intento pagaría el mismo OCR para nada: tipo propio, sin
            // reintentos (ver SeguimientoReintentosAnalisisIa).
            // Lo mismo si leerlo pasó de los límites de la lectura local o le faltan páginas.
            if (resultadoExtraccion.Error.Codigo is DocumentAIRouterService.CodigoDocumentoSinTexto
                or ErroresLecturaPdf.LimiteSuperado or ErroresLecturaPdf.PaginasIncompletas)
                throw new DocumentoSinTextoException($"La verificación IA no encontró texto en el Documento {documentoId}.");

            // Mismo criterio que el catch de arriba: un Result fallido del
            // proveedor de IA (proveedor caído, sin API key, respuesta
            // inválida...) no es "nada que revisar" — es un fallo real de la
            // verificación, y debe contar como tal en vez de como éxito.
            throw new InvalidOperationException(
                $"Verificación IA del Documento {documentoId} no disponible: {resultadoExtraccion.Error.Codigo} — {resultadoExtraccion.Error.Mensaje}");
        }

        var extraido = resultadoExtraccion.Valor;

        // El Trabajador al que se subió el Documento, para la alerta de titular. Si no se encuentra, no hay con quién
        // cotejar y la lectura sale con alerta (falla cerrado).
        var titular = await trabajadoresContext.Trabajadores
            .Where(t => t.Id == documento.TrabajadorId)
            .Select(t => new TitularEsperado(t.Nombre + " " + t.Apellidos, t.Alias))
            .FirstOrDefaultAsync(cancellationToken);

        // La Empresa del Trabajador, para la alerta de empleador, con el mismo criterio.
        var empleador = await trabajadoresContext.Trabajadores
            .Where(t => t.Id == documento.TrabajadorId)
            .Join(empresasContext.Empresas, t => t.EmpresaId ?? t.SubcontrataId, e => (Guid?)e.Id,
                (_, e) => new EmpleadorEsperado(e.RazonSocial, e.Cif))
            .FirstOrDefaultAsync(cancellationToken);
        var motivos = ComputarMotivos(documento, tipoDocumento, extraido, titular, empleador);

        // Las entidades se construyen fuera de la transacción: si la
        // estrategia de reintentos repite la operación, volver a Agregar la
        // misma instancia no la duplica.
        var revision = RevisionIaDocumento.Crear(
            documentoId, extraido.ConfianzaGeneral, extraido.TipoDetectado,
            extraido.FechaEmisionDetectada, extraido.FechaVencimientoDetectada, extraido.TieneFirma,
            ComponerMotivo(motivos));

        // La comprobación que decide y la escritura, en la misma transacción
        // y con la fila del Documento bloqueada: una decisión manual
        // concurrente o se confirma antes (y aquí se ve) o espera a que esto
        // termine. Una decisión manual siempre prevalece sobre la automática.
        return await transaccion.EjecutarAsync(documentoId, async (versionActual, ct) =>
        {
            // Idempotencia ante la estrategia de reintentos: si un intento
            // anterior llegó a confirmar (commit ambiguo) y la operación se
            // repite, lo escrito ya está y no se vuelve a escribir — ni se
            // confunde la revisión propia, ya pendiente, con una ajena.
            if (await YaSeAplicoAsync(revision, ct))
                return (string?)null;

            var motivoDescarte = await MotivoDescarteAsync(encargo, versionActual, ct);
            if (motivoDescarte is not null)
                return motivoDescarte;

            // Cierra la carrera con una decisión manual que aún no ha
            // confirmado: toda aprobación manual resuelve una revisión
            // pendiente en su misma transacción, y esas filas están
            // bloqueadas. Si la revisión sigue pendiente aquí, la decisión
            // manual está por llegar (o en curso) y prevalece; si ya se
            // resolvió, este bloqueo esperó a su commit y la comprobación de
            // arriba vio su AprobacionDocumento.
            var hayRevisionPendiente = await documentosContext.RevisionesIaDocumento
                .AnyAsync(r => r.DocumentoId == documentoId && !r.Resuelta, ct);
            if (hayRevisionPendiente)
                return "Hay una revisión del Documento pendiente de decisión manual.";

            // La de esta lectura, no la última del Documento: si el trabajo se dio por estancado, otra ejecución pudo dejar la suya.
            if (extraido.AuditoriaId is { } auditoriaId && revision.AuditoriaExtraccionIaId is null)
                revision.VincularAuditoriaExtraccionIa(auditoriaId);
            revisionRepositorio.Agregar(revision);

            await unitOfWork.SaveChangesAsync(ct);
            return (string?)null;
        }, cancellationToken);
    }

    private Task<bool> YaSeAplicoAsync(RevisionIaDocumento revision, CancellationToken cancellationToken) =>
        documentosContext.RevisionesIaDocumento.AnyAsync(r => r.Id == revision.Id, cancellationToken);

    /// <summary>
    /// Por qué el resultado de esta verificación ya no puede aplicarse, o
    /// <c>null</c> si sí. Tres motivos, todos de "llegó tarde": el Documento
    /// desapareció, cambió de versión desde que se encoló (renovación,
    /// corrección, archivo nuevo, anonimización), o alguien lo decidió a mano
    /// desde entonces (una AprobacionDocumento manual: resolver, corregir o
    /// aplicar una revisión). La decisión manual anterior al encolado no
    /// cuenta: es la que esta verificación viene a revisar.
    /// </summary>
    private async Task<string?> MotivoDescarteAsync(EncargoVerificacionIa encargo, Guid? versionActual, CancellationToken cancellationToken)
    {
        if (versionActual is not { } version)
            return "El Documento ya no existe o fue eliminado antes de aplicar la verificación.";

        // Historial inmutable (D5/D8): si otro Documento sustituyó a este mientras la verificación estaba en cola o en
        // vuelo, el resultado llega tarde a un documento que ya no está en uso. Se descarta y el trabajo queda como
        // descartado con este motivo (MarcarDescartado); ni la aprobación ni la revisión tocan el documento del
        // historial. Va antes que la comparación de versión: sustituir cambia la versión, y la causa que se registra
        // tiene que ser la sustitución, no un «cambió» genérico (ni depender de que el encargo lleve versión).
        var sigueOperativo = await documentosContext.Documentos.Where(DocumentoOperativo.Expresion)
            .AnyAsync(d => d.Id == encargo.DocumentoId, cancellationToken);
        if (!sigueOperativo)
            return "El Documento ya está en el historial (otro lo sustituyó) o dejó de estar en uso antes de aplicar la verificación: el resultado no se aplica.";

        if (encargo.VersionDocumentoEncolada is { } versionEncolada && versionEncolada != version)
            return "El Documento cambió después de encolar la verificación (renovación, corrección, archivo nuevo o anonimización): el resultado corresponde a una versión anterior.";

        var hayDecisionManualPosterior = await documentosContext.AprobacionesDocumento.AnyAsync(
            a => a.DocumentoId == encargo.DocumentoId
                && a.Tipo == TipoAprobacionDocumento.Manual
                && a.CreadaEnUtc >= encargo.EncoladoEnUtc,
            cancellationToken);

        return hayDecisionManualPosterior
            ? "Un usuario decidió el Documento a mano después de encolar la verificación."
            : null;
    }

    /// <summary>
    /// La IA solo propone: toda lectura requiere confirmación humana. El contraste,
    /// la confianza y las discrepancias aportan motivos; el tipo detectado se coteja
    /// con el nombre y los alias del catálogo, y el nombre leído con el Trabajador
    /// (<see cref="CotejoTitularDocumento"/>; <paramref name="titular"/> null = no hay
    /// con quién cotejar, que cuenta como «no coincide»). El empleador leído se coteja con la
    /// Empresa del Trabajador (<see cref="CotejoEmpleadorDocumento"/>; <paramref name="empleador"/>
    /// null = no hay con quién cotejar, y un empleador leído no coincide); si el documento no lo
    /// dice, no hay alerta ni se afirma que coincida. Las alertas deterministas
    /// (<see cref="MotivosRevisionIa"/>) van primero: el motivo persistido se recorta
    /// por el final, y de ellas depende que la revisión no se acepte en bloque. Entre
    /// ellas, primero las que la pantalla no enseña en otro sitio: el tipo, la fecha y la
    /// firma también salen en la comparación campo a campo de la Revisión IA, el nombre y el
    /// empleador leídos no. La marca <see cref="MotivosRevisionIa.TitularCotejado"/> va la última:
    /// si el recorte se la lleva, la revisión no entra en bloque.
    ///
    /// Todo Documento que llega aquí es de Trabajador (<see cref="ProcesarDocumentoAsync"/>)
    /// y se trata como nominativo: sin nombre leído, alerta. Sin tipo leído, también
    /// (<see cref="MotivosRevisionIa.TipoNoLeido"/>): sin tipo no hay con qué cotejar el del catálogo.
    /// </summary>
    internal static List<string> ComputarMotivos(
        Documento documento, TipoDocumento tipoDocumento, MetadatosDocumentoExtraidosDto extraido, TitularEsperado? titular,
        EmpleadorEsperado? empleador = null)
    {
        var motivos = new List<string>();

        if (extraido.PaginasSinLeer > 0)
            motivos.Add(MotivosRevisionIa.LecturaParcial(extraido.PaginasSinLeer));

        var contraste = extraido.Contraste;
        if (contraste is null)
        {
            motivos.Add(MotivosRevisionIa.SinContraste);
        }
        else
        {
            if (contraste.PareceDirigidoAlModelo)
                motivos.Add(MotivosRevisionIa.TextoDirigidoAlLector);

            if (contraste.MencionaNoAptoORestriccion)
                motivos.Add(MotivosRevisionIa.NoAptoORestriccion);

            if (extraido.FechaEmisionDetectada is { } fechaLeida && !contraste.ContieneFecha(fechaLeida))
                motivos.Add(MotivosRevisionIa.FechaEmisionNoEscrita);
        }

        var cotejo = titular is null
            ? CotejoTitularDocumento.Cotejar(extraido.NombreTitularDetectado, string.Empty, null)
            : CotejoTitularDocumento.Cotejar(extraido.NombreTitularDetectado, titular.NombreOficial, titular.Alias);
        if (cotejo == ResultadoCotejoNombreTitular.NoCoincide)
            motivos.Add(MotivosRevisionIa.TitularNoCoincide);
        else if (cotejo == ResultadoCotejoNombreTitular.SinNombreLeido)
            motivos.Add(MotivosRevisionIa.TitularNoLeido);

        if (CotejoEmpleadorDocumento.Cotejar(
                extraido.NombreEmpleadorDetectado, extraido.IdentificadorEmpleadorDetectado,
                empleador?.RazonSocial ?? string.Empty, empleador?.IdentificadorFiscal) == ResultadoCotejoEmpleador.NoCoincide)
            motivos.Add(MotivosRevisionIa.EmpleadorNoCoincide);

        var tipoLeido = !string.IsNullOrWhiteSpace(extraido.TipoDetectado);
        if (tipoLeido
            && !string.Equals(extraido.TipoDetectado!.Trim(), tipoDocumento.Nombre.Trim(), StringComparison.OrdinalIgnoreCase)
            && !tipoDocumento.Aliases.Any(a => string.Equals(extraido.TipoDetectado.Trim(), a.Texto.Trim(), StringComparison.OrdinalIgnoreCase)))
            motivos.Add(MotivosRevisionIa.TipoNoCoincide);
        else if (!tipoLeido)
            motivos.Add(MotivosRevisionIa.TipoNoLeido);

        if (extraido.FechaEmisionDetectada is { } fechaDetectada && fechaDetectada != documento.FechaEmision)
            motivos.Add(MotivosRevisionIa.FechaIntroducidaNoCoincide);

        // null y false se tratan igual a propósito: "no hay firma" y "no se
        // sabe si hay firma" son ambos ausencia de prueba de firma, y ninguno
        // de los dos puede sostener una aprobación sin revisión.
        if (extraido.TieneFirma is not true)
            motivos.Add(MotivosRevisionIa.SinEvidenciaDeFirma);

        if (extraido.ConfianzaGeneral < UmbralConfianzaBaja)
            motivos.Add($"Confianza baja ({extraido.ConfianzaGeneral}%)");

        if (extraido.FechaEmisionDetectada is null)
            motivos.Add("No se pudo verificar la fecha de emisión en el documento");

        if (cotejo == ResultadoCotejoNombreTitular.Coincide)
            motivos.Add(MotivosRevisionIa.TitularCotejado);

        return motivos;
    }

    /// <summary>El texto que se persiste: sin otro motivo que la marca del titular, la propuesta lista y la marca.</summary>
    internal static string ComponerMotivo(IReadOnlyList<string> motivos) =>
        motivos.All(m => m == MotivosRevisionIa.TitularCotejado)
            ? string.Join("; ", motivos.Prepend("Propuesta lista para confirmación humana"))
            : string.Join("; ", motivos);
}

/// <summary>El nombre oficial («Nombre Apellidos») y el alias del Trabajador al que se subió el Documento.</summary>
public sealed record TitularEsperado(string NombreOficial, string? Alias);

/// <summary>La razón social y el identificador fiscal, si consta, de la Empresa del Trabajador al que se subió el Documento.</summary>
public sealed record EmpleadorEsperado(string RazonSocial, string? IdentificadorFiscal);
