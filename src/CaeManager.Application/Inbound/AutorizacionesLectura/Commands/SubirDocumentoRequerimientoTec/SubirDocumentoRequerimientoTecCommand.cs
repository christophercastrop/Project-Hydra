using System.Data.Common;
using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.Commands.CrearDocumento;
using CaeManager.Application.Documentos.Commands.RenovarDocumento;
using CaeManager.Application.Documentos.Eventos;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.Senales;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Inbound.AutorizacionesLectura.Commands.SubirDocumentoRequerimientoTec;

/// <summary>
/// El Tenant TEC sube el documento que le pide un Tenant TCE para un requerimiento concreto (demo Inbound, P2). El
/// requerimiento no se guarda: es la clave (<paramref name="ContratoAccesoId"/>, <paramref name="TipoDocumentoId"/>, sujeto)
/// que calcula <see cref="ObtenerRequerimientosTecQuery"/>, y aquí se recibe explícita y se revalida en el servidor
/// (clave por tipo de documento, decisión del 2026-12-03). <paramref name="TipoDocumentoId"/> es el tipo del catálogo del
/// Tenant TCE (<see cref="RequerimientoTecDto.TipoDocumentoId"/>): un documento cubre todos los niveles que lo piden. El
/// documento es un Documento propio del Tenant TEC (su Tenant propietario), con un tipo de su catálogo que corresponde
/// por el nombre al del Tenant TCE (<see cref="NombreTipoDocumento"/>); la lectura del Tenant TCE se calcula al leer y, desde B-09a2, solo lo ve si el
/// Tenant TEC tiene consentimiento vigente, confirmó al Tenant TCE y, para un Trabajador, lo asignó al contrato y a su
/// Centro y el Tenant TCE confirmó esa asignación (<c>app_inbound_documentos_del_contrato</c>): subir el documento ya no
/// basta para que se lea. Con la asignación pendiente de confirmar, el Tenant TEC sí sube (D5), pero el Tenant TCE aún no lo
/// lee.
///
/// <para>
/// <b>Qué se revalida.</b> El tipo lo pide hoy algún nivel de la lectura inversa X-2 de ese contrato (que ya aplica D10:
/// contrato Activo y vinculado y línea Inbound vigente del Tenant TCE); el sujeto es uno de los que la propia Query asigna a
/// ese tipo en ese contrato (D8), así que las reglas de asignación, el Perfil y el «No aplica» no se copian aquí; y el destino
/// coincide con el más restrictivo de todos sus niveles. El tipo propio es el
/// tipo no archivado del catálogo con el ámbito del sujeto que <see cref="CriterioSubidaRequerimientoTec.ResolverTipoPropio"/>
/// elige por el nombre; si no hay exactamente uno, falla, sin buscar por parecido. Aquí se escribe, así que el criterio es más estrecho que el de la Query, que para leer el estado
/// cuenta también los tipos archivados y no mira el ámbito: un documento de un tipo archivado sigue cubriendo el
/// requerimiento, pero con ese tipo no se crea ni se sustituye ninguno. Un tipo de salud que la lectura del Tenant TCE no puede ver (todo el de categoría especial salvo el
/// de solo conclusión de aptitud) no se sube por aquí: no llegaría a la cola del Tenant TCE.
/// </para>
///
/// <para>
/// <b>Crear o renovar.</b> Se cuentan los originales vigentes del tipo que admite la Participación. Sin originales
/// se crea (<see cref="CrearDocumentoCommand"/>), con uno se renueva (<see cref="RenovarDocumentoCommand"/>,
/// siempre con la referencia que vio quien sube: sin ella ni <c>EsperabaAlta</c>, la subida se rechaza)
/// y con varios se rechaza la subida. Se mantienen los controles de acceso, firma del archivo, acreditaciones
/// y Gestión automática del alta normal. <paramref name="ArchivoUrl"/> debe ser la clave de un PDF ya almacenado
/// que no esté referenciado por ningún Documento visible en el Tenant propietario, ni siquiera el que se renueva.
/// </para>
///
/// <para>
/// <b>Asignación del Trabajador.</b> El cerrojo compartido de la pareja contrato y Trabajador impide asignar o retirar
/// hasta el COMMIT, incluso si aún no hay fila vigente. Después, FOR SHARE de las filas sin retirar impide confirmar o
/// rechazar durante la comprobación y la escritura (<see cref="IBloqueoAsignacionTrabajadorContrato"/>). La Empresa propia
/// no depende de ninguna asignación.
/// </para>
///
/// <para>
/// <b>Confirmación.</b> El alta y la renovación reservan un solo Id por subida. Si se perdió la respuesta del COMMIT,
/// se busca ese Documento antes de repetir la escritura. Su ausencia no descarta un COMMIT en curso: si algún intento
/// llegó a escribir, se conserva el PDF. La evaluación del expediente de Visita se publica después del COMMIT para que
/// la última subida en confirmar vea también las anteriores.
/// </para>
///
/// <para>
/// <b>Señal (B-12).</b> Solo si la creación o la renovación tienen éxito, y después del COMMIT, se emite la señal sin datos
/// <c>DocumentoSubido</c> con el id resultante (<see cref="ISenalizadorInbound"/>): llega a los Tenants TCE que pueden leer
/// ese Documento por X-1, que calcula la función, y nunca al Tenant TEC. El evento guardado con el Documento permite
/// recuperar el aviso aunque el proceso se interrumpa antes de emitirlo.
/// </para>
///
/// <para>
/// Lado del Tenant TEC (DN-2). Puede subir el Documento el Administrador del propio Tenant TEC o el Administrador
/// del Operador CAE externo que lo opera en Outbound. Por eso no lleva <see cref="IComandoInbound"/>
/// (con el marcador, la guarda de servicio lo negaba con papel Outbound; decisión del 2026-11-17, opción b) y lo
/// autoriza <see cref="CapacidadInbound.ParticipanteTec"/>, que niega el papel Inbound. Nada del resultado identifica a un
/// Gestor CAE del Tenant TCE (P-4).
/// </para>
/// </summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record SubirDocumentoRequerimientoTecCommand(
    Guid ContratoAccesoId,
    Guid TipoDocumentoId,
    SujetoRequerimientoTec Sujeto,
    Guid SujetoId,
    DateOnly FechaEmision,
    DateOnly? FechaVencimiento,
    string ArchivoUrl,
    string? Comentarios) : ICommand<Guid>
{
    /// <summary>Al corregir o renovar un PDF concreto, nunca convertir la sustitución en un alta ni renovar otro original.</summary>
    public OriginalParaCorreccionTec? Corregir { get; init; }
    /// <summary>
    /// Quien sube no veía ningún original que sustituir. Solo restringe: si al guardar hay uno vigente, la subida se rechaza.
    /// Sustituye a la observación del circuito, que puede ser anterior a la fila desde la que se abrió el formulario.
    /// </summary>
    public bool EsperabaAlta { get; init; }
    /// <summary>Solo restringe. Un cambio de destinatario obliga a volver a abrir la fila.</summary>
    public DestinatarioDocumento? DestinoVisto { get; init; }
    /// <summary>
    /// El nombre del tipo equivalente cuyo documento se actualiza. Nulo si se sube el tipo pedido, que nunca sustituye a un
    /// equivalente. Solo restringe: si ese tipo ya no es el que cubre el requerimiento, la subida se rechaza.
    /// </summary>
    public string? TipoEquivalenteNombre { get; init; }
}

public class SubirDocumentoRequerimientoTecCommandValidator : AbstractValidator<SubirDocumentoRequerimientoTecCommand>
{
    public SubirDocumentoRequerimientoTecCommandValidator()
    {
        RuleFor(c => c.ContratoAccesoId).NotEmpty();
        RuleFor(c => c.TipoDocumentoId).NotEmpty();
        RuleFor(c => c.SujetoId).NotEmpty();
        RuleFor(c => c.Sujeto).IsInEnum();
        When(c => c.Corregir is not null, () =>
        {
            RuleFor(c => c.Corregir!.DocumentoId).NotEmpty();
            RuleFor(c => c.Corregir!.Version).NotEmpty();
        });
        RuleFor(c => c.ArchivoUrl).NotEmpty().WithMessage("Elige el archivo del documento.");
        RuleFor(c => c.FechaEmision)
            .LessThanOrEqualTo(_ => DiaDeNegocio.Hoy())
            .WithMessage("La fecha de emisión no puede ser futura.");
        RuleFor(c => c.Comentarios).MaximumLength(Documento.LongitudMaximaComentarios);
        RuleFor(c => c.TipoEquivalenteNombre).NotEmpty().When(c => c.TipoEquivalenteNombre is not null);
    }
}

public static class SubirDocumentoRequerimientoTecErrores
{
    public static readonly Error OriginalCambiado = Error.Crear(
        "RequerimientoTec.OriginalCambiado",
        "El documento que ibas a corregir ha cambiado o ya no está vigente. Actualiza la lista antes de continuar.");

    public static readonly Error EmisionDaDocumentoVencido = Error.Crear(
        "RequerimientoTec.EmisionDaDocumentoVencido",
        "Con esta fecha de emisión el documento ya estaría vencido. Sube uno que siga vigente.");

    public static readonly Error VencimientoYaPasado = Error.Crear(
        "RequerimientoTec.VencimientoYaPasado",
        "La fecha de vencimiento es anterior a hoy: el documento ya está caducado.");

    public static readonly Error ArchivoYaUtilizado = Error.Crear(
        "RequerimientoTec.ArchivoYaUtilizado",
        "Este archivo ya está en uso. Vuelve a subir el PDF.");

    public static readonly Error RequisitoNoEncontrado = Error.Crear(
        "RequerimientoTec.RequisitoNoEncontrado",
        "Este requisito ya no se pide: el contrato de acceso o su Centro no están activos, o el requisito ha cambiado. Vuelve a cargar la lista.");

    public static readonly Error RequisitoEspecifico = Error.Crear(
        "RequerimientoTec.RequisitoEspecifico",
        "El destinatario del documento ha cambiado o no se puede comprobar. Vuelve a cargar la lista.");

    public static readonly Error SujetoNoAsignado = Error.Crear(
        "RequerimientoTec.SujetoNoAsignado",
        "Este requisito no se pide a ese Trabajador o Empresa en este contrato de acceso.");

    public static readonly Error TipoDeSaludNoLegible = Error.Crear(
        "RequerimientoTec.TipoDeSaludNoLegible",
        "Este tipo de documento tiene datos de salud que la Empresa que pide el documento no puede ver: no se sube desde aquí.");

    /// <summary>El certificado de aptitud solo se reconoce por su nombre exacto: el del catálogo del Tenant TCE no lo es.</summary>
    public static Error NombrePedidoNoValido(string nombre) => Error.Crear(
        "RequerimientoTec.NombrePedidoNoValido",
        $"El Cliente pide \"{nombre}\". Avísale para que pida el tipo \"{TipoDocumento.NombreCertificadoAptitud}\", escrito exactamente así; si su catálogo no lo tiene, que escriba a Soporte TALVEG. No se puede subir hasta entonces.");

    /// <summary>
    /// Sin un único tipo propio utilizable. Solo se aconseja crearlo a mano si serviría para subir
    /// (<see cref="CriterioSubidaRequerimientoTec.SirveCreadoAMano"/>).
    /// </summary>
    public static Error TipoSinCorrespondencia(string nombre, int encontrados, bool existeNoUtilizable = false, bool sirveCreadoAMano = false) => Error.Crear(
        "RequerimientoTec.TipoSinCorrespondencia",
        encontrados switch
        {
            0 when existeNoUtilizable =>
                $"Tu catálogo tiene un tipo de documento llamado \"{nombre}\", pero está archivado, escrito de otra forma o no es para este sujeto: no se puede subir desde aquí. Pide a Soporte TALVEG que lo revise.",
            0 when sirveCreadoAMano =>
                $"Falta el tipo de documento \"{nombre}\" en tu catálogo. Un Administrador puede crearlo en Tipos de documento, con ese mismo nombre y para Trabajador.",
            0 =>
                $"Falta el tipo de documento \"{nombre}\" en tu catálogo y crearlo a mano no serviría para subirlo. Pregunta al Cliente cómo entregarlo.",
            _ => $"Tu catálogo tiene {encontrados} tipos de documento activos llamados \"{nombre}\" para este sujeto: pide a Soporte TALVEG que deje solo uno.",
        });
}

/// <summary>El PDF puede pertenecer a un Documento incluso si el reintento ha fallado. Nunca se debe borrar.</summary>
public sealed class ConfirmacionSubidaTecInciertaException(Exception? causa = null) : InvalidOperationException(MensajeUsuario, causa)
{
    public const string MensajeUsuario =
        "No se ha podido confirmar si el documento se ha guardado. Vuelve a cargar la lista y compruébalo antes de repetir la subida.";
}

public class SubirDocumentoRequerimientoTecCommandHandler(
    IAutorizacionInbound autorizacionInbound,
    ICurrentUserService currentUserService,
    ILectorRequerimientosTec lector,
    ITiposDocumentoQueryContext tiposDocumentoContext,
    IDocumentosQueryContext documentosContext,
    IBloqueoAsignacionTrabajadorContrato bloqueoAsignacion,
    IMediator mediator,
    IBandejaSalidaEventos eventos,
    ISenalizadorInbound senalizador,
    ILogger<SubirDocumentoRequerimientoTecCommandHandler> logger,
    ReferenciasCorreccionTec? referencias = null)
    : IRequestHandler<SubirDocumentoRequerimientoTecCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(SubirDocumentoRequerimientoTecCommand request, CancellationToken cancellationToken)
    {
        if (await ErrorDePermisoAsync(cancellationToken) is { } denegada)
            return Result.Fallo<Guid>(denegada);

        var clave = ReferenciasCorreccionTec.ClaveDe(
            IdRequerimientoTec.De(request.ContratoAccesoId, request.TipoDocumentoId, request.Sujeto, request.SujetoId), request.TipoEquivalenteNombre);
        var alEmpezar = referencias?.Buscar(clave);
        var observada = request is { Corregir: null, EsperabaAlta: false } ? alEmpezar : null;
        if (observada is { } vista)
        {
            if (vista.Recargar || vista.Usuario is null || vista.Usuario != await currentUserService.ObtenerUsuarioActualIdAsync())
                return Result.Fallo<Guid>(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
            request = request with { Corregir = vista.Original, EsperabaAlta = !vista.Ambigua && vista.Original is null };
        }

        var reservado = IdentificadorEntidad.Nuevo();
        Result<Guid>? escrito = null;
        Task<bool> ConfirmadoAsync() => documentosContext.ExisteDocumentoReservadoAsync(reservado, CancellationToken.None);

        async Task<Result> ComprobarYEscribirAsync(CancellationToken ct)
        {
            // Una retirada entre intentos no deshace un COMMIT anterior. Solo se revalida si hace falta escribir.
            if (escrito is not null && await ConfirmadoAsync())
                return escrito;

            if (observada is { Ambigua: true })
                return Result.Fallo<Guid>(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
            var intento = await ComprobarYEscribirSinBloqueoAsync(request, reservado, ct);
            // Una revalidación fallida nunca descarta que un intento anterior haya llegado al COMMIT.
            if (intento.EsExitoso)
                escrito = intento;
            return intento;
        }

        async Task<bool> ConfirmadoAlTerminarAsync()
        {
            try
            {
                return await ConfirmadoAsync();
            }
            catch (Exception ex)
            {
                throw new ConfirmacionSubidaTecInciertaException(ex);
            }
        }

        Result resultado;
        try
        {
            resultado = request.Sujeto == SujetoRequerimientoTec.Trabajador
                ? await bloqueoAsignacion.EjecutarConAsignacionBloqueadaAsync(
                    request.ContratoAccesoId, request.SujetoId, ComprobarYEscribirAsync, cancellationToken)
                : await bloqueoAsignacion.EjecutarConLecturaReservadaAsync(ComprobarYEscribirAsync, cancellationToken);
        }
        catch (Exception ex)
        {
            // Una validación del reintento tampoco prueba que el primer intento se deshiciera.
            if (!await ConfirmadoAlTerminarAsync())
            {
                if (escrito is null && ex is ValidationException)
                    throw;
                throw new ConfirmacionSubidaTecInciertaException(ex);
            }
            resultado = escrito = Result.Exito(reservado);
        }
        if (resultado.EsFallido)
        {
            if (!await ConfirmadoAlTerminarAsync())
            {
                if (escrito is not null)
                    throw new ConfirmacionSubidaTecInciertaException();
                // También con referencia explícita: si no, la observación sobreviviría a la relectura y haría fallar otra subida.
                if (alEmpezar is not null && resultado.Error == SubirDocumentoRequerimientoTecErrores.OriginalCambiado)
                    referencias!.ExigirRecarga(clave, alEmpezar);
                return Result.Fallo<Guid>(resultado.Error);
            }
            escrito = Result.Exito(reservado);
        }
        var subido = escrito ?? throw new InvalidOperationException("El bloqueo de la asignación confirmó sin ejecutar la subida.");
        referencias?.Confirmar(clave, request.Corregir, alEmpezar);

        // Ambas notificaciones corresponden al Documento confirmado, aunque ya se haya cancelado la petición.
        try
        {
            // shortcut: una caída tras el COMMIT puede perder el evento, usar una bandeja transaccional si se exige entrega duradera.
            await mediator.Publish(new DocumentacionCambiadaEvent(subido.Valor), CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Un fallo de publicación no puede convertir un COMMIT en un rechazo ni impedir B-12.
            logger.LogWarning("No se pudo publicar el cambio de documentación del Documento {DocumentoId}. {Diagnostico}",
                subido.Valor, DiagnosticoExcepcion.Describir(ex));
        }
        await SenalarAsync(subido.Valor);
        return subido;
    }

    /// <summary>
    /// Por qué no puede subir quien actúa, o nulo si puede. Se vuelve a preguntar cuando una lectura interna no trae el
    /// requerimiento: sin permiso llega vacía, y eso no es que el requisito haya cambiado.
    /// </summary>
    private async Task<Error?> ErrorDePermisoAsync(CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken))
            return AutorizacionInboundErrores.SinCapacidad;

        return await AutorizacionLecturaAutoridad.EsAdministradorAsync(currentUserService)
            ? null : AutorizacionLecturaAutoridad.SoloAdministrador;
    }

    /// <summary>
    /// Los requerimientos tal como los ve quien sube. Con un encargo de administración que ha dejado de ser pleno, la consulta
    /// se interrumpe: es una denegación, no un fallo que deje en duda si el documento se ha guardado.
    /// </summary>
    private async Task<(IReadOnlyList<RequerimientoTecDto> Filas, Error? Excluida)> LeerRequerimientosAsync(CancellationToken cancellationToken)
    {
        try
        {
            return (await mediator.Send(new ObtenerRequerimientosTecQuery(), cancellationToken), null);
        }
        catch (ActoExcluidoDelEncargoException)
        {
            return ([], ErroresEncargoAdministracion.ActoExcluido);
        }
    }

    /// <summary>
    /// Todo lo que decide la subida, y la escritura. Corre dentro de <see cref="IBloqueoAsignacionTrabajadorContrato"/>.
    /// Con un Trabajador, cada lectura es posterior a la espera del bloqueo, ve la retirada o el
    /// rechazo confirmados mientras tanto, y puede repetirse si la estrategia de ejecución reintenta. Los requerimientos salen de
    /// una sola instantánea REPEATABLE READ en otra conexión; el resto se lee en READ COMMITTED en la transacción de la subida.
    /// </summary>
    private async Task<Result<Guid>> ComprobarYEscribirSinBloqueoAsync(
        SubirDocumentoRequerimientoTecCommand request, Guid reservado, CancellationToken cancellationToken)
    {
        // X-2 (D10): algún nivel de este contrato de acceso pide hoy ese tipo al Tenant TEC del contexto firmado. Un tipo que
        // solo pide otro contrato no sale aquí. Con el Centro de baja, el requisito solo se lee para consultar lo entregado.
        async Task<bool> SiguePedidoAsync() =>
            (await lector.RequisitosAsync(cancellationToken)).Any(r => r.ContratoAccesoId == request.ContratoAccesoId
                && r.TipoDocumentoId == request.TipoDocumentoId && !r.CentroEliminado);

        if (!await SiguePedidoAsync())
            return Result.Fallo<Guid>(await ErrorDePermisoAsync(cancellationToken) ?? SubirDocumentoRequerimientoTecErrores.RequisitoNoEncontrado);

        // D8: la clave tiene que ser una de las filas que calcula la Query tras aplicar la asignación, el Perfil
        // y el «No aplica» de cada nivel, sin discriminar por contratación (B15b-8). Al sustituir un original observado
        // se coteja también el estado que motivó la corrección o la renovación.
        var (filas, excluida) = await LeerRequerimientosAsync(cancellationToken);
        var fila = filas.FirstOrDefault(f => f.ContratoAccesoId == request.ContratoAccesoId
                                                      && f.TipoDocumentoId == request.TipoDocumentoId
                                                      && f.Sujeto == request.Sujeto && f.SujetoId == request.SujetoId);
        if (fila is null)
            return Result.Fallo<Guid>(excluida ?? await ErrorDePermisoAsync(cancellationToken) ?? SubirDocumentoRequerimientoTecErrores.SujetoNoAsignado);
        if (fila.CentroEliminado)
            return Result.Fallo<Guid>(await ErrorDePermisoAsync(cancellationToken) ?? SubirDocumentoRequerimientoTecErrores.RequisitoNoEncontrado);

        // El equivalente que se iba a actualizar ya no cubre la fila: el PDF no se guarda con un tipo que nadie eligió.
        if (fila.ParaSubir(request.TipoEquivalenteNombre) is not { } requerimiento)
            return Result.Fallo<Guid>(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);

        // X-2 aporta el contrato y el Centro de Trabajo en la misma instantánea que los niveles.
        // Nunca se deduce un destinatario para originales anteriores ni se acepta uno del formulario.
        static bool Resolver(RequerimientoTecDto fila, out DestinatarioDocumento? destino)
        {
            if (!CriterioSubidaRequerimientoTec.ResolverDestinatario(fila.Niveles.Select(n => n.AmbitoDocumento),
                    fila.TenantDeDestino, fila.CentroDelContratoId, out destino))
                return false;
            if (fila.OriginalParaCotejo is not null && fila.DestinoPropuesto is { } anterior)
            {
                if (anterior.TenantTceId != fila.TenantDeDestino
                    || anterior.CentroId is { } centro && centro != fila.CentroDelContratoId
                    || destino?.CentroId is not null && anterior.CentroId is null)
                    return false;
                destino = anterior;
            }
            return true;
        }
        if (!Resolver(requerimiento, out var destino)
            || destino != request.DestinoVisto)
            return Result.Fallo<Guid>(SubirDocumentoRequerimientoTecErrores.RequisitoEspecifico);

        // D7: se revalida el catálogo propio con el mismo criterio que proyecta la lectura.
        var nombreTipo = request.TipoEquivalenteNombre ?? requerimiento.TipoDocumentoNombre;
        var candidatos = (await tiposDocumentoContext.TiposDocumento
            .Select(TipoPropioParaRequerimientoTec.Proyeccion)
            .ToListAsync(cancellationToken))
            .Where(t => NombreTipoDocumento.Corresponden(t.Nombre, nombreTipo)).ToList();
        var tipo = CriterioSubidaRequerimientoTec.ResolverTipoPropio(candidatos, nombreTipo, request.Sujeto);
        if (!tipo.EsExitoso)
            return tipo;

        // La fila tampoco admite la subida si el original que habría que sustituir es de un tipo archivado.
        if (requerimiento.ProblemaTipoPropio == ProblemaTipoPropioTec.NoUtilizable)
            return Result.Fallo<Guid>(SubirDocumentoRequerimientoTecErrores.TipoSinCorrespondencia(nombreTipo, 0, existeNoUtilizable: true));

        // Otra subida del mismo original pudo confirmarse después de la instantánea: se espera y se lee lo que dejó. Se bloquean
        // todos los tipos que cuentan, siempre en el mismo orden: otro requerimiento puede resolver uno distinto de ellos.
        var tiposDelOriginal = candidatos.Where(t => t.EsLegiblePara(nombreTipo)).Select(t => t.Id).Order().ToList();
        foreach (var tipoDelOriginal in tiposDelOriginal)
            await bloqueoAsignacion.SerializarOriginalAsync(request.SujetoId, tipoDelOriginal, cancellationToken);
        var vigentes = await OriginalesParaSubidaAsync(tiposDelOriginal, request, requerimiento, destino, cancellationToken);
        if (vigentes.Count > 1 || requerimiento.DocumentosVigentes > 1)
            return Result.Fallo<Guid>(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
        (Guid Id, Guid Version, Guid TipoId)? vigente = vigentes.Count == 1 ? vigentes[0] : null;
        if (request.EsperabaAlta && (vigente is not null || requerimiento.DocumentosVigentes > 0))
            return Result.Fallo<Guid>(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
        // La referencia solo puede venir de quien sube: la fila de su pantalla o la observación de su circuito. Lo leído
        // aquí sirve para cotejarla, nunca para suplirla. Sin referencia, hay que haber visto que no había original.
        var referencia = request.Corregir;
        if (referencia is null && !request.EsperabaAlta || requerimiento.OriginalParaCotejo != referencia)
            return Result.Fallo<Guid>(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
        if (referencia is { } visto &&
            (visto.DocumentoId == Guid.Empty || visto.Version == Guid.Empty || vigente is not { } actual ||
             actual.Id != visto.DocumentoId || actual.Version != visto.Version))
            return Result.Fallo<Guid>(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);

        // Una fecha escrita ya pasada tiene su propio motivo: no es la emisión lo que hay que corregir.
        if (request.FechaVencimiento < DiaDeNegocio.Hoy())
            return Result.Fallo<Guid>(SubirDocumentoRequerimientoTecErrores.VencimientoYaPasado);

        // Con vencimiento automático, una emisión antigua daría un documento ya vencido, que el requerimiento no muestra como
        // entregado: se rechaza en la primera subida y al sustituir. La tolerancia del Tenant TCE no cuenta al subir.
        // El alta y la renovación lo repiten con el plazo que tenga el tipo al guardar (ErrorSiYaVencio); Outbound no lo pide.
        // El original que se sustituye conserva su tipo, que puede ser otro de los que corresponden.
        var tipoDelDocumento = vigente?.TipoId ?? tipo.Valor;
        var regla = await tiposDocumentoContext.TiposDocumento
            .Where(t => t.Id == tipoDelDocumento)
            .Select(t => new { t.AplicaVencimientoAutomatico, t.VigenciaMeses })
            .SingleAsync(cancellationToken);
        if (regla.AplicaVencimientoAutomatico
            && CalculadoraEstadoDocumento.CalcularFechaVencimiento(request.FechaEmision, regla.VigenciaMeses) < DiaDeNegocio.Hoy())
            return Result.Fallo<Guid>(SubirDocumentoRequerimientoTecErrores.EmisionDaDocumentoVencido);

        // También cuentan el historial y los demás sujetos. Con la propia clave vigente, RenovarDocumento
        // corregiría fechas en vez de crear una versión. Si la clave es la del Documento que confirmó un intento
        // anterior sin respuesta, Handle reconoce su Id reservado al terminar y devuelve el éxito.
        if (await documentosContext.Documentos.AnyAsync(d => d.ArchivoUrl == request.ArchivoUrl, cancellationToken))
            return Result.Fallo<Guid>(SubirDocumentoRequerimientoTecErrores.ArchivoYaUtilizado);

        // El comando interior puede rechazar la escritura o repetirla con el contexto limpio. Registrar en cada
        // intento justo antes de guardar evita dejar un evento huérfano o perderlo al reintentar.
        void Registrar(Guid id) => eventos.Registrar(new DocumentoSubidoPorTec(id));

        async Task<Error?> ComprobarSustitucionAsync(CancellationToken ct)
        {
            var (actuales, sinEncargo) = await LeerRequerimientosAsync(ct);
            var actual = actuales.SingleOrDefault(f => f.Id == requerimiento.Id)?.ParaSubir(request.TipoEquivalenteNombre);
            if (actual is { CentroEliminado: true })
                return await ErrorDePermisoAsync(ct) ?? SubirDocumentoRequerimientoTecErrores.RequisitoNoEncontrado;
            if (actual is null && (sinEncargo ?? await ErrorDePermisoAsync(ct)) is { } denegada)
                return denegada;
            return referencia is not null && actual is not null && Resolver(actual, out var vigenteAhora)
                && vigenteAhora == destino && actual.OriginalParaCotejo == referencia
                ? null : SubirDocumentoRequerimientoTecErrores.OriginalCambiado;
        }

        // La sustitución vuelve a consultar con el original bloqueado. En el alta también
        // pudo darse de baja el Centro mientras esperábamos el candado del original.
        if (vigente is null && !await SiguePedidoAsync())
            return Result.Fallo<Guid>(await ErrorDePermisoAsync(cancellationToken) ?? SubirDocumentoRequerimientoTecErrores.RequisitoNoEncontrado);

        if (vigente is null)
        {
            var (releidas, impedimento) = await LeerRequerimientosAsync(cancellationToken);
            var releida = releidas.SingleOrDefault(f => f.Id == requerimiento.Id)?.ParaSubir(request.TipoEquivalenteNombre);
            if (releida is null || releida.CentroEliminado || !Resolver(releida, out var destinoReleido)
                || destinoReleido != destino || releida.OriginalParaCotejo is not null || releida.DocumentosVigentes != 0)
                return Result.Fallo<Guid>(impedimento ?? SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
        }

        return vigente is { } anterior
            ? await mediator.Send(
                Renovacion(anterior.Id, anterior.Version, request) with
                {
                    DocumentoIdReservado = reservado,
                    DifierePublicacion = true,
                    RegistrarAlta = Registrar,
                    ErrorSiYaVencio = SubirDocumentoRequerimientoTecErrores.EmisionDaDocumentoVencido,
                    ComprobarSustitucion = ComprobarSustitucionAsync
                }, cancellationToken)
            : await mediator.Send(
                Alta(tipo.Valor, request) with
                {
                    DestinoInbound = destino,
                    GeneralConfirmado = destino is null,
                    DocumentoIdReservado = reservado,
                    DifierePublicacion = true,
                    RegistrarAlta = Registrar,
                    ErrorSiYaVencio = SubirDocumentoRequerimientoTecErrores.EmisionDaDocumentoVencido
                }, cancellationToken);
    }

    /// <summary>
    /// B-12: con el Documento ya creado o renovado, avisa a los Tenants TCE que lo leen por X-1 (la función decide cuáles). La
    /// señal pendiente es idempotente (el mismo id de Documento no deja otra señal mientras la anterior siga sin procesar).
    /// Ante un fallo transitorio (<see cref="EsTransitorio"/>) se reintenta una sola vez, de inmediato y solo el aviso, sin
    /// repetir la subida. Los demás fallos quedan para el despachador. Al agotar la vía inmediata se registra el diagnóstico sin datos
    /// personales junto al id del Documento. Ambos intentos prescinden del token de la petición porque la subida ya está
    /// confirmada aunque el usuario cierre la pestaña (mismo criterio que <c>DescartarHuerfanoAsync</c>). El tope son dos
    /// intentos sin espera entre ellos; cada uno tiene el <c>CommandTimeout</c> de 30 s y, si la estrategia de reintentos de EF
    /// actúa por debajo, sus propios reintentos, así que el peor caso para el usuario es el doble de lo que tarda un intento.
    /// </summary>
    private async Task SenalarAsync(Guid documentoId)
    {
        const int maximoIntentos = 2;
        for (var intento = 1; intento <= maximoIntentos; intento++)
        {
            try
            {
                await senalizador.SenalarDocumentoSubidoAsync(documentoId, CancellationToken.None);
                return;
            }
            catch (Exception ex)
            {
                if (intento < maximoIntentos && EsTransitorio(ex))
                    continue;

                // El despachador intenta recuperar la señal desde el evento confirmado con el Documento.
                // Al quinto fallo del despachador el evento queda en Fallido. Durante el relevo, las subidas
                // que atiende la versión anterior no registran evento y solo tienen la vía inmediata.
                logger.LogWarning(
                    "No se pudo emitir la señal Inbound del Documento {DocumentoId}; la subida queda hecha. {Diagnostico}",
                    documentoId, DiagnosticoExcepcion.Describir(ex));
                return;
            }
        }
    }

    /// <summary>
    /// Transitorio es que alguna causa de la cadena sea <see cref="TimeoutException"/> o <see cref="DbException.IsTransient"/>.
    /// Se miran las causas y no solo la excepción: la estrategia de reintentos de EF, al agotarse, envuelve el fallo en una
    /// <see cref="InvalidOperationException"/> (RetryLimitExceededException) con el fallo real como causa.
    /// </summary>
    private static bool EsTransitorio(Exception ex) =>
        DiagnosticoExcepcion.EnumerarCausas(ex).Any(causa => causa is TimeoutException or DbException { IsTransient: true });

    /// <summary>
    /// Con dos originales vigentes ya se sabe que la renovación sería ambigua.
    /// </summary>
    private async Task<List<(Guid Id, Guid Version, Guid TipoId)>> OriginalesParaSubidaAsync(
        List<Guid> tipoIds, SubirDocumentoRequerimientoTecCommand request, RequerimientoTecDto requerimiento,
        DestinatarioDocumento? destino, CancellationToken cancellationToken)
    {
        var esTrabajador = request.Sujeto == SujetoRequerimientoTec.Trabajador;
        var candidatos = await SustitucionesInbound.Versiones(documentosContext).ParaSustitucionInbound(destino)
            .Where(d => tipoIds.Contains(d.TipoDocumentoId) && d.AnonimizadoEnUtc == null)
            .Where(d => esTrabajador ? d.TrabajadorId == request.SujetoId : d.TrabajadorId == null && d.EmpresaId == request.SujetoId)
            .Select(d => new { d.Id, d.Version, d.TipoDocumentoId, d.EstadoVigencia, d.FechaVencimiento, d.FechaEmision, d.CreadoEnUtc, d.EsRenuncia, TieneArchivo = d.ArchivoUrl != null })
            .ToListAsync(cancellationToken);

        var hoy = DiaDeNegocio.Hoy();
        // Tanto el alta como la corrección consideran solo los originales que admite la Participación actual.
        // El corte procede de la consulta del servidor, nunca del formulario.
        return candidatos.Where(d => ParticipacionContratoAcceso.AdmiteSubida(
                requerimiento.TratamientoReingreso, requerimiento.ReingresoEnUtc, d.CreadoEnUtc))
            // Solo el original de la acción que ofrece el plan (corregir la sustituta o renovar la aceptación vencida,
            // decisión del 2026-12-18), nunca los dos: contarlos juntos daría un falso «original cambiado».
            // Un registro sin archivo cuenta si es el que la lectura ofrece sustituir o si ella no lo vio: apareció después.
            // Uno hecho para otro no es un original de este contrato: se conserva y la subida da de alta el suyo.
            .Where(d => !requerimiento.DocumentosParaOtro.Contains(d.Id))
            .Where(d => d.Id == requerimiento.OriginalDeLaAccion
                || (d.TieneArchivo || d.Id == requerimiento.OriginalParaCotejo?.DocumentoId || !requerimiento.RegistrosSinArchivo.Contains(d.Id))
                    && DocumentoEfectivo.ValidoHoy(d.EstadoVigencia, d.FechaVencimiento, hoy, d.EsRenuncia))
            .Select(d => (d.Id, d.Version, d.TipoDocumentoId)).Take(2).ToList();
    }

    // D-12: el autor de la versión no se pasa aquí. Lo resuelven CrearDocumentoCommandHandler y
    // RenovarDocumentoCommandHandler con AutorDeLaSubida desde la identidad de auditoría; un parámetro de autor en estos
    // comandos duplicaría esa regla única y dejaría que quien los envía eligiera el autor.
    // Posicional a propósito: el Cliente empresarial, el vehículo y el proyecto van vacíos, y nombrar el argumento del
    // Cliente empresarial sumaría una ubicación al trinquete de ClienteIdNoSeExtiendeTests.
    private static CrearDocumentoCommand Alta(Guid tipoId, SubirDocumentoRequerimientoTecCommand request) =>
        new(
            request.Sujeto == SujetoRequerimientoTec.Trabajador ? request.SujetoId : null,
            null,
            request.Sujeto == SujetoRequerimientoTec.Empresa ? request.SujetoId : null,
            null,
            null,
            tipoId, request.FechaEmision, request.FechaVencimiento, request.ArchivoUrl, request.Comentarios);

    private static RenovarDocumentoCommand Renovacion(Guid documentoId, Guid version, SubirDocumentoRequerimientoTecCommand request) =>
        new(documentoId, request.FechaEmision, request.FechaVencimiento, request.ArchivoUrl, request.Comentarios, version);
}
