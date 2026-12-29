using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.DecidirAsignacionTrabajador;

/// <summary>
/// Lo que el Gestor CAE del Tenant TCE decide sobre una asignación. <see cref="SinDecidir"/> es el valor por defecto a
/// propósito: una petición que pierda el campo no confirma ni rechaza nada.
/// </summary>
public enum DecisionAsignacionTrabajador
{
    SinDecidir = 0,
    Confirmar = 1,
    Rechazar = 2,
}

/// <summary>Cómo quedó la asignación.</summary>
public enum ResultadoDecisionAsignacionTrabajador
{
    /// <summary>Confirmada: el Tenant TCE lee los Documentos de ese Trabajador por ese contrato (C4), con las demás condiciones.</summary>
    Confirmada,

    /// <summary>Rechazada, estuviera pendiente o confirmada: no da lectura.</summary>
    Rechazada,

    /// <summary>Ya estaba así: no se escribió nada, tampoco auditoría.</summary>
    SinCambios,
}

/// <summary>
/// El Gestor CAE del Tenant TCE confirma o rechaza la asignación de un Trabajador del Tenant TEC a uno de sus contratos de
/// acceso (asignaciones confirmables, PR 2; DECISION_LOG 2026-12-05, D2 a D4). Solo una asignación Confirmada da lectura al
/// Tenant TCE (C4). Se puede rechazar después de confirmar; una Rechazada no se confirma (el Tenant TEC asigna otra vez).
/// Confirmar la que supera el límite de Trabajadores de la Empresa contratista, o el de su subcontratista, responde
/// <see cref="DecisionAsignacionTrabajadorErrores.SuperaCupo"/> sin escribir: el límite impide asignar y no se supera (Chris,
/// 2026-12-23; sustituye al aviso superable de D4). El rechazo no lleva motivo en la v1 (D2). Pedir el estado que ya tiene responde <see cref="ResultadoDecisionAsignacionTrabajador.SinCambios"/>.
/// La decisión solo se guarda si la asignación seguía como la vio quien decide: si no, responde
/// <see cref="DecisionAsignacionTrabajadorErrores.EstadoCambiado"/> y la transacción se deshace.
/// </summary>
/// <param name="ContratoAccesoId">El contrato de acceso del Tenant TCE cuya visibilidad se comprueba. La asignación debe ser suya.</param>
/// <param name="AsignacionId">La asignación, del Tenant TEC.</param>
/// <param name="Decision">Confirmar o rechazar.</param>
/// <param name="EstadoVisto">El estado que la persona tenía en pantalla al decidir.</param>
[AreaDelEncargo("ContratosAcceso")]
public record DecidirAsignacionTrabajadorCommand(
    Guid ContratoAccesoId, Guid AsignacionId, DecisionAsignacionTrabajador Decision,
    EstadoAsignacionTrabajadorContrato EstadoVisto)
    : ICommand<ResultadoDecisionAsignacionTrabajador>, IComandoInbound;

public class DecidirAsignacionTrabajadorCommandValidator : AbstractValidator<DecidirAsignacionTrabajadorCommand>
{
    public DecidirAsignacionTrabajadorCommandValidator()
    {
        RuleFor(c => c.ContratoAccesoId).NotEmpty();
        RuleFor(c => c.AsignacionId).NotEmpty();
        RuleFor(c => c.Decision).Must(d => d is DecisionAsignacionTrabajador.Confirmar or DecisionAsignacionTrabajador.Rechazar);
    }
}

/// <summary>Errores de la decisión sobre una asignación. Los ve el Gestor CAE del Tenant TCE: sin jerga interna.</summary>
public static class DecisionAsignacionTrabajadorErrores
{
    /// <summary>Un único error para «no existe», «fuera del ámbito efectivo», «de otro contrato» y «de otro Tenant»: no sirve de oráculo.</summary>
    public static readonly Error NoEncontrada = Error.Crear(
        "AsignacionTrabajador.NoEncontrada", "No encontramos esta asignación entre las de tus contratos de acceso.");

    public static readonly Error CambioDeEquipo = Error.Crear(
        ConcurrenciaOptimista.CodigoConflicto, "El equipo ha cambiado. Vuelve a intentar la decisión.");

    /// <summary>Con código propio: <see cref="Error"/> se compara solo por el código, y la pantalla explica cada causa.</summary>
    public static readonly Error EstadoCambiado = Error.Crear(
        "AsignacionTrabajador.EstadoCambiado",
        "El estado de esta asignación ha cambiado. No se ha guardado tu decisión: revisa cómo está ahora.");

    public static readonly Error SuperaCupo = Error.Crear(
        "AsignacionTrabajador.SuperaCupo",
        "La empresa de este Trabajador ha llegado a su límite de Trabajadores en el contrato de acceso. Podrás confirmar a este Trabajador cuando quede una plaza o amplíes el límite.");

    /// <summary>Solo al confirmar: con el Centro de baja no entra nadie nuevo, pero se puede rechazar.</summary>
    public static readonly Error CentroDeBaja = Error.Crear(
        "AsignacionTrabajador.CentroDeBaja",
        "El Centro de este contrato de acceso está de baja: no se pueden confirmar Trabajadores, pero sí rechazarlos. Para confirmarlos, restaura antes el Centro.");

    public static readonly Error YaRechazada = Error.Crear(
        "AsignacionTrabajador.YaRechazada",
        "Esta asignación ya está rechazada y no se puede confirmar: la empresa contratista tiene que volver a asignar al trabajador.");

    public static readonly Error Retirada = Error.Crear(
        "AsignacionTrabajador.Retirada", "La empresa contratista ya retiró esta asignación.");

    public static readonly Error DecisionSinIndicar = Error.Crear(
        "AsignacionTrabajador.DecisionSinIndicar", "Indica si confirmas o rechazas la asignación.");

    /// <summary>Bajo impersonación o con una Sesión Privilegiada de plataforma no se decide en nombre del Tenant TCE (D3).</summary>
    public static readonly Error SinActuarEnNombreDeOtro = Error.Crear(
        "AsignacionTrabajador.SinActuarEnNombreDeOtro",
        "Esta decisión solo la puede tomar una persona con su propia cuenta, no en nombre de otra ni desde un acceso de soporte.");
}

/// <summary>
/// Autoridad, en este orden y antes de leer nada que filtre existencia: la capacidad <see cref="CapacidadInbound.GestionarInbound"/>;
/// el lado de gestión (un usuario de portal se rechaza igual que sin capacidad); ninguna Sesión Privilegiada de plataforma,
/// revalidada, y ninguna impersonación (Usuario simulado distinto del Actor real), como D3. Se comprueba el ámbito efectivo
/// sobre el Cliente empresarial del contrato (<see cref="ContratoAccesoAutorizacion.VisibleAsync"/>). Un contrato no visible
/// da el mismo error que una asignación inexistente. Con papel Inbound en una petición Inbound (Q25), la cartera Inbound
/// solo fija la cola por defecto. La función (<see cref="IDecisorAsignacionTrabajadorTce"/>) comprueba por sí misma el Tenant
/// TCE, la línea Inbound, el vínculo de la asignación con el contrato y el cupo. La transición y su fila de
/// auditoría en el Tenant TCE van en una sola transacción: si la auditoría no se guarda, la asignación no cambia. La fila
/// del Tenant TEC no guarda quién decidió (P-4).
/// <para>
/// Orden en cada intento hasta el COMMIT: cartera por usuario (compartido), contrato (FOR NO KEY UPDATE), asignación
/// (FOR UPDATE) y, al confirmar, Trabajador y después Participación Activa (FOR SHARE cuando proceda).
/// El cierre actualiza el contrato y la baja de Centro toma el cerrojo de vigencia y actualiza el Centro.
/// La emisión de la credencial bloquea contratos antes que Centros y asignaciones. Ninguna de estas tres vías
/// pide después la cartera, y la decisión no pide el Centro.
/// </para>
/// <para>
/// Para las cuentas bloqueadas, el compartido serializa la decisión con los cambios de equipo y de rol de
/// <c>EditarUsuarioCommand</c> y <c>app_conceder_administrador_por_plataforma</c>. Ambas vías toman el exclusivo
/// de cartera antes de escribir la cuenta. Releer el ámbito efectivo tras el bloqueo y tras la función no renueva el rol
/// de sesión. En ambas relecturas solo aportan Asignaciones de Cartera los miembros actuales del equipo
/// que quedaron bloqueados. Si se pierde la visibilidad, el intento se deshace. Solo se indica
/// <c>CambioDeEquipo</c> si una incorporación permitiría decidir al repetir el intento con el equipo actual.
/// En otro caso se devuelve <c>NoEncontrada</c>.
/// Con esas dos relecturas va la del Centro (<see cref="RecepcionDelCentro"/>): de baja, no se confirma y sí se rechaza. No se
/// bloquea: una baja que se confirme después de la última lectura equivale a haber confirmado antes al Trabajador.
/// Hasta el COMMIT aún puede expirar la Asignación de Cartera interna o cerrarse la Asignación de Operación.
/// Hoy ninguna vía de producción toma el exclusivo para cerrar la Asignación de Cartera interna del Tenant TCE.
/// Con papel Inbound la Asignación de Operación da acceso sin exigir una Asignación de Cartera (Q25).
/// </para>
/// <para>
/// El FOR UPDATE de la función sobre la asignación choca con el FOR SHARE que toma la subida del Tenant TEC a un
/// requerimiento de ese Trabajador (<c>IBloqueoAsignacionTrabajadorContrato</c>): un rechazo no se confirma entre la
/// comprobación de la subida y su guardado.
/// </para>
/// </summary>
public class DecidirAsignacionTrabajadorCommandHandler(
    IAutorizacionInbound autorizacionInbound,
    IAlcanceDatosService alcanceDatos,
    ISesionPrivilegiadaActual sesionPrivilegiada,
    IActorAuditoria actorAuditoria,
    IContratoAccesoRepository repositorio,
    IContratosAccesoQueryContext contratosContext,
    IDecisorAsignacionTrabajadorTce decisor,
    IRegistroAccesoDatoSensibleRepository auditoria,
    ITransaccionDeComando transaccion,
    IInvalidadorAlcance invalidadorAlcance)
    : IRequestHandler<DecidirAsignacionTrabajadorCommand, Result<ResultadoDecisionAsignacionTrabajador>>
{
    public async Task<Result<ResultadoDecisionAsignacionTrabajador>> Handle(
        DecidirAsignacionTrabajadorCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<ResultadoDecisionAsignacionTrabajador>(AutorizacionInboundErrores.SinCapacidad);
        if (!await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return Result.Fallo<ResultadoDecisionAsignacionTrabajador>(AutorizacionInboundErrores.SinCapacidad);

        if (await sesionPrivilegiada.RevalidarAsync(cancellationToken) is not null)
            return Result.Fallo<ResultadoDecisionAsignacionTrabajador>(DecisionAsignacionTrabajadorErrores.SinActuarEnNombreDeOtro);
        var actor = await actorAuditoria.ObtenerAsync();
        if (actor.UsuarioSimuladoId is { } simulado && simulado != actor.ActorRealUsuarioId)
            return Result.Fallo<ResultadoDecisionAsignacionTrabajador>(DecisionAsignacionTrabajadorErrores.SinActuarEnNombreDeOtro);

        // También aquí, y no solo en el validador: un valor por defecto no decide nada.
        if (request.Decision is not (DecisionAsignacionTrabajador.Confirmar or DecisionAsignacionTrabajador.Rechazar))
            return Result.Fallo<ResultadoDecisionAsignacionTrabajador>(DecisionAsignacionTrabajadorErrores.DecisionSinIndicar);

        var contrato = await repositorio.ObtenerPorIdAsync(request.ContratoAccesoId, cancellationToken);
        if (contrato is null || !await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken))
            return Result.Fallo<ResultadoDecisionAsignacionTrabajador>(DecisionAsignacionTrabajadorErrores.NoEncontrada);

        var confirmar = request.Decision == DecisionAsignacionTrabajador.Confirmar;
        var decidido = ResultadoDecisionAsignacionTrabajador.SinCambios;
        // Con la respuesta del COMMIT perdida, la fila de auditoría del intento dice si se confirmó: repetirlo a ciegas
        // respondería SinCambios a quien acaba de decidir. Sin escritura no hay fila, y el resultado queda incierto.
        var resultado = await transaccion.EjecutarConRecuperacionAsync(async ct =>
        {
            var bloqueados = actor.ActorRealUsuarioId is { } usuarioId
                ? await decisor.BloquearCarteraAsync(usuarioId, ct)
                : new HashSet<Guid>();

            async Task<Error?> ComprobarCarteraAsync()
            {
                invalidadorAlcance.Invalidar();
                var equipo = new EquipoBloqueado(actor.ActorRealUsuarioId, bloqueados);
                if (await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, ct, equipo))
                {
                    return confirmar && !await RecepcionDelCentro.AbiertaAsync(contrato.Id, contratosContext, ct)
                        ? DecisionAsignacionTrabajadorErrores.CentroDeBaja
                        : null;
                }
                if (!equipo.HayIncorporaciones)
                    return DecisionAsignacionTrabajadorErrores.NoEncontrada;

                // Esta lectura solo distingue el error. Nunca autoriza el intento ni amplía los bloqueos.
                try
                {
                    return await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, ct)
                        ? DecisionAsignacionTrabajadorErrores.CambioDeEquipo
                        : DecisionAsignacionTrabajadorErrores.NoEncontrada;
                }
                finally
                {
                    invalidadorAlcance.Invalidar();
                }
            }

            // Una retirada de cartera o un cambio de equipo pudo confirmarse durante la espera.
            if (await ComprobarCarteraAsync() is { } errorInicial)
                return Result.Fallo(errorInicial);

            var respuesta = await decisor.DecidirAsync(contrato.Id, request.AsignacionId, confirmar, ct);

            // Con la negativa de la base la transacción queda abortada en PostgreSQL: no se lee nada más y se deshace.
            if (respuesta == RespuestaDecisionAsignacion.Denegado)
                return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

            // La función también puede esperar. Volver a comprobar, por ejemplo, una vigencia que haya vencido.
            if (await ComprobarCarteraAsync() is { } errorFinal)
                return Result.Fallo(errorFinal);

            // La función dice desde qué estado ha escrito, con la asignación bloqueada. Si no es el que la persona vio,
            // el fallo deshace la transacción y con ella la escritura.
            EstadoAsignacionTrabajadorContrato? estadoAnterior = respuesta switch
            {
                RespuestaDecisionAsignacion.Confirmada or RespuestaDecisionAsignacion.Rechazada =>
                    EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar,
                RespuestaDecisionAsignacion.RechazadaTrasConfirmar => EstadoAsignacionTrabajadorContrato.Confirmada,
                _ => null,
            };
            if (estadoAnterior is { } anterior && anterior != request.EstadoVisto)
                return Result.Fallo(DecisionAsignacionTrabajadorErrores.EstadoCambiado);

            switch (respuesta)
            {
                case RespuestaDecisionAsignacion.Confirmada:
                case RespuestaDecisionAsignacion.Rechazada:
                case RespuestaDecisionAsignacion.RechazadaTrasConfirmar:
                    await AuditoriaDecisionAsignacionTce.RegistrarAsync(auditoria, actorAuditoria, contrato.Id, request.AsignacionId, respuesta, ct);
                    decidido = confirmar ? ResultadoDecisionAsignacionTrabajador.Confirmada : ResultadoDecisionAsignacionTrabajador.Rechazada;
                    return Result.Exito();
                case RespuestaDecisionAsignacion.SinCambios:
                    decidido = ResultadoDecisionAsignacionTrabajador.SinCambios;
                    return Result.Exito();
                case RespuestaDecisionAsignacion.SuperaCupo:
                    return Result.Fallo(DecisionAsignacionTrabajadorErrores.SuperaCupo);
                case RespuestaDecisionAsignacion.YaRechazada:
                    return Result.Fallo(DecisionAsignacionTrabajadorErrores.YaRechazada);
                case RespuestaDecisionAsignacion.Retirada:
                    return Result.Fallo(DecisionAsignacionTrabajadorErrores.Retirada);
                default:
                    return Result.Fallo(DecisionAsignacionTrabajadorErrores.NoEncontrada);
            }
        }, cancellationToken);

        return resultado.EsFallido
            ? Result.Fallo<ResultadoDecisionAsignacionTrabajador>(resultado.Error)
            : Result.Exito(decidido);
    }
}

/// <summary>
/// La fila de auditoría de una decisión sobre una asignación (<see cref="RegistroAuditoria.AccionAsignacionConfirmada"/> y
/// <see cref="RegistroAuditoria.AccionAsignacionRechazada"/>), en el Tenant TCE que decide. Mismo criterio dual que la de la
/// decisión del contrato en el Tenant TEC: autor y Actor real por separado. Sin datos del Trabajador ni del Tenant TEC: la
/// asignación y el contrato bastan para atribuirla. Las filas anteriores al
/// 2026-12-24 llevan además <c>SuperandoCupo</c>, de cuando el límite se podía superar.
/// </summary>
internal static class AuditoriaDecisionAsignacionTce
{
    private const string EntidadAsignacion = "AsignacionTrabajadorContratoAcceso";

    public static async Task RegistrarAsync(
        IRegistroAccesoDatoSensibleRepository repositorio, IActorAuditoria actorAuditoria, Guid contratoAccesoId,
        Guid asignacionId, RespuestaDecisionAsignacion respuesta, CancellationToken cancellationToken)
    {
        var actor = await actorAuditoria.ObtenerAsync();
        var (accion, antes, despues) = respuesta switch
        {
            RespuestaDecisionAsignacion.Confirmada =>
                (RegistroAuditoria.AccionAsignacionConfirmada, "PendienteDeConfirmar", "Confirmada"),
            RespuestaDecisionAsignacion.RechazadaTrasConfirmar =>
                (RegistroAuditoria.AccionAsignacionRechazada, "Confirmada", "Rechazada"),
            _ => (RegistroAuditoria.AccionAsignacionRechazada, "PendienteDeConfirmar", "Rechazada"),
        };

        await repositorio.GuardarAsync(new RegistroAuditoria(
            EntidadAsignacion,
            asignacionId,
            accion,
            datosAntes: JsonSerializer.Serialize(new { Estado = antes, ContratoAccesoId = contratoAccesoId }),
            datosDespues: JsonSerializer.Serialize(new
            {
                Estado = despues,
                ContratoAccesoId = contratoAccesoId,
            }),
            usuarioId: actor.UsuarioSimuladoId ?? actor.ActorRealUsuarioId,
            tipoActor: (TipoActorAuditoria)actor.ResolverTipoActor(),
            actorRealUsuarioId: actor.ActorRealUsuarioId,
            viaAcceso: (TipoViaAccesoAuditoria)actor.Via,
            viaAccesoId: actor.ViaAccesoId), cancellationToken);
    }
}
