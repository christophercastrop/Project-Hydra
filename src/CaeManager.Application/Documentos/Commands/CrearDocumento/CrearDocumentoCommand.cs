using System.Text.Json.Serialization;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Documentos.Acreditacion;
using CaeManager.Application.Gestiones;
using CaeManager.Application.Documentos.Eventos;
using CaeManager.Application.Documentos.Verificacion;
using CaeManager.Application.Empresas;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.Trabajadores.Deteccion;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Vehiculos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Documentos.Commands.CrearDocumento;

/// <summary>
/// Exactamente uno de TrabajadorId/ClienteId/EmpresaId/VehiculoId/ProyectoId debe venir
/// informado — el propietario del Documento (ver <see cref="Documento.DeTrabajador"/>/
/// <see cref="Documento.DeCliente"/>/<see cref="Documento.DeEmpresa"/>/
/// <see cref="Documento.DeVehiculo"/>/<see cref="Documento.DeProyecto"/>), y debe coincidir con el
/// <see cref="AmbitoAplicacion"/> del TipoDocumento elegido.
/// FechaVencimientoManual es la fecha que consta en el documento. Si el
/// TipoDocumento no tiene vencimiento automático, vale tal cual; si lo tiene,
/// vale la que llegue antes, esa o la calculada con la vigencia en meses.
/// <paramref name="NoCaduca"/> es la confirmación expresa del Gestor CAE de
/// que el documento no caduca; sin ella y sin fecha, el documento nace
/// <see cref="VigenciaDocumento.SinConfirmar"/> (ver
/// <see cref="CalculadoraEstadoDocumento.ResolverVigencia"/>).
/// </summary>
[AreaDelEncargo("Documentos")]
public record CrearDocumentoCommand(
    Guid? TrabajadorId, Guid? ClienteId, Guid? EmpresaId, Guid? VehiculoId, Guid? ProyectoId, Guid TipoDocumentoId, DateOnly FechaEmision,
    DateOnly? FechaVencimientoManual, string? ArchivoUrl, string? Comentarios, bool NoCaduca = false)
    : ICommand<Guid>
{
    /// <summary>
    /// El Id con el que nace el Documento, para el reparto de adjuntos y para reconocer una subida ya confirmada
    /// cuando se pierde la respuesta del COMMIT. Solo se fija dentro de esta capa y ninguna serialización lo lee ni lo escribe.
    /// </summary>
    [JsonIgnore]
    public Guid? DocumentoIdReservado { get; internal init; }

    /// <summary>Quien abre la transacción publica el cambio de documentación después de su COMMIT.</summary>
    internal bool DifierePublicacion { get; init; }

    /// <summary>Solo lo fija la subida del requerimiento tras cotejar los niveles con el contrato autorizado.</summary>
    internal DestinatarioDocumento? DestinoInbound { get; init; }

    /// <summary>La persona confirma que el archivo es general. Nunca permite fijar un destino específico.</summary>
    public bool GeneralConfirmado { get; init; }

    /// <summary>Registra el hecho del llamante en el mismo guardado, solo si nace un Documento.</summary>
    internal Action<Guid>? RegistrarAlta { get; init; }

    /// <summary>
    /// Con él, no nace un Documento que ya habría vencido con el plazo que tiene el tipo al guardar: se responde este error.
    /// Sin él, el alta lo admite.
    /// </summary>
    internal Error? ErrorSiYaVencio { get; init; }
}

public class CrearDocumentoCommandValidator : AbstractValidator<CrearDocumentoCommand>
{
    public CrearDocumentoCommandValidator()
    {
        RuleFor(c => c)
            .Must(c => new[] { c.TrabajadorId, c.ClienteId, c.EmpresaId, c.VehiculoId, c.ProyectoId }.Count(id => id is not null) == 1)
            .WithMessage("Selecciona un trabajador, un Cliente, una empresa, un vehículo o un proyecto (exactamente uno).");

        RuleFor(c => c.TipoDocumentoId).NotEmpty().WithMessage("Selecciona un tipo de documento.");
        RuleFor(c => c.FechaEmision)
            .LessThanOrEqualTo(_ => DiaDeNegocio.Hoy())
            .WithMessage("La fecha de emisión no puede ser futura.");
        RuleFor(c => c.Comentarios).MaximumLength(Documento.LongitudMaximaComentarios);
        RuleFor(c => c)
            .Must(c => !(c.NoCaduca && c.FechaVencimientoManual is not null))
            .WithMessage("Un documento no puede tener fecha de vencimiento y a la vez no caducar: elige una de las dos.");
    }
}

public class CrearDocumentoCommandHandler(
    IDocumentoRepository repositorio,
    ITiposDocumentoQueryContext tiposDocumentoContext,
    ITrabajadoresQueryContext trabajadoresContext,
    IVehiculosQueryContext vehiculosContext,
    IProyectosQueryContext proyectosContext,
    IEmpresasQueryContext empresasContext,
    IUnitOfWork unitOfWork,
    ITrabajoAnalisisDocumentoRepository colaAnalisis,
    ICurrentUserService currentUserService,
    IAltaAcreditacionesPlataformaService altaAcreditaciones,
    IPublisher publisher,
    IAlcanceDatosService alcanceDatos,
    IVerificadorArchivoAlmacenado verificadorArchivo,
    ISerializacionAltasAcreditacionEmpresa serializacionAltas,
    INacimientoGestionAutomaticaService gestionAutomatica,
    IActorAuditoria actorAuditoria,
    ITransaccionDeComando transaccion,
    // Opcional solo mientras la PR #2104 cambia los tests que construyen este handler: el contenedor siempre lo resuelve
    // (InvalidadorAlcanceInerte por defecto, el AlcanceDatosService del circuito en la Web). Issue #2118.
    IInvalidadorAlcance? invalidadorAlcance = null)
    : IRequestHandler<CrearDocumentoCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(CrearDocumentoCommand request, CancellationToken cancellationToken)
    {
        var preparado = await PrepararAsync(request, cancellationToken);
        if (preparado.EsFallido)
            return Result.Fallo<Guid>(preparado.Error);
        var (documento, tipoDocumento) = preparado.Valor;
        var ambitoSolicitado = documento.Ambito;

        // Un Documento de Empresa se acredita en los accesos de plataforma de los Centros de su Empresa (regla A-1):
        // su alta se serializa con la de un acceso de plataforma para que ninguna de las dos se pierda el par por leer
        // antes de que la otra confirme (ver ISerializacionAltasAcreditacionEmpresa). Con recuperación: si se pierde la
        // respuesta del COMMIT, repetir chocaría con el mismo Id y daría por fallida un alta que se guardó.
        Result guardado;
        if (ambitoSolicitado == AmbitoAplicacion.Empresa)
        {
            guardado = await serializacionAltas.EjecutarConRecuperacionAsync(async ct =>
            {
                // Bajo el candado se vuelve a decidir la Asignación de Cartera: pudo revocarse mientras se esperaba, y el
                // alcance memoizado (en Blazor Server, el del circuito) es de antes; se descarta, igual que en
                // BloqueoRespuestaSugerida.ComprobarEnvioPorBuzonAsync (issue #2118).
                invalidadorAlcance?.Invalidar();
                if (!await alcanceDatos.DocumentoVisibleAsync(documento, proyectosContext, ct))
                    return Result.Fallo(PropietarioNoEncontrado(ambitoSolicitado));
                return await GuardarAsync(request, tipoDocumento, ambitoSolicitado, documento, ct);
            }, cancellationToken);
        }
        else if (ambitoSolicitado == AmbitoAplicacion.Trabajador)
        {
            // También puede completar una Visita. Recuperar la confirmación sin tomar el candado de Empresa.
            var primerIntento = true;
            guardado = await transaccion.EjecutarConRecuperacionAsync(async ct =>
            {
                if (primerIntento)
                {
                    // La propia revalidación puede fallar de forma transitoria y provocar una reversión.
                    primerIntento = false;
                    invalidadorAlcance?.Invalidar();
                    if (!await alcanceDatos.DocumentoVisibleAsync(documento, proyectosContext, ct))
                        return Result.Fallo(PropietarioNoEncontrado(ambitoSolicitado));
                }
                else
                {
                    // El adjunto dejó su destino pendiente en el contexto. Una reversión lo descarta y repetir
                    // solo el alta dejaría el Documento sin vincular. La subida Inbound tiene transacción exterior.
                    if (request.DocumentoIdReservado is not null)
                        throw new InvalidOperationException("No se puede repetir el alta sin los cambios de quien reservó el Documento.");

                    invalidadorAlcance?.Invalidar();
                    var actual = await PrepararAsync(request, ct);
                    if (actual.EsFallido)
                        return Result.Fallo(actual.Error);
                    (documento, tipoDocumento) = actual.Valor;
                }
                return await GuardarAsync(request, tipoDocumento, ambitoSolicitado, documento, ct);
            }, cancellationToken);
        }
        else
        {
            guardado = await GuardarAsync(request, tipoDocumento, ambitoSolicitado, documento, cancellationToken);
        }

        if (guardado.EsFallido)
            return Result.Fallo<Guid>(guardado.Error);

        // El alta confirmada puede completar el expediente de una Visita aunque se haya cancelado la petición.
        // Si hay una transacción exterior que difiere la publicación, le corresponde hacerlo tras su COMMIT.
        if (!request.DifierePublicacion)
            await publisher.Publish(new DocumentacionCambiadaEvent(documento.Id),
                ambitoSolicitado is AmbitoAplicacion.Trabajador or AmbitoAplicacion.Empresa ? CancellationToken.None : cancellationToken);

        return Result.Exito(documento.Id);
    }

    private async Task<Result<(Documento Documento, TipoDocumento Tipo)>> PrepararAsync(
        CrearDocumentoCommand request, CancellationToken cancellationToken)
    {
        // Sin rastrear: la vigencia se calcula con el plazo que tiene el tipo ahora, no con el que ya leyó este circuito.
        var tipoDocumento = await tiposDocumentoContext.TiposDocumento.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == request.TipoDocumentoId, cancellationToken);

        if (tipoDocumento is null)
            return Result.Fallo<(Documento, TipoDocumento)>(Error.Crear("Documento.TipoDocumentoNoEncontrado", "No encontramos este tipo de documento."));

        // Un tipo archivado (catálogo revisado el 2026-10-17) ya no admite altas: lo conservan los Documentos que
        // lo usaban, y lo nuevo se sube con su sustituto. El selector de alta ya no lo ofrece; esto cierra la API.
        if (tipoDocumento.Archivado)
            return Result.Fallo<(Documento, TipoDocumento)>(Error.Crear(
                "Documento.TipoDocumentoArchivado",
                $"\"{tipoDocumento.Nombre}\" está archivado y ya no admite documentos nuevos."));

        var ambitoSolicitado = request.TrabajadorId is not null ? AmbitoAplicacion.Trabajador
            : request.ClienteId is not null ? AmbitoAplicacion.Cliente
            : request.VehiculoId is not null ? AmbitoAplicacion.Vehiculo
            : request.ProyectoId is not null ? AmbitoAplicacion.Proyecto
            : AmbitoAplicacion.Empresa;

        if (tipoDocumento.AmbitoAplicacion != ambitoSolicitado)
            return Result.Fallo<(Documento, TipoDocumento)>(Error.Crear(
                "Documento.AmbitoIncorrecto",
                $"\"{tipoDocumento.Nombre}\" es un tipo de documento de {DescribirAmbito(tipoDocumento.AmbitoAplicacion)}, no de {DescribirAmbito(ambitoSolicitado)}."));

        // Verificación del propietario (P0-1 de Project-Hydra-Negocio/MATURITY_REVIEW.md):
        // sin esto, un Id de otro tenant se persistía sin error, sellado con
        // el tenant actual — hallazgo explícito del comité sobre este mismo
        // handler. El filtro global de EF ya deja "no encontrado" un Id ajeno.
        var propietarioEncontrado = ambitoSolicitado switch
        {
            AmbitoAplicacion.Trabajador => await trabajadoresContext.Trabajadores.AnyAsync(t => t.Id == request.TrabajadorId, cancellationToken),
            // Documento.ClienteId ya apunta a Empresas (F3): el propietario "Cliente" de un
            // Documento nuevo vive en Empresas, no en la tabla Clientes congelada.
            AmbitoAplicacion.Cliente => await empresasContext.Empresas.AnyAsync(e => e.Id == request.ClienteId, cancellationToken),
            AmbitoAplicacion.Vehiculo => await vehiculosContext.Vehiculos.AnyAsync(v => v.Id == request.VehiculoId, cancellationToken),
            AmbitoAplicacion.Proyecto => await proyectosContext.Proyectos.AnyAsync(p => p.Id == request.ProyectoId, cancellationToken),
            _ => await empresasContext.Empresas.AnyAsync(e => e.Id == request.EmpresaId, cancellationToken)
        };

        if (!propietarioEncontrado)
            return Result.Fallo<(Documento, TipoDocumento)>(PropietarioNoEncontrado(ambitoSolicitado));

        var vigencia = CalculadoraEstadoDocumento.ResolverVigencia(
            tipoDocumento.AplicaVencimientoAutomatico, tipoDocumento.VigenciaMeses,
            request.FechaEmision, request.FechaVencimientoManual, request.NoCaduca);
        if (EdicionDocumento.VencimientoAnteriorALaEmision(vigencia, request.FechaEmision) is { } fechasIncoherentes)
            return Result.Fallo<(Documento, TipoDocumento)>(fechasIncoherentes);
        if (request.ErrorSiYaVencio is { } yaVencio && EdicionDocumento.YaVencio(vigencia))
            return Result.Fallo<(Documento, TipoDocumento)>(yaVencio);

        // D-12: la versión nace con quien la sube (AutorDeLaSubida); sin persona detrás queda sin autor (D-12.1).
        var autor = await AutorDeLaSubida.ResolverAsync(actorAuditoria);
        var documento = ambitoSolicitado switch
        {
            AmbitoAplicacion.Trabajador => Documento.DeTrabajador(
                request.TrabajadorId!.Value, request.TipoDocumentoId, request.FechaEmision, vigencia,
                request.ArchivoUrl, request.Comentarios, request.DocumentoIdReservado, autor: autor, destinatario: request.DestinoInbound),
            AmbitoAplicacion.Cliente => Documento.DeCliente(
                request.ClienteId!.Value, request.TipoDocumentoId, request.FechaEmision, vigencia,
                request.ArchivoUrl, request.Comentarios, request.DocumentoIdReservado, autor: autor),
            AmbitoAplicacion.Vehiculo => Documento.DeVehiculo(
                request.VehiculoId!.Value, request.TipoDocumentoId, request.FechaEmision, vigencia,
                request.ArchivoUrl, request.Comentarios, request.DocumentoIdReservado, autor: autor),
            AmbitoAplicacion.Proyecto => Documento.DeProyecto(
                request.ProyectoId!.Value, request.TipoDocumentoId, request.FechaEmision, vigencia,
                request.ArchivoUrl, request.Comentarios, request.DocumentoIdReservado, autor: autor),
            _ => Documento.DeEmpresa(
                request.EmpresaId!.Value, request.TipoDocumentoId, request.FechaEmision, vigencia,
                request.ArchivoUrl, request.Comentarios, request.DocumentoIdReservado, autor: autor, destinatario: request.DestinoInbound)
        };

        // Alcance de cartera: existir en el Tenant no basta. Un Gestor CAE solo
        // crea Documentos de propietarios dentro de su Asignación de Cartera —
        // mismo criterio (DocumentoVisibleAsync, gestión en la rama Empresa)
        // que Renovar/Eliminar/MarcarAcreditacion* aplican al Documento ya
        // existente. Sin esto, conocer el Id de un Trabajador, Empresa o
        // Vehículo fuera de cartera bastaba para colgarle un Documento. Se
        // responde igual que "no existe" para no revelar qué hay fuera del
        // alcance. Lo heredan ConfirmarDocumentoPropuestoPorIa y
        // ActualizarDocumentoDesdeAdjunto, que delegan aquí la creación.
        if (!await alcanceDatos.DocumentoVisibleAsync(documento, proyectosContext, cancellationToken))
            return Result.Fallo<(Documento, TipoDocumento)>(PropietarioNoEncontrado(ambitoSolicitado));

        // OWASP ASVS 4.0.3 V12.1/V12.2: la clave de archivo ya está almacenada, pero quien la manda al comando puede no
        // haber validado su contenido (el formulario web lo hace en el cliente, otros llamadores no). Se comprueba aquí
        // la firma del contenido real, tras el alcance para no leer archivos a quien ni ve al propietario.
        // «Seguir sin archivo» admite null y la cadena vacía. Una clave de solo espacios o U+FEFF es inválida.
        if (!string.IsNullOrEmpty(request.ArchivoUrl)
            && (request.ArchivoUrl.All(c => char.IsWhiteSpace(c) || c == '\uFEFF')
                || !await verificadorArchivo.EsDocumentoValidoAsync(request.ArchivoUrl, cancellationToken)))
            return Result.Fallo<(Documento, TipoDocumento)>(Error.Crear("Documento.ArchivoNoValido", ValidadorFirmaArchivo.MensajeDocumentoNoValido));

        return Result.Exito((documento, tipoDocumento));
    }

    /// <summary>
    /// El Documento, sus acreditaciones y sus análisis en un solo guardado. Puede ejecutarse más de una vez dentro de la
    /// serialización (reintento de la transacción): todo lo que guarda se agrega aquí dentro.
    /// </summary>
    private async Task<Result> GuardarAsync(
        CrearDocumentoCommand request, TipoDocumento tipoDocumento, AmbitoAplicacion ambitoSolicitado, Documento documento,
        CancellationToken cancellationToken)
    {
        if (request.ErrorSiYaVencio is { } yaVencio)
        {
            var vigencia = await EdicionDocumento.VigenciaAlGuardarAsync(
                tiposDocumentoContext, tipoDocumento.Id, request.FechaEmision, request.FechaVencimientoManual,
                request.NoCaduca, yaVencio, cancellationToken);
            if (vigencia.EsFallido)
                return Result.Fallo(vigencia.Error);
            documento.CorregirVigencia(request.FechaEmision, vigencia.Valor);
        }

        if (!request.GeneralConfirmado
            && await EdicionDocumento.ComprobarGeneralAsync(documento, repositorio, cancellationToken) is { } ambiguo)
            return Result.Fallo(ambiguo);

        repositorio.Agregar(documento);

        // Acreditación por plataforma destino: al nacer el Documento, una
        // AcreditacionDocumentoPlataforma en Pendiente de subir por cada acceso de
        // plataforma de los Centros de su propietario que exigen su tipo. Regla
        // única de IAltaAcreditacionesPlataformaService, compartida con los demás
        // caminos de alta. Mismo SaveChangesAsync que el Documento: o se
        // confirman juntas o ninguna.
        await altaAcreditaciones.AgregarPendientesAsync(new AltasConAcreditacion { Documentos = [documento] }, cancellationToken);

        // Un alta con archivo hace nacer la Gestión automática con las acreditaciones que se acaban de agregar (§ 4.1
        // de la especificación «Gestión de varios pasos»), en el mismo guardado: o nacen juntos o no nace nada.
        await gestionAutomatica.AgregarAsync(documento, sustituido: null, cancellationToken);

        // Los dos análisis pesados se encolan en vez de ejecutarse aquí: son
        // llamadas a un modelo externo, con su latencia, y hacerlas dentro del
        // Command dejaba el circuito de Blazor bloqueado mientras el usuario
        // esperaba a que "terminara de subir" algo que en realidad ya estaba
        // guardado.
        //
        // El trabajo se agrega al mismo SaveChangesAsync que el Documento —
        // no en una llamada aparte después — para que los dos se confirmen
        // juntos o ninguno: antes, un fallo justo entre el guardado del
        // Documento y el encolado en memoria perdía el encargo sin que nadie
        // se enterase, y el propio proceso reiniciándose con encargos
        // pendientes ya los perdía siempre (cola en memoria). No cambia
        // ninguna garantía de negocio: el análisis en sí sigue siendo mejor
        // esfuerzo — un fallo se reintenta unas pocas veces y luego se marca
        // como definitivamente fallido, nunca invalida el Documento ya
        // guardado. Al terminar, el procesador avisa por la campana.
        var necesitaDeteccion = ambitoSolicitado == AmbitoAplicacion.Empresa
            && tipoDocumento.DeteccionTrabajadoresActiva && !string.IsNullOrWhiteSpace(request.ArchivoUrl);
        var necesitaVerificacion = ambitoSolicitado == AmbitoAplicacion.Trabajador
            && tipoDocumento.VerificacionIaActiva && !string.IsNullOrWhiteSpace(request.ArchivoUrl);
        // Sin restricción de ámbito adicional: el perfil solo está asignado en
        // tipos de Empresa/Cliente (ver TipoDocumento.PerfilDocumentoOficial).
        var necesitaValidacionOficial = tipoDocumento.PerfilDocumentoOficial != PerfilDocumentoOficial.Ninguno
            && !string.IsNullOrWhiteSpace(request.ArchivoUrl);

        if (necesitaDeteccion || necesitaVerificacion || necesitaValidacionOficial)
        {
            var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();

            if (necesitaDeteccion)
                colaAnalisis.Agregar(new TrabajoAnalisisDocumento(documento.Id, usuarioId, TipoAnalisisDocumento.DeteccionTrabajadores));

            // La versión se fija aquí, con el Documento aún sin guardar: en un
            // alta, ConcurrenciaOptimistaInterceptor no renueva Version (solo
            // en Modified), así que es la misma que quedará en la fila. Es la
            // referencia con la que VerificacionIaDocumentoService descarta
            // el resultado si el Documento cambió antes de poder escribirlo.
            if (necesitaVerificacion)
                colaAnalisis.Agregar(new TrabajoAnalisisDocumento(
                    documento.Id, usuarioId, TipoAnalisisDocumento.VerificacionIa, documento.Version));

            if (necesitaValidacionOficial)
                colaAnalisis.Agregar(new TrabajoAnalisisDocumento(documento.Id, usuarioId, TipoAnalisisDocumento.VerificacionFirmaDigital));
        }

        request.RegistrarAlta?.Invoke(documento.Id);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito();
    }

    private static Error PropietarioNoEncontrado(AmbitoAplicacion ambito) => Error.Crear(
        "Documento.PropietarioNoEncontrado",
        ambito switch
        {
            AmbitoAplicacion.Trabajador => "No encontramos este trabajador.",
            AmbitoAplicacion.Cliente => "No encontramos este Cliente.",
            AmbitoAplicacion.Vehiculo => "No encontramos este vehículo.",
            AmbitoAplicacion.Proyecto => "No encontramos este proyecto.",
            _ => "No encontramos esta empresa."
        });

    private static string DescribirAmbito(AmbitoAplicacion ambito) => ambito switch
    {
        AmbitoAplicacion.Trabajador => "Trabajador",
        AmbitoAplicacion.Cliente => "Cliente",
        AmbitoAplicacion.Vehiculo => "Vehículo",
        AmbitoAplicacion.Proyecto => "Proyecto",
        _ => "Empresa"
    };
}
