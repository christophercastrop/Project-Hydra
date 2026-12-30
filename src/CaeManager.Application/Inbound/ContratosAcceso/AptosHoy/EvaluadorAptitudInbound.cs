using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;

/// <summary>
/// La aptitud de un Trabajador en el Centro, antes de proyectarla por rol. <paramref name="Dto"/> lleva todos los campos (la
/// proyección completa, sin la cita del contrato del «No apto» ajeno) y <see cref="AptoHoyDto.EmpresasContratistaIds"/> rellenos.
/// </summary>
/// <param name="ContratoOrigenAjenoId">El contrato cuyo «No apto» ajeno provoca el estado de la fila; nulo si procede de lo propio.</param>
/// <param name="ContratoMasReciente">El contrato más reciente que cuenta y donde sale el Trabajador (cita de la proyección restringida).</param>
/// <param name="IdentidadMasReciente">La evidencia Aceptada más reciente de ese contrato, de donde salen nombre y documento.</param>
/// <param name="Pendientes">
/// Todos los requisitos que bloquean y no están en Apto en la evaluación que da el estado de la fila (la del contrato escogido), en
/// el orden de la evaluación: primero los de la Empresa contratista. Los que revelan salud ya van con la causa
/// <see cref="CausaNoAptitudInbound.NoAcreditado"/> y sin fecha, como el requisito citado en <paramref name="Dto"/>.
/// </param>
/// <param name="RequiereReemision">El documento de la credencial Emitida no coincide o falta una ficha vigente del Trabajador.</param>
internal sealed record AptitudTrabajadorEvaluada(
    AptoHoyDto Dto, Guid? ContratoOrigenAjenoId, ContratoAcceso ContratoMasReciente, IEvidenciaValorable IdentidadMasReciente,
    IReadOnlyList<RequisitoPendienteEvaluado> Pendientes, bool RequiereReemision = false);

/// <summary>
/// Un requisito que bloquea y no está en Apto (AF-05b, decisión D-1). Sin contenido clínico: en uno que revela salud la causa es
/// siempre <see cref="CausaNoAptitudInbound.NoAcreditado"/> y <paramref name="Vencimiento"/> es nulo.
/// </summary>
/// <param name="HayRechazada">
/// Con <see cref="CausaNoAptitudInbound.SinDocumentoValidado"/>, si el sujeto tiene alguna evidencia de ese tipo rechazada en el
/// Tenant TCE. Falso en uno que revela salud.
/// </param>
internal sealed record RequisitoPendienteEvaluado(
    string Nombre, SujetoDelRequisitoInbound Sujeto, EstadoAptitudInbound Estado, CausaNoAptitudInbound? Causa,
    DateOnly? Vencimiento, bool RevelaSalud, bool HayRechazada)
{
    internal IReadOnlyList<IReadOnlySet<Guid>> TiposPorNivelBloqueado { get; init; } = [];
    internal bool PendienteDeValidar { get; init; }

    /// <inheritdoc cref="RequisitoExigido.EsReconocimientoMedico"/>
    internal bool EsReconocimientoMedico { get; init; }
}

/// <summary>El resultado de evaluar el Centro: un Trabajador por entrada y lo necesario para citar su contrato.</summary>
internal sealed record EvaluacionAptitudCentro(
    IReadOnlyList<AptitudTrabajadorEvaluada> Trabajadores,
    IReadOnlyDictionary<Guid, ContratoAcceso> ContratosPorId,
    IReadOnlyDictionary<(Guid Trabajador, Guid Contrato), IEvidenciaValorable> Identidades,
    IReadOnlyDictionary<(Guid Trabajador, Guid Contrato), Guid> EmpresasContratistas)
{
    internal IReadOnlySet<(Guid Trabajador, Guid Empresa)>? BloqueosEnPrevision { get; init; }
    internal IReadOnlyDictionary<CotejoPermiso, ResultadoSimulacionPermiso> DocumentosPermisos { get; init; }
        = new Dictionary<CotejoPermiso, ResultadoSimulacionPermiso>();
    internal IReadOnlySet<(Guid TenantTec, Guid Trabajador, Guid Contrato)> Reemisiones { get; init; }
        = new HashSet<(Guid, Guid, Guid)>();
    /// <summary>Los contratos donde al Trabajador le falta un requisito que revela salud. Solo lo usa la previsión.</summary>
    internal IReadOnlySet<(Guid Trabajador, Guid Contrato)> FaltasDeSalud { get; init; } = new HashSet<(Guid, Guid)>();
    /// <summary>El estado en cada contrato donde el Trabajador tiene identidad propia. Para entrar basta el mejor; para trabajar, el suyo.</summary>
    internal IReadOnlyDictionary<(Guid Trabajador, Guid Contrato), EstadoAptitudInbound> EstadosPorContrato { get; init; }
        = new Dictionary<(Guid Trabajador, Guid Contrato), EstadoAptitudInbound>();
    /// <summary>Los contratos que cuentan hoy donde al Trabajador le falta algo que bloquea, tenga o no identidad propia en ellos.</summary>
    internal IReadOnlySet<(Guid TenantTec, Guid Trabajador, Guid Contrato)> SinCompletar { get; init; }
        = new HashSet<(Guid, Guid, Guid)>();

    internal bool TieneOtroSinCompletar(Guid tenantTec, Guid trabajador, Guid contratoId) =>
        SinCompletar.Any(s => s.TenantTec == tenantTec && s.Trabajador == trabajador && s.Contrato != contratoId);

    // Una identidad tomada de otro contrato sirve para mostrar un bloqueo, nunca para acreditar este trabajo. Tampoco basta con que
    // pueda entrar por otro contrato: el permiso exige estar Apto en el suyo.
    internal bool AcreditaParaPermiso(Guid centro, Guid trabajador, Guid contratoId, Guid participacionId,
        Guid empresaContratistaId, DateOnly dia) =>
        ContratosPorId.TryGetValue(contratoId, out var contrato) && contrato.CentroId == centro
        && Identidades.TryGetValue((trabajador, contratoId), out var identidad)
        && identidad.ContratoAccesoId == contratoId && identidad.TrabajadorOrigenId == trabajador
        && contrato.ParticipacionVigenteDe(identidad.TenantOrigenId, dia) is { } participacion
        && participacion.Id == participacionId && participacion.EmpresaContratistaId == empresaContratistaId
        && !Reemisiones.Contains((identidad.TenantOrigenId, trabajador, contratoId))
        && EstadosPorContrato.TryGetValue((trabajador, contratoId), out var estado) && estado == EstadoAptitudInbound.Apto
        && Trabajadores.Any(t => t.Dto.TrabajadorId == trabajador && t.Dto.Estado != EstadoAptitudInbound.NoApto);

    public static EvaluacionAptitudCentro Vacia { get; } = new(
        [], new Dictionary<Guid, ContratoAcceso>(), new Dictionary<(Guid Trabajador, Guid Contrato), IEvidenciaValorable>(),
        new Dictionary<(Guid Trabajador, Guid Contrato), Guid>());
}

/// <summary>Qué alcance acota los contratos que entran en la evaluación.</summary>
internal enum AlcanceEvaluacionAptitud
{
    /// <summary>
    /// El del actor: Centro visible y contratos cuyo Cliente empresarial deja ver su Asignación de Cartera («Aptos hoy» y la
    /// proyección completa de la comprobación de credencial).
    /// </summary>
    CarteraDelActor = 0,

    /// <summary>
    /// El Centro asignado a la portería (AF-01: el rol Control de acceso solo opera en los Centros que le asigna el Gestor CAE y su
    /// alcance de cartera es ninguno). Entran todos los contratos del Centro en el Tenant actual, sin filtro de cartera. Solo lo
    /// usa la comprobación de credencial después de comprobar <see cref="CapacidadInbound.ControlarAcceso"/> y que el Centro está
    /// asignado al usuario; la proyección de portería no lleva contrato, documento ni Cliente empresarial.
    /// </summary>
    CentroAsignadoALaPorteria = 1
}

/// <summary>
/// La evaluación de aptitud de los Trabajadores de un Centro hoy, extraída de <see cref="ObtenerAptosHoyDelCentroQueryHandler"/>
/// (refactor sin cambio de reglas ni de DTO) para que la comprobación de credencial use exactamente el mismo cálculo. La regla, los
/// huecos declarados y la proyección por rol están documentados en el handler; aquí no se decide nada nuevo. Lo que se exige a
/// cada sujeto y su valor salen de <see cref="ValoradorRequisitoInbound"/>, que desde B-15 resuelve por capas
/// (<see cref="ResolucionRequisitosPorCapas"/>: las capas que alcanzan a cada contrato, que son Centro, exigencias de su Cliente
/// empresarial, sus Actividades y sus riesgos Validados; el país de la Empresa contratista y los ajustes del contrato; un
/// requisito por tipo de documento aunque lo pidan varias capas, «Cubre N niveles» con el peor nivel, sin los niveles con
/// «No aplica» vigente y aceptando las equivalencias) y lo comparte con el informe de cumplimiento.
///
/// <para>
/// <b>No autoriza la capacidad.</b> Quien lo llama exige antes su capacidad y decide la proyección: «Aptos hoy» pide
/// <see cref="CapacidadInbound.LeerInbound"/>, y la comprobación de credencial (AF-05b) <see cref="CapacidadInbound.ControlarAcceso"/>
/// con el Centro asignado a la portería; la proyección completa pide en los dos <see cref="CapacidadInbound.ValidarInbound"/>. Este servicio devuelve datos completos,
/// con requisito, causa y fecha, que no deben salir tal cual a un rol sin esa capacidad. Por defecto aplica el alcance del actor (lado de
/// gestión, Centro visible y contratos que su Asignación de Cartera deja ver) y da vacío sin decir cuál falla; con
/// <see cref="AlcanceEvaluacionAptitud.CentroAsignadoALaPorteria"/> solo el lado de gestión, porque el Centro asignado lo comprobó el llamador.
/// Es <c>internal</c> y no se registra en DI a propósito: ningún componente de la capa web debe poder inyectarlo y saltarse la puerta de un handler.
/// Quien lo use desde otra feature lee plantillas, tipos, contratos y evidencias de ContratosAcceso: debe declarar esa dependencia entre
/// features como lo hace el ratchet de fronteras para los handlers.
/// </para>
/// </summary>
internal sealed class EvaluadorAptitudInbound(
    IContratosAccesoQueryContext contratosContext,
    IEvidenciasInboundQueryContext evidenciasContext,
    IPlantillasRequisitosQueryContext plantillasContext,
    ITiposDocumentoQueryContext tiposContext,
    IAlcanceDatosService alcanceDatos)
{
    /// <param name="centroId">El Centro.</param>
    /// <param name="trabajadorId">
    /// Si se indica, solo se evalúa a ese Trabajador (el de <c>TrabajadorOrigenId</c> de sus evidencias); su resultado es el mismo
    /// que con toda la lista. Si no tiene evidencia Aceptada en un contrato que cuenta del Centro, no sale (hueco 1 del handler).
    /// </param>
    /// <param name="alcance">Qué acota los contratos; por defecto, la cartera del actor.</param>
    /// <param name="dia">
    /// El día de negocio en que se evalúa; por defecto, hoy. La portería pasa el del instante con el que fecha el registro, para
    /// que la credencial, los contratos y la aptitud se miren el mismo día que queda en la fila.
    /// </param>
    public async Task<EvaluacionAptitudCentro> EvaluarAsync(
        Guid centroId, Guid? trabajadorId, CancellationToken cancellationToken,
        AlcanceEvaluacionAptitud alcance = AlcanceEvaluacionAptitud.CarteraDelActor, DateOnly? dia = null,
        IReadOnlyCollection<CotejoPermiso>? permisos = null)
    {
        var hoy = dia ?? DiaDeNegocio.Hoy();
        var evaluar = await PrepararAsync(centroId, trabajadorId, cancellationToken, alcance, hoy, prevision: false, permisos);
        return evaluar(hoy);
    }

    /// <summary>Foto de los vínculos actuales para previsión. Solo hoy incluye los requisitos de salud.</summary>
    internal Task<Func<DateOnly, EvaluacionAptitudCentro>> PrepararPrevisionAsync(
        Guid centroId, DateOnly hoy, CancellationToken ct) =>
        PrepararAsync(centroId, null, ct, AlcanceEvaluacionAptitud.CarteraDelActor, hoy, prevision: true);

    private async Task<Func<DateOnly, EvaluacionAptitudCentro>> PrepararAsync(
        Guid centroId, Guid? trabajadorId, CancellationToken cancellationToken,
        AlcanceEvaluacionAptitud alcance, DateOnly hoy, bool prevision, IReadOnlyCollection<CotejoPermiso>? permisos = null)
    {
        if (!await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return _ => EvaluacionAptitudCentro.Vacia;
        var porCartera = alcance == AlcanceEvaluacionAptitud.CarteraDelActor;
        if (porCartera)
        {
            var centrosVisibles = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);
            if (centrosVisibles is not null && !centrosVisibles.Contains(centroId))
                return _ => EvaluacionAptitudCentro.Vacia;
        }

        // Todo se lee sin seguimiento: el DbContext es el del circuito y vive mucho, y una entidad ya rastreada no se refresca. Con
        // seguimiento, un rechazo, una suspensión o un tipo reclasificado como salud desde otra sesión no se verían (P-3: el
        // veredicto se recalcula en cada lectura, también en la portería).
        // IN-44, parte 2c1: cuentan solo los contratos con alguna participación vigente y vinculada (ver el valorador).
        var candidatos = await ValoradorRequisitoInbound.ContratosQueCuentanAsync(contratosContext, centroId, hoy, cancellationToken);

        var contratos = new List<ContratoAcceso>();
        foreach (var contrato in candidatos)
        {
            if (!porCartera || await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken))
                contratos.Add(contrato);
        }

        if (contratos.Count == 0)
            return _ => EvaluacionAptitudCentro.Vacia;

        // Con filtro, solo las evidencias de ese Trabajador y las de la Empresa contratista (sin Trabajador): las de otros
        // Trabajadores no entran en su evaluación, así que el resultado es el de la lista completa.
        var contratoIds = contratos.Select(c => c.Id).ToList();
        var evidenciasDelCentro = await EvidenciaValorable.LeerAsync(evidenciasContext.EvidenciasInbound.AsNoTracking()
            .Where(e => contratoIds.Contains(e.ContratoAccesoId))
            .Where(e => trabajadorId == null || e.TrabajadorOrigenId == null || e.TrabajadorOrigenId == trabajadorId),
            evidenciasContext.PendientesDeIdentidad, cancellationToken);

        // Decisión del 2026-11-17 (P3, revisión del revisor-puente, punto 2): un «No apto» se lee también de los contratos del
        // Centro que no cuentan, con el mismo contexto, el mismo Tenant y la misma RLS, y solo de los que el actor ve (la regla
        // completa vive en ValoradorRequisitoInbound, que comparte con el informe de cumplimiento). Los de los contratos
        // visibles del Centro, cuenten o no, se suman como ajenos a cada contrato.
        var conclusionesDelCentro = await ValoradorRequisitoInbound.ConclusionesDelCentroAsync(
            contratosContext, evidenciasContext, centroId, candidatos, evidenciasDelCentro, trabajadorId,
            contrato => porCartera
                ? ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken)
                : Task.FromResult(true),
            cancellationToken);

        var reemisiones = new HashSet<(Guid TenantTec, Guid Trabajador, Guid Contrato)>();
        var confirmados = await ValoradorRequisitoInbound.ConfirmadosDeAptitudAsync(
            contratosContext, contratos, evidenciasDelCentro, trabajadorId, hoy, cancellationToken, reemisiones);

        // B-15b: lo que se exige a cada sujeto se resuelve por contrato en el valorador (la misma resolución que cuenta el informe
        // de cumplimiento): las capas que alcanzan al contrato (plantilla del Centro, exigencias de su Cliente empresarial y
        // plantillas de sus Actividades y de sus riesgos Validados), el país del contrato para SePideA, los ajustes «Modificar» e
        // «Incluir», los «No aplica» y las equivalencias.
        var exigenciasEn = await ValoradorRequisitoInbound.PrepararExigenciasAsync(
            contratosContext, plantillasContext, tiposContext, centroId, contratos, prevision ? null : hoy, ignorarInicioDelContrato: false,
            cancellationToken, noAptos: conclusionesDelCentro.SelectMany(g => g).Where(ValoradorRequisitoInbound.EsNoApto).ToList(),
            evidenciasDelLote: trabajadorId.HasValue ? evidenciasDelCentro : null,
            sujetos: confirmados.Asignados.SelectMany(g => g.Select(id => (g.Key.Contrato, id))));

        var porContrato = confirmados.Evidencias.ToLookup(e => e.ContratoAccesoId);
        IReadOnlySet<(Guid Trabajador, Guid Contrato)>? faltasDeSalud = null;
        return dia =>
        {
            // La proyección no mira los requisitos de salud. Un contrato al que hoy ya le falta uno no puede dar el relevo a otro.
            if (prevision && dia != hoy)
                faltasDeSalud ??= Evaluar(hoy).FaltasDeSalud;
            return Evaluar(dia);
        };
        EvaluacionAptitudCentro Evaluar(DateOnly dia) => EvaluarDia(
            contratos, dia, exigenciasEn(dia), porContrato, confirmados.Asignados, conclusionesDelCentro, reemisiones,
            prevision && dia != hoy ? hoy : null, cancellationToken, permisos, faltasDeSalud);
    }

    /// <param name="asignados">
    /// Los Trabajadores con asignación confirmada y vigente por Tenant TEC y contrato, tengan o no evidencias en él.
    /// </param>
    internal static EvaluacionAptitudCentro EvaluarDia(
        IReadOnlyList<ContratoAcceso> actuales, DateOnly hoy, ExigenciasDelCentro exigencias,
        ILookup<Guid, IEvidenciaValorable> evidencias, ILookup<(Guid TenantTec, Guid Contrato), Guid> asignados,
        ILookup<Guid, IEvidenciaValorable> conclusionesDelCentro,
        HashSet<(Guid TenantTec, Guid Trabajador, Guid Contrato)> reemisiones, DateOnly? inicioPrevision, CancellationToken ct,
        IReadOnlyCollection<CotejoPermiso>? permisos = null, IReadOnlySet<(Guid Trabajador, Guid Contrato)>? faltasDeSaludAlInicio = null)
    {
        var cotejos = permisos?.Distinct().ToLookup(p => (p.ContratoId, p.ParticipacionId, p.TrabajadorId));
        var resultados = new Dictionary<CotejoPermiso, ResultadoSimulacionPermiso>();
        var proyectando = inicioPrevision.HasValue;
        var contratos = proyectando ? actuales.Where(c => c.VigenteEn(hoy)).ToList() : actuales;
        List<RequisitoValorado> Valorar(IReadOnlyList<RequisitoExigido> pedidos, List<IEvidenciaValorable> documentos,
            SujetoDelRequisitoInbound sujeto, ParticipacionContratoAcceso participacion, IReadOnlySet<Guid>? ajenas = null,
            IReadOnlyCollection<IEvidenciaValorable>? conclusiones = null)
        {
            if (proyectando)
                pedidos = pedidos.Where(p => !p.ReservadoEnPrevision(documentos)).ToList();
            return ValoradorRequisitoInbound.Evaluar(pedidos, documentos, hoy, sujeto, ajenas, participacion, conclusiones: conclusiones);
        }

        var filas = new Dictionary<Guid, FilaInterna>();
        HashSet<(Guid Trabajador, Guid Empresa)>? bloqueos = proyectando ? [] : null;
        var contratosPorId = contratos.ToDictionary(c => c.Id);
        var identidades = new Dictionary<(Guid Trabajador, Guid Contrato), IEvidenciaValorable>();
        var estadosPorContrato = new Dictionary<(Guid Trabajador, Guid Contrato), EstadoAptitudInbound>();
        var faltasDeSalud = new HashSet<(Guid Trabajador, Guid Contrato)>();
        var sinCompletar = new HashSet<(Guid TenantTec, Guid Trabajador, Guid Contrato)>();
        // Lo que es de la persona y no de un contrato: no lo levanta estar en regla en otro.
        var bloqueosPersonales = new Dictionary<Guid, FilaInterna>();
        var empresasCitadas = new Dictionary<(Guid Trabajador, Guid Contrato), Guid>();
        var empresasPorTrabajador = new Dictionary<Guid, List<Guid>>();
        // Los contratos van del más reciente al más antiguo: el primero en el que sale un Trabajador es el más reciente que cuenta.
        // La proyección restringida cita ese contrato y su evidencia Aceptada más reciente.
        var masRecientePorTrabajador = new Dictionary<Guid, (ContratoAcceso Contrato, IEvidenciaValorable Identidad)>();
        var contratosSinIdentidad = new List<(Guid Trabajador, Guid Origen, ContratoAcceso Contrato, Guid Empresa, List<RequisitoValorado> Requisitos)>();
        // Quien no tiene ninguna Aceptada en el Centro no da fila: no hace falta valorar sus asignaciones sin evidencias.
        var acreditados = actuales.SelectMany(c => evidencias[c.Id])
            .Where(e => e.TrabajadorOrigenId is not null && EvidenciasInboundProyeccion.EstaAceptada(e))
            .Select(e => (e.TenantOrigenId, Trabajador: e.TrabajadorOrigenId!.Value)).ToHashSet();
        foreach (var contrato in contratos)
        {
            ct.ThrowIfCancellationRequested();
            // Solo las capas que alcanzan a este contrato (CA-1, en el valorador): las exigencias de otro Cliente empresarial con
            // contrato en el mismo Centro no lo alcanzan.
            var exigidosEmpresa = exigencias.De(contrato, EntidadRequisito.Empresa, null);
            // Cada Tenant TEC cuenta en el contrato por su participación vigente (IN-44, D1 y D3). Las evidencias de un Tenant TEC
            // que no la tiene hoy (retirada, anulada, sin empezar, o más de una: no se elige) no dan fila ni acreditan nada aquí,
            // aunque otra participación del contrato siga activa. Los requisitos de Empresa se evalúan con las de su Tenant TEC, y
            // la Empresa contratista que se cita es la de esa participación.
            var delContrato = evidencias[contrato.Id].ToLookup(e => e.TenantOrigenId);
            var tenantsTec = delContrato.Select(g => g.Key)
                .Union(contrato.Participaciones.Select(p => p.TenantContratistaId).OfType<Guid>());
            foreach (var tenantTec in tenantsTec)
            {
                if (contrato.ParticipacionVigenteDe(tenantTec, hoy) is not { } participacion
                    || inicioPrevision is { } inicio && contrato.ParticipacionVigenteDe(tenantTec, inicio)?.Id != participacion.Id)
                    continue;

                var porTrabajadorDelTec = delContrato[tenantTec].Where(e => e.TrabajadorOrigenId is not null)
                    .ToLookup(e => e.TrabajadorOrigenId!.Value);
                // El asignado sin ninguna evidencia en este contrato también se valora: le falta todo lo que se pide aquí.
                var trabajadoresDelTec = porTrabajadorDelTec.Select(g => g.Key)
                    .Union(asignados[(tenantTec, contrato.Id)].Where(t => acreditados.Contains((tenantTec, t)))).ToList();
                if (trabajadoresDelTec.Count == 0)
                    continue;

                var evaluadasEmpresa = Valorar(exigidosEmpresa, delContrato[tenantTec].Where(e => e.TrabajadorOrigenId is null).ToList(),
                    SujetoDelRequisitoInbound.EmpresaContratista, participacion);

                foreach (var trabajador in trabajadoresDelTec)
                {
                    var propias = porTrabajadorDelTec[trabajador].ToList();
                    // Solo una Aceptada identifica al Trabajador en este contrato. Las rechazadas siguen en la valoración
                    // de los requisitos para distinguir el rechazo de la falta de documento. Un «No apto» en corrección se elige el
                    // último: solo sirve para mostrar el bloqueo.
                    var identidad = propias.Where(EvidenciasInboundProyeccion.EstaAceptada)
                        .OrderBy(e => e.EnCorreccion).ThenByDescending(e => e.ValidadaEnUtc).ThenBy(e => e.Id).FirstOrDefault();
                    // Los «No apto» Aceptados de los demás contratos visibles del Centro (cuenten o no) se suman a lo propio; nunca una
                    // acreditación positiva. Los del propio contrato ya están en `propias`.
                    // Los «Apto» de otros contratos solo levantan un «No apto»: van aparte y no acreditan aquí.
                    var conclusiones = conclusionesDelCentro[trabajador].ToList();
                    var ajenas = conclusiones.Where(e => e.ContratoAccesoId != contrato.Id && ValoradorRequisitoInbound.EsNoApto(e)).ToList();
                    var evaluadas = evaluadasEmpresa.Concat(
                        Valorar(exigencias.De(contrato, EntidadRequisito.Trabajador, trabajador), propias.Concat(ajenas).ToList(),
                            SujetoDelRequisitoInbound.Trabajador, participacion, ajenas.Select(e => e.Id).ToHashSet(), conclusiones)).ToList();
                    if (identidad is not null)
                    {
                        if (evaluadas.Any(e => e.PorNoAptoVigente))
                            AnotarBloqueoPersonal(trabajador, identidad, contrato, participacion.EmpresaContratistaId, evaluadas);
                        AnotarNoAptoSinExigirlo(trabajador, identidad, contrato, participacion.EmpresaContratistaId);
                    }
                    // Si la única evidencia es un «No apto» en corrección que ya no bloquea, es una rechazada más: no identifica.
                    if (identidad is null || identidad.EnCorreccion && !bloqueosPersonales.ContainsKey(trabajador))
                    {
                        // La pertenencia no debe delatar una tolerancia. Solo se mostrará si otro contrato
                        // del mismo Tenant TEC acredita la identidad del Trabajador en el Centro.
                        contratosSinIdentidad.Add((trabajador, tenantTec, contrato, participacion.EmpresaContratistaId, evaluadas));
                        continue;
                    }
                    identidades[(trabajador, contrato.Id)] = identidad;
                    if (!proyectando && cotejos is not null && !reemisiones.Contains((identidad.TenantOrigenId, trabajador, contrato.Id)))
                        foreach (var permiso in cotejos[(contrato.Id, participacion.Id, trabajador)])
                            if (permiso.Seleccion.Valida)
                                resultados[permiso] = permiso.Evaluar(exigencias, participacion, propias, hoy);
                    empresasCitadas[(trabajador, contrato.Id)] = participacion.EmpresaContratistaId;
                    var fila = Resumir(trabajador, identidad, contrato, participacion.EmpresaContratistaId, evaluadas, hoy);
                    estadosPorContrato[(trabajador, contrato.Id)] = fila.Dto.Estado;
                    if (evaluadas.Any(e => e.RevelaSalud && e.Resultado.Estado == EstadoAptitudInbound.NoApto))
                        faltasDeSalud.Add((trabajador, contrato.Id));
                    if (fila.Dto.Estado == EstadoAptitudInbound.NoApto)
                    {
                        sinCompletar.Add((tenantTec, trabajador, contrato.Id));
                        bloqueos?.Add((trabajador, participacion.EmpresaContratistaId));
                    }
                    else if (faltasDeSaludAlInicio?.Contains((trabajador, contrato.Id)) == true)
                        fila = fila with { Dto = fila.Dto with { Estado = EstadoAptitudInbound.NoApto } };

                    // Decisión del 2026-12-26 (sustituye a P3, punto 4, del 2026-11-17): con varios contratos en el Centro basta con
                    // estar en regla en uno. Cada contrato se valora entero por separado: nunca se suman requisitos de dos. Con el
                    // mismo estado gana la fila cuyo estado procede de las evidencias propias de su contrato (no de un «No apto»
                    // ajeno); si no hay ninguna así, o hay varias, se queda la primera (la más reciente).
                    if (!filas.TryGetValue(trabajador, out var previa)
                        || fila.Dto.Estado < previa.Dto.Estado
                        || (fila.Dto.Estado == previa.Dto.Estado && previa.ContratoOrigenAjenoId is not null && fila.ContratoOrigenAjenoId is null))
                        filas[trabajador] = fila;
                    if (!empresasPorTrabajador.TryGetValue(trabajador, out var empresas))
                        empresasPorTrabajador[trabajador] = empresas = [];
                    if (!empresas.Contains(participacion.EmpresaContratistaId))
                        empresas.Add(participacion.EmpresaContratistaId);
                    masRecientePorTrabajador.TryAdd(trabajador, (contrato, identidad));
                }
            }
        }

        // La fila solo cita lo que bloquea a la persona: lo demás que falte en ese contrato no le impide entrar por otro. Entre
        // varios, el que procede de lo propio de su contrato; si no, el primero (el más reciente).
        void AnotarBloqueoPersonal(Guid trabajador, IEvidenciaValorable identidad, ContratoAcceso contrato, Guid empresa, List<RequisitoValorado> valorados)
        {
            var fila = Resumir(trabajador, identidad, contrato, empresa, valorados.Where(e => e.PorNoAptoVigente).ToList(), hoy);
            if (!bloqueosPersonales.TryGetValue(trabajador, out var previo)
                || previo.ContratoOrigenAjenoId is not null && fila.ContratoOrigenAjenoId is null)
                bloqueosPersonales[trabajador] = fila;
        }

        // El «No apto» de la persona cuenta aunque este contrato no pida el certificado, salvo que otro de los que cuentan para ella
        // lo tenga en «No aplica»: ese contrato ya decidió que no lo necesita, y uno que no lo pide no lo contradice (Q12). Como los demás requisitos de salud, solo se
        // mira en el primer día de una previsión, y desde él vale para los siguientes.
        void AnotarNoAptoSinExigirlo(Guid trabajador, IEvidenciaValorable identidad, ContratoAcceso contrato, Guid empresa)
        {
            if (proyectando)
                return;
            var conclusiones = conclusionesDelCentro[trabajador].ToList();
            if (conclusiones
                    .Where(e => ValoradorRequisitoInbound.EsNoApto(e) && e.TenantOrigenId == identidad.TenantOrigenId
                        && exigencias.BloqueaSinExigirlo(contrato, trabajador, e, conclusiones)
                        && !contratos.Any(c => asignados[(e.TenantOrigenId, c.Id)].Contains(trabajador)
                            && c.ParticipacionVigenteDe(e.TenantOrigenId, hoy) is not null && exigencias.ExentoDe(c, trabajador, e)))
                    .OrderBy(e => e.ContratoAccesoId != contrato.Id).ThenBy(e => e.Id)
                    .FirstOrDefault() is not { } noApto)
                return;
            faltasDeSalud.Add((trabajador, contrato.Id));
            AnotarBloqueoPersonal(trabajador, identidad, contrato, empresa,
            [
                new RequisitoValorado(
                    exigencias.Tipo(noApto.TipoDocumentoId)?.Nombre ?? "Requisito sin nombre", SujetoDelRequisitoInbound.Trabajador,
                    new ResultadoRequisito(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.NoAcreditado, null,
                        noApto.ContratoAccesoId == contrato.Id ? null : noApto.ContratoAccesoId),
                    RevelaSalud: true, HayRechazada: false)
                { PorNoAptoVigente = true },
            ]);
        }

        foreach (var bloqueo in contratosSinIdentidad)
        {
            // Aunque ese día ya no quede ningún contrato que acredite su identidad, aquí lo que falta son documentos.
            if (bloqueo.Requisitos.Any(e => e.Resultado.Estado == EstadoAptitudInbound.NoApto))
            {
                sinCompletar.Add((bloqueo.Origen, bloqueo.Trabajador, bloqueo.Contrato.Id));
                bloqueos?.Add((bloqueo.Trabajador, bloqueo.Empresa));
            }
            if (!masRecientePorTrabajador.TryGetValue(bloqueo.Trabajador, out var acreditada)
                || acreditada.Identidad.TenantOrigenId != bloqueo.Origen)
                continue;

            // Sin una Aceptada propia, este contrato no acredita a nadie: solo puede aportar un bloqueo de la persona.
            if (bloqueo.Requisitos.Any(e => e.PorNoAptoVigente))
                AnotarBloqueoPersonal(bloqueo.Trabajador, acreditada.Identidad, bloqueo.Contrato, bloqueo.Empresa, bloqueo.Requisitos);
            AnotarNoAptoSinExigirlo(bloqueo.Trabajador, acreditada.Identidad, bloqueo.Contrato, bloqueo.Empresa);

            identidades[(bloqueo.Trabajador, bloqueo.Contrato.Id)] = acreditada.Identidad;
            empresasCitadas[(bloqueo.Trabajador, bloqueo.Contrato.Id)] = bloqueo.Empresa;
            if (!empresasPorTrabajador[bloqueo.Trabajador].Contains(bloqueo.Empresa))
                empresasPorTrabajador[bloqueo.Trabajador].Add(bloqueo.Empresa);
        }

        foreach (var (trabajador, fila) in bloqueosPersonales)
            if (filas[trabajador].Dto.Estado != EstadoAptitudInbound.NoApto)
                filas[trabajador] = fila;

        var trabajadores = filas.Select(par =>
        {
            var reciente = masRecientePorTrabajador[par.Key];
            var dto = par.Value.Dto with { EmpresasContratistaIds = empresasPorTrabajador[par.Key] };
            var reemitir = reemisiones.Contains((reciente.Identidad.TenantOrigenId, par.Key, dto.ContratoAccesoId));
            if (reemitir && dto.Estado != EstadoAptitudInbound.NoApto)
                dto = dto with
                {
                    Estado = EstadoAptitudInbound.NoApto,
                    Causa = CausaNoAptitudInbound.RequiereReemision,
                    Requisito = null,
                    SujetoDelRequisito = null,
                    FechaVencimiento = null,
                };
            return new AptitudTrabajadorEvaluada(dto, par.Value.ContratoOrigenAjenoId, reciente.Contrato, reciente.Identidad,
                par.Value.Pendientes, reemitir);
        }).ToList();
        return new EvaluacionAptitudCentro(trabajadores, contratosPorId, identidades, empresasCitadas)
        {
            BloqueosEnPrevision = bloqueos,
            DocumentosPermisos = resultados,
            Reemisiones = reemisiones,
            EstadosPorContrato = estadosPorContrato,
            FaltasDeSalud = faltasDeSalud,
            SinCompletar = sinCompletar,
        };
    }

    private static FilaInterna Resumir(
        Guid trabajadorId, IEvidenciaValorable identidad, ContratoAcceso contrato, Guid empresaContratistaId,
        IReadOnlyList<RequisitoValorado> evaluadas, DateOnly hoy)
    {
        // Las evaluaciones de la Empresa contratista van primero en la lista: lo que deja fuera a todos (D3) se cita antes que
        // lo propio del Trabajador.
        var peor = evaluadas.Where(e => e.Resultado.Estado == EstadoAptitudInbound.NoApto).Select(e => (RequisitoValorado?)e).FirstOrDefault()
                   ?? evaluadas.Where(e => e.Resultado.Estado == EstadoAptitudInbound.EnTolerancia).Select(e => (RequisitoValorado?)e).FirstOrDefault();

        var estado = peor?.Resultado.Estado ?? EstadoAptitudInbound.Apto;
        var proximo = evaluadas
            .Select(e => e.Resultado.Vencimiento)
            .Where(v => v is { } dia && dia >= hoy)
            .Min();

        // Art. 9 RGPD: en un requisito que revela salud, sin documento, vencido, sin fecha o «No apto» salen igual (una sola
        // causa y sin fecha), para que la causa no delate la conclusión médica.
        var ocultaCausa = estado == EstadoAptitudInbound.NoApto && peor!.RevelaSalud;
        var causa = estado != EstadoAptitudInbound.NoApto ? null
            : ocultaCausa ? CausaNoAptitudInbound.NoAcreditado : peor!.CausaParaMostrar;
        var fecha = peor is null ? proximo : ocultaCausa ? null : peor.Resultado.Vencimiento;

        // El estado de la fila depende de un «No apto» ajeno solo si todo lo que lo fija lo cumple (si otro requisito, o la
        // Empresa contratista, ya lo deja en ese estado por lo propio del contrato, procede de lo propio).
        var origenAjeno = peor is not null && evaluadas.Where(e => e.Resultado.Estado == estado).All(e => e.Resultado.ContratoAjenoId is not null)
            ? peor.Resultado.ContratoAjenoId
            : null;

        // D-1 (AF-05b): todos los que no están en Apto, con la misma regla del art. 9 que el citado: en uno que revela salud, una
        // sola causa y sin fecha.
        var pendientes = evaluadas
            .Where(e => e.Resultado.Estado != EstadoAptitudInbound.Apto)
            .Select(e => new RequisitoPendienteEvaluado(
                e.Nombre, e.Sujeto, e.Resultado.Estado,
                e.RevelaSalud ? CausaNoAptitudInbound.NoAcreditado : e.CausaParaMostrar,
                e.RevelaSalud ? null : e.Resultado.Vencimiento,
                e.RevelaSalud, e.HayRechazada)
            {
                TiposPorNivelBloqueado = e.TiposPorNivelBloqueado,
                EsReconocimientoMedico = e.EsReconocimientoMedico,
                PendienteDeValidar = e.HayRevalidacionPendiente && e.TiposPorNivelBloqueado.Count == 0
            })
            .ToList();

        return new FilaInterna(
            new AptoHoyDto(
                trabajadorId, identidad.SujetoNombre, identidad.SujetoDocumentoIdentidad, contrato.Id, empresaContratistaId,
                contrato.Tipo, estado,
                peor?.Nombre, peor?.Sujeto, causa, fecha),
            origenAjeno, pendientes);
    }

    /// <summary>
    /// La fila de un contrato, antes de escoger la del Trabajador. <paramref name="ContratoOrigenAjenoId"/> (dato privado de la
    /// query, no sale en el DTO) es el contrato cuyo «No apto» ajeno provoca el estado de la fila; nulo si procede de lo propio.
    /// </summary>
    private sealed record FilaInterna(
        AptoHoyDto Dto, Guid? ContratoOrigenAjenoId, IReadOnlyList<RequisitoPendienteEvaluado> Pendientes);
}
