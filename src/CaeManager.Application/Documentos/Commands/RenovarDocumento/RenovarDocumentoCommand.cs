using System.Text.Json.Serialization;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Documentos.Acreditacion;
using CaeManager.Application.Gestiones;
using CaeManager.Application.Documentos.Eventos;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores.Deteccion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Documentos.Commands.RenovarDocumento;

/// <summary>
/// Renovar un Documento. <b>Con archivo nuevo</b> crea un Documento nuevo del mismo titular y Tipo y sustituye
/// al anterior (<see cref="Documento.SustituirPor"/>): el anterior pasa al historial con su archivo, sus fechas y sus
/// acreditaciones intactos, y el nuevo es el único operativo de la unidad. <b>El Id cambia</b> (D8 del diseño del
/// documento efectivo): el comando devuelve el Id del Documento que queda en uso, y quien guarde enlaces tiene que
/// usar ese; un enlace al Id antiguo abre el historial con «sustituido por…». <b>Sin archivo nuevo</b> no hay nada que
/// sustituir: es una corrección de fechas o comentarios del mismo registro (<see cref="Documento.CorregirVigencia"/>) y
/// devuelve el mismo Id. Tras la aceptación del Tenant TCE, las condiciones solo se cambian por sustitución.
/// Los comentarios internos siguen siendo editables, y cambiar solo una nota no toca las acreditaciones de plataforma.
/// Un Documento que ya está en el historial no se renueva ni se corrige.
///
/// <paramref name="Version"/> es la del registro tal como lo vio quien
/// renueva (llega en <c>DocumentoDetalleDto</c>) — mismo patrón que
/// <see cref="Application.Clientes.Commands.EditarCliente.EditarClienteCommand"/>.
/// <see cref="Guid.Empty"/> significa "sin comprobación", para los
/// llamadores que todavía no la propagan.
///
/// <paramref name="NoCaduca"/> es la confirmación expresa de que el documento
/// renovado no caduca; sin ella y sin fecha, queda
/// <see cref="VigenciaDocumento.SinConfirmar"/> (ver
/// <see cref="CalculadoraEstadoDocumento.ResolverVigencia"/>).
///
/// <paramref name="VencimientoRevisado"/>: quien corrige ha visto el campo del vencimiento, así que vacío significa que el
/// documento no trae fecha propia. Sin él, y sin archivo nuevo, se mantiene la propia que constaba
/// (<see cref="CalculadoraEstadoDocumento.FechaVencimientoPropia"/>).
///
/// <paramref name="VencimientoSinTocar"/>: quien corrige no ha cambiado el vencimiento ni «no caduca» desde que abrió el
/// formulario, así que lo que llega en esos campos es lo que se le enseñó y no una decisión suya. Con el Tipo de Documento
/// cambiado entretanto, cambiar solo la nota conserva la vigencia guardada; si el tipo no calcula el vencimiento, basta con
/// que tampoco cambie la emisión.
/// </summary>
[AreaDelEncargo("Documentos")]
public record RenovarDocumentoCommand(
    Guid Id, DateOnly FechaEmision, DateOnly? FechaVencimientoManual, string? ArchivoUrl, string? Comentarios,
    Guid Version = default, bool NoCaduca = false, bool VencimientoRevisado = false,
    bool VencimientoSinTocar = false) : ICommand<Guid>
{
    /// <summary>
    /// El Id con el que nace el Documento nuevo al renovar con un archivo distinto; sin archivo distinto no nace ninguno
    /// y no se usa. No es contrato: ver <see cref="CrearDocumento.CrearDocumentoCommand.DocumentoIdReservado"/>.
    /// </summary>
    [JsonIgnore]
    public Guid? DocumentoIdReservado { get; internal init; }

    /// <summary>Quien abre la transacción publica el cambio de documentación después de su COMMIT.</summary>
    internal bool DifierePublicacion { get; init; }

    /// <summary>El reparto eligió el general antes de copiar el adjunto. Volvemos a comprobarlo al sustituir.</summary>
    internal bool AdjuntoSinDestinoConfirmado { get; init; }

    /// <summary>Registra el hecho del llamante en el mismo guardado, solo si nace un Documento.</summary>
    internal Action<Guid>? RegistrarAlta { get; init; }

    /// <summary>Ver <see cref="CrearDocumento.CrearDocumentoCommand.ErrorSiYaVencio"/>: aquí tampoco se sustituye al anterior.</summary>
    internal Error? ErrorSiYaVencio { get; init; }

    /// <summary>Condición del llamante que debe seguir vigente tras bloquear el original.</summary>
    internal Func<CancellationToken, Task<Error?>>? ComprobarSustitucion { get; init; }
}

public class RenovarDocumentoCommandValidator : AbstractValidator<RenovarDocumentoCommand>
{
    public RenovarDocumentoCommandValidator()
    {
        RuleFor(c => c.Id).NotEmpty();
        RuleFor(c => c.FechaEmision)
            .LessThanOrEqualTo(_ => DiaDeNegocio.Hoy())
            .WithMessage("La fecha de emisión no puede ser futura.");
        RuleFor(c => c.Comentarios).MaximumLength(Documento.LongitudMaximaComentarios);
        RuleFor(c => c)
            .Must(c => !(c.NoCaduca && c.FechaVencimientoManual is not null))
            .WithMessage("Un documento no puede tener fecha de vencimiento y a la vez no caducar: elige una de las dos.");
    }
}

public class RenovarDocumentoCommandHandler(
    IDocumentoRepository repositorio, ITiposDocumentoQueryContext dbContext,
    IAlcanceDatosService alcanceDatos, IProyectosQueryContext proyectosContext,
    ITrabajoAnalisisDocumentoRepository colaAnalisis, ICurrentUserService currentUserService,
    IAcreditacionDocumentoPlataformaRepository acreditacionRepositorio,
    IAltaAcreditacionesPlataformaService altaAcreditaciones,
    ISerializacionAltasAcreditacionEmpresa serializacionAltas,
    IPublisher publisher, IUnitOfWork unitOfWork,
    IVerificadorArchivoAlmacenado verificadorArchivo,
    INacimientoGestionAutomaticaService gestionAutomatica,
    IActorAuditoria actorAuditoria,
    IRelevoDeteccionTrabajadoresService relevoDeteccion,
    // Opcional solo mientras la PR #2104 cambia los tests que construyen este handler: el contenedor siempre lo resuelve
    // (InvalidadorAlcanceInerte por defecto, el AlcanceDatosService del circuito en la Web). Issue #2118.
    IInvalidadorAlcance? invalidadorAlcance = null)
    : IRequestHandler<RenovarDocumentoCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(RenovarDocumentoCommand request, CancellationToken cancellationToken)
    {
        var documento = await repositorio.ObtenerPorIdAsync(request.Id, cancellationToken);

        if (documento is null || !await alcanceDatos.DocumentoVisibleAsync(documento, proyectosContext, cancellationToken))
            return Result.Fallo<Guid>(Error.Crear("Documento.NoEncontrado", "No encontramos este documento."));

        // El historial es inmutable (D5/D8): lo que ya sustituyó otro documento no se renueva ni se corrige; se
        // renueva el vigente. Antes de la comprobación de versión: un documento sustituido ha cambiado de versión
        // (SustituirPor lo modificó) y el aviso de «otra persona lo editó» confundiría más que esta explicación.
        if (!DocumentoOperativo.Es(documento))
            return Result.Fallo<Guid>(DocumentoEnHistorial.NuevoError());

        if (ConcurrenciaOptimista.Verificar(documento, request.Version, "este documento") is { } conflicto)
            return Result.Fallo<Guid>(conflicto);

        // Sin rastrear: la vigencia se calcula con el plazo que tiene el tipo ahora, no con el que ya leyó este circuito.
        var tipoDocumento = await dbContext.TiposDocumento.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == documento.TipoDocumentoId, cancellationToken);

        if (tipoDocumento is null)
            return Result.Fallo<Guid>(Error.Crear("Documento.TipoDocumentoNoEncontrado", "No encontramos el tipo de documento asociado."));

        // Mismo cierre que CrearDocumentoCommand: un tipo archivado (catálogo revisado el 2026-10-17) ya no admite
        // documentos nuevos, y renovar con archivo crea uno; corregir fechas del mismo registro tampoco se reabre.
        // Lo nuevo se sube con el tipo sustituto.
        if (tipoDocumento.Archivado)
            return Result.Fallo<Guid>(Error.Crear(
                "Documento.TipoDocumentoArchivado",
                $"\"{tipoDocumento.Nombre}\" está archivado y ya no admite documentos nuevos: sube el documento con su tipo sustituto."));

        // Un archivo «nuevo» es uno distinto del que ya tiene el documento: el formulario de edición reenvía el existente
        // cuando solo se corrigen fechas, y sustituir por un registro que comparte el blob rompería «un blob, un propietario».
        var hayArchivoNuevo = !string.IsNullOrWhiteSpace(request.ArchivoUrl) && request.ArchivoUrl != documento.ArchivoUrl;

        // Al corregir el mismo archivo sin escribir otra fecha se mantiene la propia del documento, si no es la
        // calculada, salvo que quien corrige haya vaciado el campo a la vista; un archivo nuevo trae la suya.
        var propia = !hayArchivoNuevo && tipoDocumento.AplicaVencimientoAutomatico
            ? CalculadoraEstadoDocumento.FechaVencimientoPropia(
                documento.FechaEmision, documento.FechaVencimiento, tipoDocumento.VigenciaMeses)
            : null;
        var retiraLaPropia = request.VencimientoRevisado && request.FechaVencimientoManual is null && propia is not null;
        var fechaVencimiento = request.FechaVencimientoManual ?? (retiraLaPropia ? null : propia);

        // Solo una edición de comentarios conserva la vigencia histórica del tipo automático.
        // Guardar sin tocar la nota vuelve a calcularla, también si estaba sin confirmar.
        var soloComentarios = !hayArchivoNuevo && request.FechaEmision == documento.FechaEmision
            && request.Comentarios != documento.Comentarios
            && (request.VencimientoSinTocar || (!request.NoCaduca && !retiraLaPropia
                && (request.FechaVencimientoManual is null || request.FechaVencimientoManual == documento.FechaVencimiento)));
        // Si el tipo no calcula el vencimiento, el que no se ha tocado es el guardado, aunque el formulario se abriera
        // cuando el tipo todavía lo calculaba y no lo enseñara. Con otra emisión no: esa fecha salía de la anterior.
        var conservaLaGuardada = tipoDocumento.AplicaVencimientoAutomatico
            ? soloComentarios
            : request.VencimientoSinTocar && !hayArchivoNuevo && request.FechaEmision == documento.FechaEmision;
        var vigencia = conservaLaGuardada
            ? documento.Vigencia
            : CalculadoraEstadoDocumento.ResolverVigencia(
                tipoDocumento.AplicaVencimientoAutomatico, tipoDocumento.VigenciaMeses,
                request.FechaEmision, fechaVencimiento, request.NoCaduca);
        if (EdicionDocumento.VencimientoAnteriorALaEmision(vigencia, request.FechaEmision) is { } fechasIncoherentes)
            return Result.Fallo<Guid>(fechasIncoherentes);
        if (request.ErrorSiYaVencio is { } yaVencio && EdicionDocumento.YaVencio(vigencia))
            return Result.Fallo<Guid>(yaVencio);

        // OWASP ASVS 4.0.3 V12.1/V12.2: un archivo nuevo entra como Documento, así que se valida por la firma de su
        // contenido real (no basta el nombre) antes de sustituir al vigente. Si no hay archivo nuevo no hay nada que validar.
        if (hayArchivoNuevo && !await verificadorArchivo.EsDocumentoValidoAsync(request.ArchivoUrl!, cancellationToken))
            return Result.Fallo<Guid>(Error.Crear("Documento.ArchivoNoValido", ValidadorFirmaArchivo.MensajeDocumentoNoValido));

        return !hayArchivoNuevo
            ? await CorregirEnElMismoRegistroAsync(documento, request, vigencia, cancellationToken)
            : await RenovarConArchivoNuevoAsync(documento, tipoDocumento, request, vigencia, cancellationToken);
    }

    /// <summary>
    /// Renovar con archivo nuevo da de alta un Documento. Si es de Empresa, se acredita en los accesos de plataforma de
    /// los Centros de su Empresa (regla A-1): su alta se serializa con la de un acceso de plataforma, igual que en
    /// <see cref="CrearDocumento.CrearDocumentoCommandHandler"/>, para que ninguna de las dos se pierda el par por leer
    /// antes de que la otra confirme (ver <see cref="ISerializacionAltasAcreditacionEmpresa"/>).
    /// </summary>
    private async Task<Result<Guid>> RenovarConArchivoNuevoAsync(
        Documento anterior, TipoDocumento tipoDocumento, RenovarDocumentoCommand request,
        VigenciaDocumento vigencia, CancellationToken cancellationToken)
    {
        Documento? nuevo = null;
        // El adjunto sin confirmación también necesita transacción hasta el guardado.
        // Así conserva el candado del original mientras comprueba si ya existe un específico.
        if (anterior.Ambito != AmbitoAplicacion.Empresa && !request.AdjuntoSinDestinoConfirmado)
        {
            if (await ComprobarAsync(cancellationToken) is { } error)
                return Result.Fallo<Guid>(error);
            if (await ActualizarVigenciaAsync(cancellationToken) is { } yaVencido)
                return Result.Fallo<Guid>(yaVencido);
            nuevo = await SustituirPorUnoNuevoAsync(anterior, tipoDocumento, request, vigencia, cancellationToken);
        }
        else
        {
            // Con recuperación: si se pierde la respuesta del COMMIT, repetir encontraría el anterior ya sustituido y daría
            // por rechazada una renovación que se guardó.
            var guardado = await serializacionAltas.EjecutarConRecuperacionAsync(async ct =>
            {
                // Para el reintento de la serialización, que empieza con el contexto vacío: el anterior del primer
                // intento ya está desligado y marcado como sustituido en memoria, así que se vuelve a leer y se
                // comprueba otra vez que sigue siendo el vigente que vio quien renueva. En el primer intento la lectura
                // devuelve la misma instancia rastreada, sin refrescar: una renovación ajena confirmada mientras esta
                // esperaba el candado no se ve aquí, sino en el guardado, por la versión del anterior
                // (Concurrencia.Conflicto). La Asignación de Cartera también se vuelve a decidir: pudo revocarse mientras
                // se esperaba, y el alcance memoizado (en Blazor Server, el del circuito) es de antes; se descarta, igual
                // que en BloqueoRespuestaSugerida.ComprobarEnvioPorBuzonAsync (issue #2118).
                invalidadorAlcance?.Invalidar();
                var vigente = await repositorio.ObtenerPorIdAsync(anterior.Id, ct);
                if (vigente is null || !await alcanceDatos.DocumentoVisibleAsync(vigente, proyectosContext, ct))
                    return Result.Fallo(Error.Crear("Documento.NoEncontrado", "No encontramos este documento."));
                if (!DocumentoOperativo.Es(vigente))
                    return Result.Fallo(DocumentoEnHistorial.NuevoError());
                if (ConcurrenciaOptimista.Verificar(vigente, request.Version, "este documento") is { } conflicto)
                    return Result.Fallo(conflicto);

                if (await ComprobarAsync(ct) is { } error)
                    return Result.Fallo(error);
                if (await ActualizarVigenciaAsync(ct) is { } yaVencido)
                    return Result.Fallo(yaVencido);
                nuevo = await SustituirPorUnoNuevoAsync(vigente, tipoDocumento, request, vigencia, ct);
                return Result.Exito();
            }, cancellationToken);
            if (guardado.EsFallido)
                return Result.Fallo<Guid>(guardado.Error);
        }

        async Task<Error?> ComprobarAsync(CancellationToken ct)
        {
            if (request.AdjuntoSinDestinoConfirmado
                && await EdicionDocumento.ComprobarGeneralAsync(anterior, repositorio, ct) is { } ambiguo)
                return ambiguo;
            if (request.ComprobarSustitucion is null)
                return null;
            var actual = await repositorio.BloquearYObtenerIncluidoEliminadoSinRastrearAsync(anterior.Id, anterior.TenantId, ct);
            if (actual is null || actual.EstaEliminado || !DocumentoOperativo.Es(actual))
                return DocumentoEnHistorial.NuevoError();
            return ConcurrenciaOptimista.Verificar(actual, request.Version, "este documento")
                ?? await request.ComprobarSustitucion(ct);
        }

        // Un archivo nuevo trae su propia fecha: aquí no se conserva la del anterior.
        async Task<Error?> ActualizarVigenciaAsync(CancellationToken ct)
        {
            if (request.ErrorSiYaVencio is not { } yaVencio)
                return null;
            var actual = await EdicionDocumento.VigenciaAlGuardarAsync(
                dbContext, tipoDocumento.Id, request.FechaEmision, request.FechaVencimientoManual, request.NoCaduca, yaVencio, ct);
            if (actual.EsFallido)
                return actual.Error;
            vigencia = actual.Valor;
            return null;
        }

        // Renovar puede sacar de "Vencido" el último documento que bloqueaba el expediente de una visita pendiente. El
        // evento lleva el Id del documento que queda en uso.
        var id = nuevo!.Id;
        if (!request.DifierePublicacion)
            await publisher.Publish(new DocumentacionCambiadaEvent(id), cancellationToken);

        return Result.Exito(id);
    }

    /// <summary>
    /// Sin archivo nuevo se corrigen los comentarios y, si no hay aceptación Inbound, también las fechas.
    /// Las acreditaciones de plataforma se reinician solo si cambian la emisión o la vigencia. El Id no cambia.
    /// </summary>
    private async Task<Result<Guid>> CorregirEnElMismoRegistroAsync(
        Documento documento, RenovarDocumentoCommand request, VigenciaDocumento vigencia, CancellationToken cancellationToken)
    {
        // Se compara lo que queda en el Documento, no lo que se escribió en el formulario: así cubre también una vigencia que
        // cambia sin que nadie toque las fechas (se vuelve a calcular porque el Tipo de Documento cambió de plazo).
        var cambianLosDatos = request.FechaEmision != documento.FechaEmision || vigencia != documento.Vigencia;

        documento.CorregirVigencia(request.FechaEmision, vigencia);
        documento.ActualizarComentarios(request.Comentarios);

        // Invariante de Project-Hydra-Negocio/tecnico/docs/ux-audit/PLAN-EJECUCION-UX.md § Parte 2 (b): la versión
        // anterior de los datos ya no es la que hay que validar en ningún portal — corregirlos reinicia todas las
        // acreditaciones del documento a Pendiente de subir. El historial de rechazos no se toca (sigue siendo un hecho
        // pasado real). El reinicio renueva la versión de cada una aunque ya estuviera así: quien la vio antes de la
        // corrección recibe un conflicto en vez de escribir sobre ella, y si alguien la escribe entre esta lectura y el
        // guardado, el guardado falla con Concurrencia.Conflicto. Una nota interna no es un dato que valide ningún portal:
        // con la misma emisión y la misma vigencia, cada acreditación se queda como estaba (Chris, 2026-12-25).
        if (cambianLosDatos)
        {
            var acreditaciones = await acreditacionRepositorio.ObtenerPorDocumentoIdAsync(documento.Id, cancellationToken);
            foreach (var acreditacion in acreditaciones)
                acreditacion.ReiniciarPorRenovacionDocumento();
        }

        // El rechazo de la edición revierte también el reinicio de las acreditaciones.
        if (await EdicionDocumento.GuardarAsync(unitOfWork, cancellationToken) is { } error)
            return Result.Fallo<Guid>(error);

        if (!request.DifierePublicacion)
            await publisher.Publish(new DocumentacionCambiadaEvent(documento.Id), cancellationToken);

        return Result.Exito(documento.Id);
    }

    /// <summary>
    /// Con archivo nuevo: Documento nuevo + sustitución del anterior en el mismo <c>SaveChangesAsync</c>, o todo o
    /// nada. <b>No se borra nada</b>: el archivo del anterior queda en almacenamiento, referenciado por su fila, que es
    /// historial (decisión 7: sin borrado automático). Las acreditaciones del anterior quedan como historial —no se
    /// reinician—; las del nuevo nacen en Pendiente de subir por la regla única de
    /// <see cref="IAltaAcreditacionesPlataformaService"/>, la misma del alta. Devuelve el Documento nuevo, ya guardado.
    /// </summary>
    private async Task<Documento> SustituirPorUnoNuevoAsync(
        Documento anterior, TipoDocumento tipoDocumento, RenovarDocumentoCommand request,
        VigenciaDocumento vigencia, CancellationToken cancellationToken)
    {
        // D-12: la versión nueva es de quien la sube ahora, no de quien subió la anterior. Corregir fechas en el mismo
        // registro no crea versión y no cambia su autor.
        var autor = await AutorDeLaSubida.ResolverAsync(actorAuditoria);
        var nuevo = anterior.NuevoDelMismoTitular(
            request.FechaEmision, vigencia, request.ArchivoUrl, request.Comentarios, autor, request.DocumentoIdReservado);

        repositorio.Agregar(nuevo);
        anterior.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);

        await altaAcreditaciones.AgregarPendientesAsync(new AltasConAcreditacion { Documentos = [nuevo] }, cancellationToken);

        // Solo la renovación con archivo nuevo hace nacer la Gestión automática, con las acreditaciones que se acaban
        // de agregar, y cierra como Sustituida la que siguiera abierta del anterior (§ 4.1, regla 4). Todo en este
        // mismo guardado, protegido por la versión del anterior: dos renovaciones a la vez no pueden confirmarse
        // las dos. La corrección de fechas no llega aquí.
        await gestionAutomatica.AgregarAsync(nuevo, anterior, cancellationToken);

        // La mensualidad entra por aquí, no por Crear: el certificado de agosto reemplaza al de julio renovándolo.
        // Sin este reencolado, el archivo nuevo jamás se validaría. Mismo SaveChangesAsync que el resto del cambio —
        // se confirman juntos o ninguno, la garantía de CrearDocumentoCommand. VerificacionIa sigue sin
        // reencolarse al renovar, por su coste de LLM; la detección de personal sí (Chris, 2026-12-26).
        if (tipoDocumento.PerfilDocumentoOficial != PerfilDocumentoOficial.Ninguno)
        {
            var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
            colaAnalisis.Agregar(new TrabajoAnalisisDocumento(
                nuevo.Id, usuarioId, TipoAnalisisDocumento.VerificacionFirmaDigital));
        }

        await relevoDeteccion.AgregarAsync(anterior, nuevo, tipoDocumento, cancellationToken);

        request.RegistrarAlta?.Invoke(nuevo.Id);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return nuevo;
    }
}
