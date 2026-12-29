using CaeManager.Application.Asignaciones.Commands.CrearAsignaciones;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.Visitas.AltaDeVisita;
using CaeManager.Application.Visitas.Antelacion;
using CaeManager.Application.Visitas.Eventos;
using CaeManager.Application.Visitas.PaqueteDocumental;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Visitas;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Visitas.Commands.CrearVisita;

/// <summary>
/// <paramref name="SugerenciaVisitaCorreoId"/> (opcional): cuando la visita
/// se crea desde el botón "Crear visita" de una sugerencia detectada por IA
/// en un correo (ver SugerenciaVisitaCorreo), viene con el Id de esa
/// sugerencia para marcarla resuelta en la misma operación — así no queda
/// pendiente en la Bandeja una sugerencia que ya se atendió.
///
/// <para>
/// <paramref name="AsignarYCrearGestiones"/> (decisión de Chris, 2026-11-19): la interfaz lo pone tras enseñar la vista previa
/// (<c>ObtenerPlanAltaVisitaQuery</c>), y crear la Visita es la única confirmación. En el mismo guardado, cada Trabajador sin
/// Asignación Trabajador–Centro activa al Centro queda asignado y nacen las Gestiones de <see cref="ReglaGestionesDeVisita"/>
/// (<see cref="IAltaDeVisitaConAsignaciones"/>). Sin él, la Visita se crea como antes y no asigna ni crea nada: así la crea el
/// plan de Vega, que no enseña esa vista previa.
/// </para>
///
/// <para>
/// <paramref name="SinSuConversacion"/>: el Centro elegido puede no ser del Cliente empresarial de la conversación de la sugerencia.
/// Entonces la Visita se crea y la sugerencia queda atendida, pero ni el paquete documental ni la Visita llegan a esa conversación. Hay
/// que haberlo dicho antes en pantalla: sin este valor no se crea nada y se responde
/// <see cref="CrearVisitaCommandHandler.CodigoCentroDeOtroCliente"/>. Con él se cumple lo que se dijo, aunque al guardar el Centro
/// vuelva a ser suyo.
/// </para>
/// </summary>
[AreaDelEncargo("Visitas")]
public record CrearVisitaCommand(
    Guid CentroId, DateOnly FechaInicio, DateOnly FechaFin, IReadOnlyList<Guid> TrabajadorIds, string? Notas,
    Guid? SugerenciaVisitaCorreoId = null, TimeOnly? HoraEstimadaAcceso = null, bool AsignarYCrearGestiones = false,
    bool SinSuConversacion = false)
    : ICommand<Guid>;

public class CrearVisitaCommandValidator : AbstractValidator<CrearVisitaCommand>
{
    public CrearVisitaCommandValidator()
    {
        RuleFor(c => c.CentroId).NotEmpty().WithMessage("La visita debe tener un centro.");

        RuleFor(c => c.FechaFin)
            .GreaterThanOrEqualTo(c => c.FechaInicio)
            .WithMessage("La fecha de fin no puede ser anterior a la fecha de inicio.");

        RuleFor(c => c.TrabajadorIds)
            .NotEmpty().WithMessage("La visita debe incluir al menos un trabajador.");

        // Con AsignarYCrearGestiones, crear la Visita es también un alta de Asignaciones Trabajador–Centro en lote: mismo
        // tope que CrearAsignacionesCommand, para no cargar en un solo guardado más de lo que el alta en lote admite.
        RuleFor(c => c.TrabajadorIds.Distinct().Count())
            .LessThanOrEqualTo(CrearAsignacionesCommandValidator.MaximoTrabajadoresPorLote)
            .When(c => c.AsignarYCrearGestiones && c.TrabajadorIds is not null)
            .WithMessage($"Selecciona como máximo {CrearAsignacionesCommandValidator.MaximoTrabajadoresPorLote} trabajadores por visita.");

        RuleFor(c => c.Notas)
            .MaximumLength(Visita.LongitudMaximaNotas)
            .WithMessage($"Las notas no pueden superar {Visita.LongitudMaximaNotas} caracteres.");
    }
}

public class CrearVisitaCommandHandler(
    IVisitaRepository repositorio, IVisitaTrabajadorRepository visitaTrabajadorRepositorio,
    ICentrosQueryContext centrosContext, ITrabajadoresQueryContext trabajadoresContext, IEmpresasQueryContext empresasContext,
    ISugerenciaVisitaCorreoRepository sugerenciaRepositorio, IComunicacionesQueryContext comunicacionesContext,
    IPaqueteDocumentalVisitaService paqueteDocumental, IEvaluadorExpedienteVisitaService evaluadorExpediente,
    ICurrentUserService currentUserService, IPublisher publisher, IUnitOfWork unitOfWork,
    ILogger<CrearVisitaCommandHandler> logger, IAlcanceDatosService alcanceDatos,
    IConversacionRepository conversaciones, IDescarteCambiosPendientes descarteCambios,
    IActorAuditoria? actorAuditoria = null,
    // Opcional para no reescribir los tests que construyen el handler sin asignar; el contenedor siempre lo resuelve. Sin él,
    // una petición con AsignarYCrearGestiones se rechaza en vez de crear la Visita sin asignar.
    IAltaDeVisitaConAsignaciones? altaConAsignaciones = null)
    : IRequestHandler<CrearVisitaCommand, Result<Guid>>
{
    /// <summary>
    /// Con lo guardado, la Conversación de la sugerencia ya no es la que se autorizó o quien crea la Visita ya no la alcanza, o
    /// solo la alcanza ahora, o tiene cambios sin guardar en el propio circuito: no se ha creado nada.
    /// </summary>
    public const string CodigoConversacionCambiada = "Visita.ConversacionCambiada";

    /// <summary>
    /// El Centro no es del Cliente empresarial de la conversación de la sugerencia y quien crea la Visita no ha aceptado que quede sin
    /// ella (<see cref="CrearVisitaCommand.SinSuConversacion"/>): no se ha creado nada.
    /// </summary>
    public const string CodigoCentroDeOtroCliente = "Visita.CentroDeOtroCliente";

    /// <summary>
    /// De la sugerencia ya nació una Visita (otro formulario abierto, otra persona o un envío repetido): no se ha creado otra. Su Id es
    /// <see cref="Visita.IdDeLaQueNaceDe"/>, salvo que sea anterior a esa regla.
    /// </summary>
    public const string CodigoYaCreadaDesdeLaSugerencia = "Visita.YaCreadaDesdeLaSugerencia";

    public async Task<Result<Guid>> Handle(CrearVisitaCommand request, CancellationToken cancellationToken)
    {
        // Verificación de Ids ajenos — ver P0-1 de Project-Hydra-Negocio/MATURITY_REVIEW.md.
        // El contacto del Centro se lee en la misma consulta: es el valor por defecto del contacto
        // de la Visita (decisión de producto, 2026-10-16), que luego puede cambiarse en Visita 360.
        var centro = await centrosContext.Centros
            .Where(c => c.Id == request.CentroId)
            .ConIdDeClienteEmpresarial()
            .Select(c => new { c.Centro.Contacto, c.ClienteEmpresarialId, c.Centro.EmpresaId })
            .FirstOrDefaultAsync(cancellationToken);
        if (centro is null)
            return CentroNoEncontrado();

        // Alcance de cartera: existir en el Tenant no basta. Un Gestor CAE solo
        // crea Visitas sobre Centros dentro de su Asignación de Cartera —el mismo
        // criterio con el que las lecturas de Visita (ObtenerVisitaPorId,
        // ObtenerDetalleVisita, ObtenerVisitas) deciden si se ve—; sin esto,
        // conocer el Id de un Centro fuera de cartera bastaba para crearle una
        // Visita que luego ni siquiera veía. Variante «ParaGestion»: crear es
        // operar, no leer. Se responde igual que "no existe" para no revelar qué
        // hay fuera del alcance.
        if (!await alcanceDatos.CentroParaGestionVisibleAsync(request.CentroId, cancellationToken))
            return CentroNoEncontrado();

        // Los Trabajadores se acotan a la Empresa gestionada activa y al alcance de datos de quien
        // crea (decisión del propietario, 2026-10-28, S-B-1): su documentación viaja al Centro en el
        // paquete documental. Ver TrabajadoresAdmisiblesEnVisita.
        var trabajadorIds = request.TrabajadorIds.Distinct().ToList();
        var trabajadores = await TrabajadoresAdmisiblesEnVisita.CargarAsync(
            trabajadorIds, centro.EmpresaId, trabajadoresContext, empresasContext, alcanceDatos, cancellationToken);
        if (trabajadores is null)
            return Result.Fallo<Guid>(TrabajadoresAdmisiblesEnVisita.NoAdmisible(varios: true));
        var admitidos = trabajadores;

        // Fallar cerrado: sin el servicio que asigna, la Visita no se crea a medias.
        if (request.AsignarYCrearGestiones && altaConAsignaciones is null)
            return Result.Fallo<Guid>(Error.Crear(
                AltaDeVisitaConAsignaciones.CodigoSinAutoridad, "No puedes dar de alta a estos trabajadores en este centro."));

        Visita? visita = null;
        DestinoPaqueteVisita? destinoDelPaquete = null;

        try
        {
            if (request.AsignarYCrearGestiones)
            {
                var alta = await altaConAsignaciones!.EjecutarAsync(
                    request.CentroId, request.FechaFin, trabajadorIds, RevalidarBajoElCandadoAsync, AgregarVisitaAsync, cancellationToken);
                if (alta.EsFallido)
                    return Result.Fallo<Guid>(alta.Error);
            }
            else
            {
                var agregada = await AgregarVisitaAsync(cancellationToken);
                if (agregada.EsFallido)
                    return Result.Fallo<Guid>(agregada.Error);
                await unitOfWork.SaveChangesAsync(cancellationToken);
            }
        }
        catch (DbUpdateException)
        {
            // Ni la Visita ni la sugerencia resuelta pueden quedar pendientes en el circuito: otro guardado suyo las escribiría.
            descarteCambios.DescartarCambiosPendientes();
            // Dos altas a la vez desde la misma sugerencia: las dos comprobaron antes de que la otra guardara, y esta choca.
            if (request.SugerenciaVisitaCorreoId is { } sugerenciaId && visita?.Id == Visita.IdDeLaQueNaceDe(sugerenciaId)
                && await repositorio.ObtenerPorIdAsync(visita!.Id, cancellationToken) is { } guardada)
            {
                // La misma versión es la de esta petición: se guardó, se perdió la respuesta y el reintento chocó con ella. Falta lo de después de guardar.
                if (guardada.Version != visita.Version)
                    return Result.Fallo<Guid>(YaCreadaDesdeLaSugerencia);
            }
            else
                throw;
        }

        return await DespuesDeGuardarAsync(visita!, destinoDelPaquete, cancellationToken);

        // Solo con AsignarYCrearGestiones, bajo el candado: lo comprobado arriba no vale (ISerializacionAltasAcreditacionEmpresa),
        // la Asignación de Cartera pudo revocarse mientras se esperaba. Se relee con la misma regla y la misma respuesta que
        // fuera, antes de ningún otro rechazo.
        async Task<Result> RevalidarBajoElCandadoAsync(CancellationToken ct)
        {
            if (!await alcanceDatos.CentroParaGestionVisibleAsync(request.CentroId, ct))
                return Result.Fallo(CentroNoEncontrado().Error);

            var releidos = await TrabajadoresAdmisiblesEnVisita.CargarAsync(
                trabajadorIds, centro.EmpresaId, trabajadoresContext, empresasContext, alcanceDatos, ct);
            if (releidos is null)
                return Result.Fallo(TrabajadoresAdmisiblesEnVisita.NoAdmisible(varios: true));
            admitidos = releidos;
            return Result.Exito();
        }

        // Agrega la Visita, sus Trabajadores y lo que resuelve de la sugerencia, sin guardar. Con AsignarYCrearGestiones corre
        // dentro de la operación serializada de IAltaDeVisitaConAsignaciones, que puede reintentarse con el contexto vacío: por
        // eso la sugerencia se carga aquí dentro y no antes, y el destino del paquete se vuelve a fijar con ella.
        async Task<Result<VisitaAgregada>> AgregarVisitaAsync(CancellationToken ct)
        {
            destinoDelPaquete = null;

            // Asignación de Cartera de la sugerencia: solo cuenta si quien mira alcanza la Conversación
            // del mensaje que la originó, el mismo criterio con el que ObtenerConversacionPorIdQuery la
            // enseña. Fuera de alcance se trata igual que un Id que no existe: la Visita nace, pero la
            // sugerencia de otra cartera no se resuelve, su Conversación no se enlaza y no se le envía
            // ningún paquete documental. En cambio, si la alcanzaba y con lo guardado ya no es la que se autorizó,
            // o si solo la alcanza con lo guardado, no se crea nada: una Visita sin su sugerencia la dejaría pendiente, y confirmarla otra vez crearía la segunda.
            SugerenciaVisitaCorreo? sugerencia = null;
            DestinoPaqueteVisita? destinoAutorizado = null;
            Conversacion? conversacionAutorizada = null;
            if (request.SugerenciaVisitaCorreoId is { } sugerenciaId)
            {
                var obtenida = await ObtenerSugerenciaDentroDeAlcanceAsync(sugerenciaId, ct);
                if (obtenida.EsFallido)
                    return Result.Fallo<VisitaAgregada>(obtenida.Error);
                (sugerencia, destinoAutorizado, conversacionAutorizada) = obtenida.Valor;
            }

            // Antes de decidir nada de la sugerencia, y solo si alcanza la conversación. Una confirmada sin esa Visita es anterior a que
            // compartieran Id. Una descartada sí puede acabar en Visita: quien la tenía abierta la confirma. De las anteriores que no dicen
            // cómo se resolvieron, o que se confirmaron ya descartadas, no se sabe que haya Visita: puede nacer una más, y solo una.
            if (sugerencia is not null
                && (await repositorio.ObtenerPorIdAsync(Visita.IdDeLaQueNaceDe(sugerencia.Id), ct) is not null
                    || sugerencia.Resolucion is ResolucionSugerencia.Confirmada or ResolucionSugerencia.ConfirmadaConEdicion))
                return Result.Fallo<VisitaAgregada>(YaCreadaDesdeLaSugerencia);

            // Lo aceptado se cumple aunque la conversación vuelva a ser del Cliente empresarial del Centro: se le dijo que no se enviaría.
            var suConversacion = !request.SinSuConversacion
                && destinoAutorizado?.EsDelCentro(centro.ClienteEmpresarialId, centro.EmpresaId) == true;
            if (sugerencia is not null && !suConversacion)
            {
                if (!request.SinSuConversacion)
                    return Result.Fallo<VisitaAgregada>(Error.Crear(
                        CodigoCentroDeOtroCliente,
                        "Este centro no es del cliente de la conversación. Si guardas otra vez, la visita se crea sin enviar el paquete documental a esa conversación ni enlazarla con ella."));
                logger.LogWarning(
                    "La visita que nace de la sugerencia {SugerenciaId} se crea en el Centro {CentroId} sin su conversación {ConversacionId}, como aceptó quien la crea: ni se le envía el paquete documental ni se enlaza.",
                    sugerencia.Id, request.CentroId, destinoAutorizado?.ConversacionId);
            }

            // El origen sale del canal del mensaje del que nació la sugerencia, no de que exista una:
            // una sugerencia detectada por WhatsApp crea una Visita de origen WhatsApp.
            CanalConversacion? canalDelMensaje = null;
            if (sugerencia is not null)
            {
                canalDelMensaje = await comunicacionesContext.Mensajes
                    .Where(m => m.Id == sugerencia.MensajeId)
                    .Select(m => (CanalConversacion?)m.Canal)
                    .FirstOrDefaultAsync(ct);
            }

            var origen = Visita.OrigenAlCrear(sugerencia is not null, canalDelMensaje);
            var nueva = new Visita(request.CentroId, request.FechaInicio, request.FechaFin, request.Notas, origen, request.HoraEstimadaAcceso, sugerencia?.Id);
            nueva.RellenarContactoDesdeCentro(centro.Contacto);
            repositorio.Agregar(nueva);
            visita = nueva;

            var gestionadoPor = await GestorDeLaAsignacion.ActorRealAsync(actorAuditoria);
            foreach (var trabajadorId in trabajadorIds)
                visitaTrabajadorRepositorio.Agregar(new VisitaTrabajador(nueva.Id, admitidos[trabajadorId], gestionadoPor));

            if (sugerencia is not null)
            {
                // Si el Gestor tuvo que corregir centro o fechas antes de confirmar, la
                // sugerencia ahorró menos trabajo que una aceptada de un clic. No hace
                // falta que la UI lo declare: los propios datos lo dicen.
                var huboEdicion =
                    sugerencia.CentroId != request.CentroId
                    || (sugerencia.FechaInicioSugerida is { } inicio && inicio != request.FechaInicio)
                    || (sugerencia.FechaFinSugerida is { } fin && fin != request.FechaFin);

                sugerencia.Resolver(
                    huboEdicion ? ResolucionSugerencia.ConfirmadaConEdicion : ResolucionSugerencia.Confirmada,
                    await currentUserService.ObtenerUsuarioActualIdAsync());
                destinoDelPaquete = suConversacion ? destinoAutorizado : null;

                // Instante que el cliente considera "yo avisé": el primer mensaje entrante
                // del hilo, no el mensaje del que la IA sacó la sugerencia — si el hilo
                // arrancó pidiendo la visita y luego hubo idas y venidas, el margen se
                // cuenta desde el principio, a favor del cliente.
                if (destinoDelPaquete is { ConversacionId: var conversacionOrigenId })
                {
                    var solicitudUtc = await comunicacionesContext.Mensajes
                        .Where(m => m.ConversacionId == conversacionOrigenId && m.Direccion == DireccionMensaje.Entrante)
                        .OrderBy(m => m.FechaUtc)
                        .Select(m => (DateTime?)m.FechaUtc)
                        .FirstOrDefaultAsync(ct);

                    if (solicitudUtc is not null)
                        nueva.RegistrarOrigenSolicitud(conversacionOrigenId, solicitudUtc.Value);
                }

                // Reasignada en el propio guardado, no se crea la Visita ni se resuelve la sugerencia: la lleva ya otra persona.
                if (conversacionAutorizada is not null)
                    conversaciones.ExigirMismaVersionAlGuardar(conversacionAutorizada);
            }

            // Las Gestiones que nacen con la Visita se enlazan al mensaje del que nació la sugerencia, ya comprobado dentro
            // del alcance: así se ve en la Gestión de qué conversación salió. Si el Centro es de otro Cliente empresarial, no.
            return Result.Exito(new VisitaAgregada(nueva.Id, suConversacion ? sugerencia?.MensajeId : null,
                sugerencia is null ? null : nueva.Version));
        }
    }

    private async Task<Result<Guid>> DespuesDeGuardarAsync(
        Visita visita, DestinoPaqueteVisita? destinoDelPaquete, CancellationToken cancellationToken)
    {
        // Una visita puede nacer ya con todo el papeleo en regla — si es así, el
        // expediente se sella aquí mismo y la antelación efectiva coincide con la nominal.
        try
        {
            await evaluadorExpediente.EvaluarAsync(visita.Id, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "No se pudo evaluar el expediente documental de la visita {VisitaId}. {Diagnostico}",
                visita.Id, DiagnosticoExcepcion.Describir(ex));
        }

        // Mejor esfuerzo, en una segunda operación separada: un fallo
        // generando el paquete documental (storage inconsistente, hilo
        // borrado entre medias) no debe deshacer la Visita ya creada, que es
        // el resultado principal de este Command. El servicio guarda por su cuenta
        // y no adjunta nada si lo guardado ya no es el destino que se autorizó.
        if (destinoDelPaquete is { } destino)
        {
            try
            {
                await paqueteDocumental.GenerarYEnviarAsync(visita.Id, destino, cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    "No se pudo generar el paquete documental automático para la visita {VisitaId}. {Diagnostico}",
                    visita.Id, DiagnosticoExcepcion.Describir(ex));
            }

            // Publicado DESPUÉS del commit (Project-Hydra-Negocio/tecnico/ARQUITECTURA-INTEGRACIONES.md
            // § 6.5): un evento sobre una Visita que todavía no existe en la
            // base de datos rompería al suscriptor que escribe el timeline.
            // Se vuelve a decidir aquí: la Conversación pudo reasignarse o vincularse a otra mientras se guardaba la Visita o
            // se armaba el paquete, y el evento quedaría en un hilo que ya no es el autorizado. La versión se lee antes de
            // decidir y viaja con el evento: si la reasignan después de decidir, quien lo escribe lo detecta al guardar.
            try
            {
                var version = await comunicacionesContext.Conversaciones
                    .Where(c => c.Id == destino.ConversacionId)
                    .Select(c => (Guid?)c.Version)
                    .FirstOrDefaultAsync(cancellationToken);
                var motivo = await paqueteDocumental.MotivoParaNoUsarDestinoAsync(destino, cancellationToken);
                if (version is not { } autorizada || motivo is not null)
                    logger.LogWarning(
                        "Visita {VisitaId}: no se registra el evento de timeline en la conversación {ConversacionId}: {Motivo}.",
                        visita.Id, destino.ConversacionId, motivo ?? "no existe");
                else
                    await publisher.Publish(new VisitaCreadaEvent(destino.ConversacionId, visita.Id, autorizada), cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    "No se pudo registrar el evento de timeline para la visita {VisitaId}. {Diagnostico}",
                    visita.Id, DiagnosticoExcepcion.Describir(ex));
            }
        }

        return Result.Exito(visita.Id);
    }

    /// <summary>
    /// La sugerencia, si quien crea la Visita alcanza la Conversación de su mensaje, y el destino del paquete que con ello
    /// queda autorizado. Los dos salen de UNA lectura: el destino es el de la misma instancia que se autoriza. Si el circuito
    /// ya la tenía cargada, EF devuelve esa instancia, quizá desfasada; no se sustituye por lo guardado, porque entonces una
    /// reasignación ya hecha pasaría por autorizada. Por eso, antes de devolverla para resolverla, el destino se compara con lo
    /// guardado (<see cref="IPaqueteDocumentalVisitaService.MotivoParaNoUsarDestinoAsync"/>): si difiere, falla con
    /// <see cref="CodigoConversacionCambiada"/> y quien llama no crea la Visita. Esa comprobación deja cargado lo guardado: otro
    /// intento desde el mismo circuito decide con la Conversación actual, y la resuelve o, si ya no se alcanza, crea la Visita
    /// sin sugerencia. Si con lo cargado no se alcanzaba, se mira otra vez con lo actual: si ahora sí, falla igual, porque la
    /// Visita nacería dejando pendiente una sugerencia que quien la crea podría volver a confirmar; si tampoco, no hay
    /// sugerencia ni destino, y la Visita nace sin ella. Con la sugerencia se devuelve la Conversación releída, para exigir su
    /// versión al guardar la Visita: un cambio de otra persona entre esta comprobación y ese guardado es un conflicto. Se relee
    /// porque la cargada puede ser anterior a otro correo, que no impide crear la Visita; y antes de comprobar el destino,
    /// para que la versión exigida no sea posterior a la comprobación: vincular la Conversación a otra se lleva el mensaje y
    /// renueva la versión de las dos, así que el guardado solo lo detecta si la exigida es la de antes.
    /// </summary>
    private async Task<Result<(SugerenciaVisitaCorreo? Sugerencia, DestinoPaqueteVisita? Destino, Conversacion? Conversacion)>> ObtenerSugerenciaDentroDeAlcanceAsync(
        Guid sugerenciaId, CancellationToken cancellationToken)
    {
        var mensajeId = await comunicacionesContext.SugerenciasVisitaCorreo
            .Where(s => s.Id == sugerenciaId)
            .Select(s => (Guid?)s.MensajeId)
            .FirstOrDefaultAsync(cancellationToken);

        if (mensajeId is not { } id)
            return SinSugerencia();

        // Se autoriza la copia, no la instancia rastreada: lo que se devuelve es exactamente lo que se autorizó.
        if (await LeerDestinoAsync(id, cancellationToken) is not { } destino)
            return SinSugerencia();
        var alcanzada = await AlcanzaAsync(destino, cancellationToken);

        // La comprobación va la última, lo más cerca posible de resolver la sugerencia.
        var sugerencia = await sugerenciaRepositorio.ObtenerPorIdAsync(sugerenciaId, cancellationToken);
        var releida = alcanzada && !conversaciones.TieneCambiosPendientes(destino.ConversacionId)
            ? await conversaciones.ObtenerActualPorIdAsync(destino.ConversacionId, cancellationToken)
            : null;
        var motivo = await paqueteDocumental.MotivoParaNoUsarDestinoAsync(destino, cancellationToken);
        if (motivo is null && alcanzada && (releida is null || DestinoPaqueteVisita.De(releida, id) != destino))
            motivo = "cambió mientras se comprobaba";
        if (motivo is not null)
        {
            logger.LogWarning(
                "La sugerencia de visita {SugerenciaId} no se resuelve ni se envía el paquete documental a su conversación {ConversacionId}: {Motivo}.",
                sugerenciaId, destino.ConversacionId, motivo);
            if (alcanzada)
                return NoCrear();
        }
        else if (alcanzada)
            return Result.Exito<(SugerenciaVisitaCorreo?, DestinoPaqueteVisita?, Conversacion?)>((sugerencia, destino, releida));

        // No la alcanzaba. La comprobación ha recalculado el alcance y ha cargado lo guardado: se mira si ahora sí.
        return await LeerDestinoAsync(id, cancellationToken) is { } actual && await AlcanzaAsync(actual, cancellationToken)
            ? NoCrear()
            : SinSugerencia();

        static Result<(SugerenciaVisitaCorreo?, DestinoPaqueteVisita?, Conversacion?)> NoCrear() =>
            Result.Fallo<(SugerenciaVisitaCorreo?, DestinoPaqueteVisita?, Conversacion?)>(ConversacionCambiada);

        static Result<(SugerenciaVisitaCorreo?, DestinoPaqueteVisita?, Conversacion?)> SinSugerencia() =>
            Result.Exito<(SugerenciaVisitaCorreo?, DestinoPaqueteVisita?, Conversacion?)>((null, null, null));
    }

    /// <summary>El destino según la Conversación que hoy tiene el mensaje, con los datos de la instancia cargada si la hay.</summary>
    private async Task<DestinoPaqueteVisita?> LeerDestinoAsync(Guid mensajeId, CancellationToken cancellationToken)
    {
        var conversacion = await (
            from mensaje in comunicacionesContext.Mensajes
            where mensaje.Id == mensajeId
            join c in comunicacionesContext.Conversaciones on mensaje.ConversacionId equals c.Id
            select c)
            .FirstOrDefaultAsync(cancellationToken);
        return conversacion is null ? null : DestinoPaqueteVisita.De(conversacion, mensajeId);
    }

    private Task<bool> AlcanzaAsync(DestinoPaqueteVisita destino, CancellationToken cancellationToken) =>
        alcanceDatos.ConversacionVisibleAsync(
            destino.ClienteEmpresarialId, destino.EmpresaId, destino.ConexionIntegracionId, cancellationToken);

    // Recargar es para el único motivo que puede repetirse: cambios sin guardar de esa Conversación en el propio circuito.
    private static readonly Error ConversacionCambiada = Error.Crear(
        CodigoConversacionCambiada,
        "No se ha creado la visita porque no hemos podido confirmar su conversación. Revisa los datos y vuelve a guardar. " +
        "Si vuelves a ver este aviso, recarga la página.");

    private static readonly Error YaCreadaDesdeLaSugerencia = Error.Crear(
        CodigoYaCreadaDesdeLaSugerencia, "Ya se creó una visita desde esta solicitud. No se ha creado otra.");

    private static Result<Guid> CentroNoEncontrado() =>
        Result.Fallo<Guid>(Error.Crear("Visita.CentroNoEncontrado", "No encontramos este centro."));
}
