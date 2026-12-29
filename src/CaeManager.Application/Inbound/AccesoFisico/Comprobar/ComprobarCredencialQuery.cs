using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.AccesoFisico.Credenciales;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.PendientesValidacion;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.ControlAcceso;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.AccesoFisico.Comprobar;

/// <summary>El resultado de comprobar una credencial en un Centro (tarjeta 41).</summary>
public enum ResultadoComprobacionCredencial
{
    /// <summary>
    /// Firma alterada, <c>kid</c> desconocido, serie antigua, Centro que el token no cubre, credencial revocada o en estado
    /// Caducada, o de otro Tenant TCE, con la fecha máxima vencida o sin vencer: todo responde igual y sin ningún dato, para no
    /// revelar si la credencial existe ni por qué no vale. La única excepción es <see cref="CarneCaducado"/>.
    /// Con <see cref="ComprobacionCredencialDto.SoloSalida"/> se ofrece cerrar una entrada abierta
    /// del Trabajador, también cuando el Centro está de baja y la credencial sigue vigente.
    /// </summary>
    CredencialNoValida = 0,

    Autorizado = 1,

    /// <summary>Puede entrar: lo que bloquea está vencido dentro de su tolerancia (Q-10).</summary>
    AutorizadoEnTolerancia = 2,

    NoAutorizado = 3,

    /// <summary>
    /// Lo único que falla es la fecha máxima del Centro: firma auténtica, credencial del Tenant TCE activo, Emitida y de la serie
    /// vigente, y un Centro que el token cubre (decisión del 2026-12-24). Dice que el carné existió, y nada más: va sin ningún
    /// dato y sin nada que registrar. Con una entrada abierta de esa credencial se responde como siempre con
    /// <see cref="ComprobacionCredencialDto.SoloSalida"/>.
    /// </summary>
    CarneCaducado = 4,
}

/// <summary>
/// D-N1. Solo se indica revisión pendiente cuando el índice acredita la subida para todos los niveles bloqueados.
/// Tras un corte se muestra el efecto de la reincorporación hasta validar una nueva subida.
/// </summary>
public enum EstadoRequisitoPendiente
{
    SinDocumentoValidado = 1,
    Rechazado = 2,
    Vencido = 3,
    SinFechaDeVencimiento = 4,
    EnTolerancia = 5,

    /// <summary>Solo en la proyección completa: un requisito que revela salud y no se acredita (art. 9 RGPD), sin fecha.</summary>
    NoAcreditado = 6,
    PendienteDeSubir = 7,
    PendienteDeValidar = 8,
}

/// <summary>
/// Un requisito que bloquea y no está en Apto. La revisión pendiente deriva a coordinación sin permitir la entrada.
/// En portería todos los requisitos que revelan salud se agrupan sin nombre, sujeto, estado ni fecha, salvo
/// <see cref="EsReconocimientoMedico"/>.
/// </summary>
public record RequisitoPendienteDto(
    string? Requisito,
    SujetoDelRequisitoInbound? SujetoDelRequisito,
    EstadoRequisitoPendiente? Estado,
    DateOnly? FechaVencimiento,
    bool ConsulteACoordinacion)
{
    /// <summary>
    /// Solo en portería, con <see cref="ResultadoComprobacionCredencial.NoAutorizado"/> y donde está encendido
    /// (<see cref="DisponibilidadReconocimientoMedicoEnPorteria"/>): falta el reconocimiento médico. La pantalla lo rotula con un texto
    /// fijo; lo demás va vacío, igual para cualquier causa.
    /// </summary>
    public bool EsReconocimientoMedico { get; init; }
}

/// <summary>
/// La respuesta de <see cref="ComprobarCredencialQuery"/>. Con <see cref="ResultadoComprobacionCredencial.CredencialNoValida"/>, siempre
/// <see cref="NoValida"/> (ningún campo distingue un caso de otro), salvo la de <see cref="SoloSalidaDe"/>. Con
/// <see cref="ResultadoComprobacionCredencial.CarneCaducado"/>, siempre <see cref="Caducado"/>.
/// </summary>
/// <param name="DocumentoIdentidad">En la proyección de portería, el DNI parcial (<see cref="DniParcialAptosHoy"/>).</param>
/// <param name="FechaMaxima">Último día del pase autorizado en el Centro, limitado por contrato y QR. Nulo en tolerancia: ninguno de
/// los dos dice hasta cuándo puede entrar.</param>
/// <param name="TrabajadorId">Solo en la proyección completa.</param>
/// <param name="ContratoAccesoId">Solo en la proyección completa: el contrato de donde sale el estado.</param>
/// <param name="SoloSalida">Solo se puede registrar la salida del Trabajador con entrada abierta en este Centro de baja
/// o con una credencial que ya no vale para entrar. En este último caso la entrada debe ser de esa misma credencial.
/// Va con <see cref="ResultadoComprobacionCredencial.CredencialNoValida"/> y
/// solo con la referencia de esa entrada, el nombre y el DNI parcial de la credencial (el mismo de la proyección de portería, también para el Gestor CAE),
/// para que la portería compruebe que quien sale es el titular de la entrada que se va a cerrar (decisión del 2026-12-05);
/// ningún otro dato.</param>
/// <param name="RequiereReemision">La credencial ya no permite entrar. La portería no recibe el motivo.</param>
public record ComprobacionCredencialDto(
    ResultadoComprobacionCredencial Resultado,
    bool ProyeccionCompleta,
    string? Nombre,
    string? DocumentoIdentidad,
    Guid? EmpresaContratistaId,
    string? EmpresaContratista,
    DateOnly? FechaMaxima,
    IReadOnlyList<RequisitoPendienteDto> RequisitosPendientes,
    Guid? TrabajadorId = null,
    Guid? ContratoAccesoId = null,
    bool SoloSalida = false,
    bool RequiereReemision = false)
{
    /// <summary>
    /// Último día posible según el QR y el contrato que ampara la entrada actual. No anticipa aptitud futura
    /// ni expone vencimientos médicos. Nulo en tolerancia. Se vuelve a comprobar cada entrada.
    /// </summary>
    public DateOnly? LimiteContractualDelPase { get; init; }

    /// <summary>Caducidad firmada para el Centro, independiente del límite del pase.</summary>
    public DateOnly? CaducidadQr { get; init; }

    /// <summary>
    /// Puede entrar por un contrato y tiene otro en el Centro sin completar. No dice cuál ni qué falta: podría ser un requisito
    /// que revela salud. Es informativo, no cambia el resultado.
    /// </summary>
    public bool OtroContratoSinCompletar { get; init; }

    /// <summary>Hay vínculo con un contrato suspendido del Centro. No acredita asignación ni explica por sí solo la denegación.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool HayContratoSuspendido { get; init; }

    /// <summary>
    /// Hora de la entrada abierta que esta credencial puede cerrar en este Centro. Null: la portería no ofrece la salida, salvo con
    /// <see cref="SoloSalida"/>, que la ofrece sin esta hora. Null no significa que la persona no esté dentro: su entrada puede ser
    /// de otra credencial que esta no puede cerrar.
    /// </summary>
    public DateTime? DentroDesdeUtc { get; init; }

    /// <summary>
    /// La entrada abierta que esta credencial puede cerrar; también con <see cref="SoloSalida"/>. <see cref="Registrar.RegistrarSalidaCommand"/>
    /// la repite para cerrar la entrada comprobada y no otra posterior. No se pinta. Null: no hay salida que ofrecer.
    /// </summary>
    public Guid? EntradaAbiertaId { get; init; }

    public static ComprobacionCredencialDto NoValida { get; } =
        new(ResultadoComprobacionCredencial.CredencialNoValida, false, null, null, null, null, null, []);

    /// <summary>El carné auténtico cuya fecha ha vencido, sin ningún dato del Trabajador ni la fecha.</summary>
    public static ComprobacionCredencialDto Caducado { get; } =
        new(ResultadoComprobacionCredencial.CarneCaducado, false, null, null, null, null, null, []);

    /// <summary>
    /// El Trabajador con entrada abierta en el Centro que solo puede salir (<see cref="SoloSalida"/>). El documento
    /// sale siempre enmascarado con <see cref="DniParcialAptosHoy"/>, el mismo DNI parcial que la proyección de portería.
    /// </summary>
    public static ComprobacionCredencialDto SoloSalidaDe(string nombre, string? documentoIdentidad, Guid entradaAbiertaId) =>
        new(ResultadoComprobacionCredencial.CredencialNoValida, false, nombre, DniParcialAptosHoy.Enmascarar(documentoIdentidad),
            null, null, null, [], SoloSalida: true)
        { EntradaAbiertaId = entradaAbiertaId };
}

/// <summary>
/// Comprueba en el Centro la credencial QR de un Trabajador (AF-05b del plan de control de acceso físico). Comprobar no es
/// registrar (O6): no escribe en la bitácora ni cambia la credencial; registrar la entrada es AF-06. Solo deja la traza de la
/// comprobación (O0-1, decisión del 2026-11-25, <see cref="Domain.Auditoria.RegistroAuditoria.AccionCredencialComprobada"/>): una
/// fila de auditoría por comprobación admitida (con capacidad y en un Centro que se puede operar), sea cual sea su resultado,
/// con el Centro, el resultado (y la marca de solo salida cuando la ofrece), la hora y quién comprobó, sin el token ni ningún
/// dato del Trabajador.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ComprobarCredencialQuery(string? Token, Guid CentroId) : IRequest<Result<ComprobacionCredencialDto>>;

/// <summary>
/// <para>
/// <b>Autorización.</b> Primero <see cref="CapacidadInbound.ControlarAcceso"/>. Con <see cref="CapacidadInbound.ValidarInbound"/> (el
/// Gestor CAE) la proyección completa, si el Centro está en su alcance; sin ella (el rol «Control de acceso»), la proyección de
/// portería y solo en un Centro que el Gestor CAE le asignó (<see cref="UsuarioControlAccesoCentro"/>). Sin capacidad, con un Centro
/// fuera de alcance o no asignado, la misma denegación, antes de mirar el token. Tras la baja del Centro solo se admite
/// la comprobación que ofrece cerrar una entrada abierta del Trabajador. Las demás se deniegan sin traza.
/// </para>
/// <para>
/// <b>Credencial en un Centro vigente.</b> La firma la verifica <see cref="IFirmanteCredencialAcceso"/>; después se lee la credencial por su id en el
/// Tenant TCE activo, de la base y sin seguimiento (RLS y filtro de Tenant: la de otro Tenant TCE no se encuentra; una revocada
/// desde otra sesión se ve revocada aunque el contexto del circuito ya la tuviera) y vale solo Emitida, con la serie vigente y
/// con este Centro en el token y su fecha máxima sin vencer (<see cref="CredencialVerificada.Admite"/>). Si la credencial ya
/// no vale para entrar pero el token cubre este Centro y hay una entrada abierta aquí con esa misma credencial, se devuelve
/// <see cref="ComprobacionCredencialDto.SoloSalidaDe"/>. Sin esa entrada, si solo ha vencido la fecha del código auténtico,
/// se devuelve <see cref="ComprobacionCredencialDto.Caducado"/>. En los demás casos se devuelve <see cref="ComprobacionCredencialDto.NoValida"/>.
/// La firma alterada, el <c>kid</c> desconocido y la credencial de otro Tenant TCE siguen dando
/// <see cref="ComprobacionCredencialDto.NoValida"/>, haya o no entrada abierta.
/// </para>
/// <para>
/// <b>Veredicto.</b> El de <see cref="EvaluadorAptitudInbound"/>, el mismo cálculo que «Aptos hoy», recalculado en cada lectura
/// (P-3) y leído sin seguimiento. Sin evidencia Aceptada, participación vigente o asignación individual confirmada y vigente del mismo
/// Trabajador y Tenant TEC de la credencial en un contrato que cuente hoy en el Centro, el veredicto es No autorizado,
/// sin requisitos. Portería conserva el nombre y documento emitidos. Si el documento ya no coincide o falta una ficha
/// vigente del Trabajador, se deniega la entrada sin distinguir ambos casos. Se permite cerrar la entrada abierta.
/// </para>
/// <para>
/// <b>Alcance.</b> La proyección completa evalúa con la cartera del Gestor CAE, como «Aptos hoy». La portería no tiene cartera (su
/// alcance de datos es ninguno): la acota el Centro asignado, y entran todos los contratos que cuentan en ese Centro del Tenant TCE
/// (<see cref="AlcanceEvaluacionAptitud.CentroAsignadoALaPorteria"/>). Hueco declarado: si la cartera del Gestor CAE no ve el
/// Cliente empresarial de un contrato del Centro, ese contrato no entra en su evaluación (ni su estado, ni su «No apto», ni las
/// exigencias de su Cliente empresarial) y los dos veredictos pueden divergir en ambas direcciones: el de la proyección completa
/// puede ser más favorable o menos favorable que el de la portería (por ejemplo, No autorizado frente a Autorizado si falta el apto
/// de ese contrato, o Autorizado frente a No autorizado o Autorizado en tolerancia si falta su «No
/// apto»). Hoy el supuesto no se da, porque el contrato nace con el Cliente empresarial del Centro y los Centros visibles salen de
/// los Clientes visibles.
/// </para>
/// <para>
/// <b>Proyecciones (D-1).</b> La portería ve nombre, DNI parcial, Empresa contratista (la de la participación vigente que da el estado y los
/// pendientes), fecha máxima, resultado y los requisitos pendientes con su estado y fecha; los que revelan salud (art. 9 RGPD) salen
/// en una sola entrada genérica al final, sin nombre, sujeto, estado ni fecha. A quien puede entrar le añade si tiene otro contrato
/// sin completar, sin decir cuál ni qué falta. Si no está autorizado y falta el reconocimiento médico, donde está encendido sale
/// además que falta, sin la causa (decisión del 2026-12-24). La proyección completa
/// lleva además el documento entero, el Trabajador, el contrato y el nombre de los requisitos de salud, con
/// <see cref="EstadoRequisitoPendiente.NoAcreditado"/> y sin fecha.
/// </para>
/// <para>
/// <b>Entrada abierta (decisión del 2026-12-24).</b> Con una credencial que vale en un Centro vigente, las dos proyecciones llevan
/// además la hora de la entrada abierta que esa credencial puede cerrar (<see cref="ComprobacionCredencialDto.DentroDesdeUtc"/>) y su referencia (<see cref="ComprobacionCredencialDto.EntradaAbiertaId"/>),
/// esté o no autorizado a entrar, con la misma regla que el registro de la salida
/// (<see cref="CredencialComprobada.PuedeCerrarEntradaAsync"/>). Es una lectura sin cerrojo: <see cref="Registrar.RegistrarSalidaCommand"/>
/// lo vuelve a comprobar. Con <see cref="ComprobacionCredencialDto.SoloSalida"/> va la referencia sin la hora; sin validez, ninguna de las dos.
/// </para>
/// </summary>
public class ComprobarCredencialQueryHandler(
    IFirmanteCredencialAcceso firmante,
    ICredencialAccesoRepository credenciales,
    IUsuarioControlAccesoCentroRepository centrosAsignados,
    IContratosAccesoQueryContext contratosContext,
    IEvidenciasInboundQueryContext evidenciasContext,
    IPlantillasRequisitosQueryContext plantillasContext,
    ITiposDocumentoQueryContext tiposContext,
    IEmpresasQueryContext empresasContext,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUser,
    IAutorizacionInbound autorizacionInbound,
    IActorAuditoria actorAuditoria,
    IRegistroAccesoDatoSensibleRepository trazas,
    ILectorUltimoRegistroAcceso registros,
    IPendientesValidacionInboundQueryContext indice,
    IVeredictosInboundQueryContext veredictos,
    TimeProvider? reloj = null,
    DisponibilidadReconocimientoMedicoEnPorteria? reconocimientoMedico = null)
    : IRequestHandler<ComprobarCredencialQuery, Result<ComprobacionCredencialDto>>
{
    public async Task<Result<ComprobacionCredencialDto>> Handle(ComprobarCredencialQuery request, CancellationToken cancellationToken)
    {
        var fuente = reloj ?? TimeProvider.System;
        var corte = fuente.GetUtcNow().UtcDateTime;
        var resultado = await ComprobarAsync(request, corte, cancellationToken);
        // El QR, la participación y la aptitud dependen del día de Madrid. Si la lectura cruza
        // medianoche, volver a resolver también la salida y auditar únicamente la respuesta final.
        if (resultado.EsExitoso)
        {
            var fin = fuente.GetUtcNow().UtcDateTime;
            if (DiaDeNegocio.De(fin) != DiaDeNegocio.De(corte))
            {
                corte = fin;
                resultado = await ComprobarAsync(request, corte, cancellationToken);
                if (resultado.EsExitoso && DiaDeNegocio.De(fuente.GetUtcNow().UtcDateTime) != DiaDeNegocio.De(fin))
                    return RepetirEscaneo();
            }
        }
        // Sin capacidad, con un Centro fuera de alcance o no asignado, no hay traza: la denegación no escribe nada.
        if (resultado.EsExitoso)
        {
            await DejarTrazaAsync(request.CentroId, resultado.Valor, cancellationToken);
            // Una comprobación ya auditada no se repite a espaldas de la portería.
            if (DiaDeNegocio.De(fuente.GetUtcNow().UtcDateTime) != DiaDeNegocio.De(corte))
                return RepetirEscaneo();
        }
        return resultado;

        static Result<ComprobacionCredencialDto> RepetirEscaneo() => Result.Fallo<ComprobacionCredencialDto>(Error.Crear(
            "Credencial.FechaInestable", "Ha cambiado la fecha durante la comprobación. Vuelve a escanear el pase."));
    }

    /// <summary>
    /// La fila de esta comprobación (O0-1: una por comprobación): el Centro, el resultado, la hora y quién comprobó (Actor real
    /// y Usuario simulado, como cualquier fila de auditoría). Con <see cref="ComprobacionCredencialDto.SoloSalida"/>, además la
    /// marca <c>"SoloSalida":true</c>: esa comprobación mostró el nombre y el DNI parcial y ofreció la salida, y sin la marca
    /// la fila sería igual que la de una credencial que no vale y no mostró nada. Ni el token, ni la credencial, ni el
    /// Trabajador (tampoco su DNI parcial): la fila sola no
    /// nombra a la persona comprobada, aunque por el Centro y la hora se pueda cruzar con la entrada que se registre después
    /// (aviso al DPD de la decisión). La guarda el repositorio de las lecturas auditadas, que falla cerrado si el contexto
    /// tiene cambios ajenos pendientes.
    /// </summary>
    private async Task DejarTrazaAsync(Guid centroId, ComprobacionCredencialDto comprobacion, CancellationToken cancellationToken)
    {
        var actor = await actorAuditoria.ObtenerAsync();
        var resultado = comprobacion.Resultado.ToString();
        // La marca solo aparece cuando es cierta: las demás filas siguen siendo {"Resultado":"..."}, como antes de O0-3b.
        var datosDespues = comprobacion.SoloSalida
            ? JsonSerializer.Serialize(new { Resultado = resultado, SoloSalida = true })
            : JsonSerializer.Serialize(new { Resultado = resultado });
        var traza = new RegistroAuditoria(
            RegistroAuditoria.EntidadTipoComprobacionCredencial,
            centroId,
            RegistroAuditoria.AccionCredencialComprobada,
            datosAntes: null,
            datosDespues: datosDespues,
            usuarioId: actor.UsuarioSimuladoId ?? actor.ActorRealUsuarioId,
            tipoActor: (TipoActorAuditoria)actor.ResolverTipoActor(),
            actorRealUsuarioId: actor.ActorRealUsuarioId,
            viaAcceso: (TipoViaAccesoAuditoria)actor.Via,
            viaAccesoId: actor.ViaAccesoId);
        await trazas.GuardarAsync(traza, cancellationToken);
    }

    private async Task<Result<ComprobacionCredencialDto>> ComprobarAsync(
        ComprobarCredencialQuery request, DateTime corte, CancellationToken cancellationToken)
    {
        // Como en RegistrarSalidaCommand, la credencial vigente puede cerrar la entrada del Trabajador aunque se haya
        // reemitido. Si ya no vale, solo puede cerrar su propia entrada. Tras la baja del Centro solo se ofrece la salida.
        var comprobador = new ComprobadorCredencialEnCentro(
            firmante, credenciales, centrosAsignados, contratosContext, evidenciasContext, plantillasContext, tiposContext,
            alcanceDatos, currentUser, autorizacionInbound);
        if (await comprobador.ProyeccionAutorizadaAsync(request.CentroId, cancellationToken) is not { } completa)
            return Result.Fallo<ComprobacionCredencialDto>(AutorizacionInboundErrores.SinCapacidad);

        var deBaja = !await centrosAsignados.CentroVigenteAsync(request.CentroId, cancellationToken);
        if (deBaja && !(await centrosAsignados.CentrosDeBajaConEntradasAbiertasAsync([request.CentroId], cancellationToken))
                .ContainsKey(request.CentroId))
            return Result.Fallo<ComprobacionCredencialDto>(AutorizacionInboundErrores.SinCapacidad);

        if (await comprobador.ComprobarParaSalidaAsync(request.Token, request.CentroId, completa, DiaDeNegocio.De(corte), cancellationToken, deBaja)
            is not { } comprobada)
            return Denegar();

        if (deBaja || comprobada.SoloSalida)
        {
            var c = comprobada.Credencial;
            return await EntradaQuePuedeCerrarAsync(comprobada, request.CentroId, cancellationToken) is { } entrada
                ? Result.Exito(ComprobacionCredencialDto.SoloSalidaDe(c.SujetoNombre, c.SujetoDocumentoIdentidad, entrada.Id))
                : comprobada.SoloFallaLaFecha && !deBaja ? Result.Exito(ComprobacionCredencialDto.Caducado) : Denegar();
        }

        Result<ComprobacionCredencialDto> Denegar() => deBaja
            ? Result.Fallo<ComprobacionCredencialDto>(AutorizacionInboundErrores.SinCapacidad)
            : Result.Exito(ComprobacionCredencialDto.NoValida);

        var (credencial, fechaMaxima, aptitud) = (comprobada.Credencial, comprobada.FechaMaxima, comprobada.Aptitud);
        var documento = completa ? credencial.SujetoDocumentoIdentidad : DniParcialAptosHoy.Enmascarar(credencial.SujetoDocumentoIdentidad);
        if (aptitud is null)
        {
            var abiertaSinAptitud = await EntradaQuePuedeCerrarAsync(comprobada, request.CentroId, cancellationToken);
            return Result.Exito(new ComprobacionCredencialDto(
                ResultadoComprobacionCredencial.NoAutorizado, completa, credencial.SujetoNombre, documento, null, null, null, [],
                completa ? credencial.TrabajadorOrigenId : null, RequiereReemision: comprobada.RequiereReemision)
            {
                CaducidadQr = fechaMaxima,
                HayContratoSuspendido = !comprobada.RequiereReemision
                    && await HaySuspensionAsync(credencial, request.CentroId, DiaDeNegocio.De(corte), completa, cancellationToken),
                DentroDesdeUtc = abiertaSinAptitud?.OcurridoEnUtc,
                EntradaAbiertaId = abiertaSinAptitud?.Id
            });
        }

        // La Empresa contratista es la de la participación vigente que da el estado y los pendientes, en las dos proyecciones.
        var empresaId = aptitud.Dto.EmpresaContratistaId;
        var empresa = await empresasContext.Empresas
            .Where(e => e.Id == empresaId)
            .Select(e => e.RazonSocial)
            .FirstOrDefaultAsync(cancellationToken);

        var pendientes = await DistinguirSubidasAsync(comprobada, aptitud.Pendientes, corte, cancellationToken);
        var abierta = await EntradaQuePuedeCerrarAsync(comprobada, request.CentroId, cancellationToken);
        return Result.Exito(new ComprobacionCredencialDto(
            comprobada.Resultado, completa, credencial.SujetoNombre, documento, empresaId, empresa, comprobada.LimiteContractualDelPase,
            completa
                ? Completos(pendientes)
                : DePorteria(pendientes, comprobada.Resultado == ResultadoComprobacionCredencial.NoAutorizado
                    && reconocimientoMedico?.Disponible == true),
            completa ? credencial.TrabajadorOrigenId : null,
            completa ? aptitud.Dto.ContratoAccesoId : null)
        {
            LimiteContractualDelPase = comprobada.LimiteContractualDelPase,
            OtroContratoSinCompletar = comprobada.OtroContratoSinCompletar,
            CaducidadQr = fechaMaxima,
            DentroDesdeUtc = abierta?.OcurridoEnUtc,
            EntradaAbiertaId = abierta?.Id
        });
    }

    /// <summary>
    /// La última fila del Trabajador en el Centro si es una entrada abierta que esta credencial puede cerrar; si no, null.
    /// Se lee después de evaluar la aptitud, para que sea lo más reciente posible.
    /// </summary>
    private async Task<RegistroAcceso?> EntradaQuePuedeCerrarAsync(
        CredencialComprobada comprobada, Guid centroId, CancellationToken cancellationToken)
    {
        var ultimo = await registros.UltimoDelTrabajadorEnCentroAsync(
            centroId, comprobada.Credencial.TenantOrigenId, comprobada.Credencial.TrabajadorOrigenId, cancellationToken);
        return await comprobada.PuedeCerrarEntradaAsync(registros, ultimo, bloquear: false, cancellationToken)
            ? ultimo
            : null;
    }

    // Solo se llama tras comprobar la credencial vigente y la autoridad para este Centro.
    // Una ausencia en la lectura de asignaciones activas no demuestra una suspensión.
    private async Task<bool> HaySuspensionAsync(CredencialAcceso credencial, Guid centro, DateOnly dia, bool completa, CancellationToken ct)
    {
        var candidatos = contratosContext.ContratosAcceso.AsNoTracking().Where(c => c.CentroId == centro && !c.EstaEliminado
            && c.Estado == EstadoContratoAcceso.Suspendido && c.FechaCierreReal == null
            && c.FechaInicio <= dia && (c.FechaFin == null || c.FechaFin >= dia));
        if (completa)
            candidatos = await ContratoAccesoAutorizacion.VisiblesAsync(candidatos, alcanceDatos, ct);

        var vinculados = SujetoAcreditable.EvidenciasAceptadasDelTrabajador(
            evidenciasContext, credencial.TenantOrigenId, credencial.TrabajadorOrigenId)
            .Where(e => e.SujetoDocumentoIdentidad == credencial.SujetoDocumentoIdentidad)
            .Select(e => e.ContratoAccesoId);
        var contratos = await candidatos.Where(c => vinculados.Contains(c.Id)).Include(c => c.Participaciones).ToListAsync(ct);
        return contratos.Any(c => c.ParticipacionVigenteDe(credencial.TenantOrigenId, dia) is not null);
    }

    private async Task<IReadOnlyList<RequisitoPendienteEvaluado>> DistinguirSubidasAsync(
        CredencialComprobada comprobada, IReadOnlyList<RequisitoPendienteEvaluado> pendientes, DateTime corte, CancellationToken ct)
    {
        if (comprobada.Resultado != ResultadoComprobacionCredencial.NoAutorizado
            || comprobada.ParticipacionDelIndice is not { } participacion || comprobada.RequiereReemision)
            return pendientes;

        var tipos = pendientes.Where(p => !p.RevelaSalud).SelectMany(p => p.TiposPorNivelBloqueado)
            .SelectMany(n => n).Distinct().ToArray();
        if (tipos.Length == 0)
            return pendientes;

        // Reconciliar hasta la segunda lectura incluye los veredictos aplicados mientras se calculaba
        // la aptitud. Solo cuentan subidas ya indexadas al escanear y con el mismo vínculo vigente.
        var lectura = (reloj ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        if (lectura < corte || DiaDeNegocio.De(lectura) != DiaDeNegocio.De(corte))
            return pendientes;
        var trabajador = comprobada.Credencial.TrabajadorOrigenId;
        var vinculo = contratosContext.ContratosAcceso.Where(c => c.Id == participacion.ContratoAccesoId
            && c.Version == comprobada.VersionContrato && c.TenantContratistaId == comprobada.Credencial.TenantOrigenId
            && c.Participaciones.Any(a => a.Id == participacion.Id && a.Version == participacion.Version
                && a.TenantContratistaId == comprobada.Credencial.TenantOrigenId && !a.EstaEliminado));
        var filas = await PendientesSinVeredicto.AlCorte(indice.PendientesValidacionInbound.AsNoTracking(),
                contratosContext.ContratosAcceso, evidenciasContext.EvidenciasInbound, veredictos.VeredictosInbound, lectura)
            .Where(p => p.ContratoAccesoId == participacion.ContratoAccesoId && p.TipoDocumentoId != null && p.IndexadoEnUtc <= corte
                && vinculo.Any(c => c.TenantId == p.TenantId)
                && tipos.Contains(p.TipoDocumentoId.Value) && (p.TrabajadorOrigenId == null || p.TrabajadorOrigenId == trabajador)
                && p.SubidoEnUtc != null && p.SubidoEnUtc <= p.IndexadoEnUtc)
            .Select(p => new { p.TrabajadorOrigenId, Tipo = p.TipoDocumentoId!.Value, p.SubidoEnUtc }).ToListAsync(ct);
        var subidos = filas.Where(f => participacion.AdmiteSubida(f.SubidoEnUtc))
            .Select(f => (f.TrabajadorOrigenId, f.Tipo)).ToHashSet();
        return pendientes.Select(p =>
        {
            Guid? sujeto = p.Sujeto == SujetoDelRequisitoInbound.Trabajador ? trabajador : null;
            return !p.RevelaSalud && p.TiposPorNivelBloqueado.Count > 0
                && p.TiposPorNivelBloqueado.All(n => n.Any(t => subidos.Contains((sujeto, t))))
                ? p with { PendienteDeValidar = true } : p;
        }).ToArray();
    }

    /// <summary>
    /// D-1: los requisitos con su estado; los que revelan salud, en una sola entrada genérica (ni cuántos son, ni cuál, ni su estado),
    /// siempre al final: en el lugar del primero, su posición en el orden por nombre delataría cuál es. Con
    /// <paramref name="nombrarReconocimiento"/>, el reconocimiento médico sale en su propia entrada, la última, sin nada más que
    /// eso (decisión del 2026-12-24); lo que revele salud sin ser con certeza ese requisito sigue en la genérica.
    /// </summary>
    private static List<RequisitoPendienteDto> DePorteria(
        IReadOnlyList<RequisitoPendienteEvaluado> pendientes, bool nombrarReconocimiento)
    {
        bool SeNombra(RequisitoPendienteEvaluado p) =>
            nombrarReconocimiento && p.EsReconocimientoMedico && p.Estado == EstadoAptitudInbound.NoApto;

        var lista = pendientes
            .Where(p => !p.RevelaSalud)
            .Select(p => new RequisitoPendienteDto(p.Nombre, p.Sujeto, Estado(p), p.Vencimiento, p.PendienteDeValidar))
            .ToList();
        if (pendientes.Any(p => p.RevelaSalud && !SeNombra(p)))
            lista.Add(new RequisitoPendienteDto(null, null, null, null, ConsulteACoordinacion: true));
        if (pendientes.Any(p => p.RevelaSalud && SeNombra(p)))
            lista.Add(new RequisitoPendienteDto(null, null, null, null, ConsulteACoordinacion: false) { EsReconocimientoMedico = true });
        return lista;
    }

    private static List<RequisitoPendienteDto> Completos(IReadOnlyList<RequisitoPendienteEvaluado> pendientes) =>
        pendientes
            .Select(p => new RequisitoPendienteDto(
                p.Nombre, p.Sujeto, p.RevelaSalud ? EstadoRequisitoPendiente.NoAcreditado : Estado(p),
                p.RevelaSalud ? null : p.Vencimiento, p.PendienteDeValidar))
            .ToList();

    private static EstadoRequisitoPendiente Estado(RequisitoPendienteEvaluado pendiente) =>
        pendiente.PendienteDeValidar ? EstadoRequisitoPendiente.PendienteDeValidar :
        pendiente.Estado == EstadoAptitudInbound.EnTolerancia
            ? EstadoRequisitoPendiente.EnTolerancia
            : pendiente.Causa switch
            {
                CausaNoAptitudInbound.Rechazado => EstadoRequisitoPendiente.Rechazado,
                CausaNoAptitudInbound.PendienteDeSubir => EstadoRequisitoPendiente.PendienteDeSubir,
                CausaNoAptitudInbound.Vencido => EstadoRequisitoPendiente.Vencido,
                CausaNoAptitudInbound.SinFechaDeVencimiento => EstadoRequisitoPendiente.SinFechaDeVencimiento,
                CausaNoAptitudInbound.SinDocumentoValidado when pendiente.HayRechazada => EstadoRequisitoPendiente.Rechazado,
                CausaNoAptitudInbound.SinDocumentoValidado => EstadoRequisitoPendiente.SinDocumentoValidado,
                _ => EstadoRequisitoPendiente.NoAcreditado,
            };
}
