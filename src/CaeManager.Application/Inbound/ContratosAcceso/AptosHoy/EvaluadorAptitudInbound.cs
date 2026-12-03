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
/// <param name="IdentidadMasReciente">La evidencia más reciente de ese contrato, de donde salen nombre y documento.</param>
/// <param name="Pendientes">
/// Todos los requisitos que bloquean y no están en Apto en la evaluación que da el estado de la fila (la del contrato escogido), en
/// el orden de la evaluación: primero los de la Empresa contratista. Los que revelan salud ya van con la causa
/// <see cref="CausaNoAptitudInbound.NoAcreditado"/> y sin fecha, como el requisito citado en <paramref name="Dto"/>.
/// </param>
internal sealed record AptitudTrabajadorEvaluada(
    AptoHoyDto Dto, Guid? ContratoOrigenAjenoId, ContratoAcceso ContratoMasReciente, EvidenciaInbound IdentidadMasReciente,
    IReadOnlyList<RequisitoPendienteEvaluado> Pendientes);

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
    DateOnly? Vencimiento, bool RevelaSalud, bool HayRechazada);

/// <summary>El resultado de evaluar el Centro: un Trabajador por entrada y lo necesario para citar su contrato.</summary>
internal sealed record EvaluacionAptitudCentro(
    IReadOnlyList<AptitudTrabajadorEvaluada> Trabajadores,
    IReadOnlyDictionary<Guid, ContratoAcceso> ContratosPorId,
    IReadOnlyDictionary<(Guid Trabajador, Guid Contrato), EvidenciaInbound> Identidades)
{
    public static EvaluacionAptitudCentro Vacia { get; } = new(
        [], new Dictionary<Guid, ContratoAcceso>(), new Dictionary<(Guid Trabajador, Guid Contrato), EvidenciaInbound>());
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
/// huecos declarados y la proyección por rol están documentados en el handler. Desde B-15, lo que se exige a cada sujeto de cada
/// contrato sale de <see cref="ResolucionRequisitosPorCapas"/> con las capas que alcanzan a ese contrato (Centro, exigencias de su
/// Cliente empresarial, sus Actividades y sus riesgos Validados), el país de la Empresa contratista y los ajustes del contrato: un
/// requisito por tipo de documento aunque lo pidan varias capas («Cubre N niveles», manda el nivel que peor está), sin los niveles
/// con «No aplica» vigente y aceptando las equivalencias.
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
    /// que con toda la lista. Si no tiene evidencia en un contrato que cuenta del Centro, no sale (hueco 1 del handler).
    /// </param>
    /// <param name="alcance">Qué acota los contratos; por defecto, la cartera del actor.</param>
    public async Task<EvaluacionAptitudCentro> EvaluarAsync(
        Guid centroId, Guid? trabajadorId, CancellationToken cancellationToken,
        AlcanceEvaluacionAptitud alcance = AlcanceEvaluacionAptitud.CarteraDelActor)
    {
        if (!await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return EvaluacionAptitudCentro.Vacia;
        var porCartera = alcance == AlcanceEvaluacionAptitud.CarteraDelActor;
        if (porCartera)
        {
            var centrosVisibles = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);
            if (centrosVisibles is not null && !centrosVisibles.Contains(centroId))
                return EvaluacionAptitudCentro.Vacia;
        }

        // Todo se lee sin seguimiento: el DbContext es el del circuito y vive mucho, y una entidad ya rastreada no se refresca. Con
        // seguimiento, un rechazo, una suspensión o un tipo reclasificado como salud desde otra sesión no se verían (P-3: el
        // veredicto se recalcula en cada lectura, también en la portería).
        var hoy = DiaDeNegocio.Hoy();
        var candidatos = await contratosContext.ContratosAcceso.AsNoTracking()
            .Where(c => c.CentroId == centroId && c.Estado == EstadoContratoAcceso.Activo && c.TenantContratistaId != null)
            .Where(ContratoAcceso.EstaVigenteEn(hoy))
            .OrderByDescending(c => c.FechaInicio).ThenBy(c => c.Id)
            .ToListAsync(cancellationToken);

        var contratos = new List<ContratoAcceso>();
        foreach (var contrato in candidatos)
        {
            if (!porCartera || await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken))
                contratos.Add(contrato);
        }

        if (contratos.Count == 0)
            return EvaluacionAptitudCentro.Vacia;

        // Con filtro, solo las evidencias de ese Trabajador y las de la Empresa contratista (sin Trabajador): las de otros
        // Trabajadores no entran en su evaluación, así que el resultado es el de la lista completa.
        var contratoIds = contratos.Select(c => c.Id).ToList();
        var evidencias = await evidenciasContext.EvidenciasInbound.AsNoTracking()
            .Where(e => contratoIds.Contains(e.ContratoAccesoId))
            .Where(e => trabajadorId == null || e.TrabajadorOrigenId == null || e.TrabajadorOrigenId == trabajadorId)
            .ToListAsync(cancellationToken);

        // Decisión del 2026-11-17 (P3, revisión del revisor-puente, punto 2): un «No apto» se lee también de los contratos del
        // Centro que no cuentan (Suspendido, Finalizado, Cancelado, no vigente hoy...), con el mismo contexto, el mismo Tenant y
        // la misma RLS, y solo de los que el actor ve. De ellos no sale ninguna fila ni ninguna acreditación positiva.
        var candidatoIds = candidatos.Select(c => c.Id).ToList();
        var noCuentan = await contratosContext.ContratosAcceso.AsNoTracking()
            .Where(c => c.CentroId == centroId && !candidatoIds.Contains(c.Id))
            .ToListAsync(cancellationToken);
        var otrosIds = new List<Guid>();
        foreach (var contrato in noCuentan)
        {
            if (!porCartera || await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken))
                otrosIds.Add(contrato.Id);
        }

        var evidenciasDeOtros = otrosIds.Count == 0
            ? []
            : await evidenciasContext.EvidenciasInbound.AsNoTracking()
                .Where(e => otrosIds.Contains(e.ContratoAccesoId) && e.SoloConclusionAptitud && e.TrabajadorOrigenId != null
                    && (trabajadorId == null || e.TrabajadorOrigenId == trabajadorId))
                .ToListAsync(cancellationToken);
        // Los «No apto» Aceptados de todos los contratos visibles del Centro, cuenten o no, se suman como ajenos a cada contrato
        // (decisión del 2026-11-17, P3, ronda 7): sirven para el bloqueo y para el corte «solo acredita un apto posterior». Sin
        // los de los contratos que cuentan, un apto anterior a un «No apto» revive en otro contrato. La cita de la fila no se
        // decide aquí sino al escoger el contrato (desempate y origen ajeno, más abajo).
        var noAptosDelCentro = evidencias.Concat(evidenciasDeOtros)
            .Where(e => e.TrabajadorOrigenId is not null && EsNoApto(e) && EvidenciasInboundProyeccion.EstaAceptada(e))
            .ToLookup(e => e.TrabajadorOrigenId!.Value);

        // B-15: las capas que alcanzan a cada contrato (Centro, exigencias de su Cliente empresarial, sus Actividades y sus
        // riesgos Validados), los «No aplica» y los ajustes de los contratos y las equivalencias de esos requisitos. Se resuelven
        // por contrato y sujeto con ResolucionRequisitosPorCapas.
        var capasPorContrato = await CapasPorContratoAsync(centroId, contratos, cancellationToken);
        var requisitoIds = capasPorContrato.Values.SelectMany(c => c).Select(c => c.Requisito.Id).Distinct().ToList();
        var excepciones = requisitoIds.Count == 0
            ? []
            : await plantillasContext.ExcepcionesRequisito.AsNoTracking()
                .Where(e => contratoIds.Contains(e.ContratoAccesoId) && requisitoIds.Contains(e.RequisitoId))
                .ToListAsync(cancellationToken);
        var equivalencias = requisitoIds.Count == 0
            ? []
            : await plantillasContext.EquivalenciasDocumentales.AsNoTracking()
                .Where(e => e.Activa && requisitoIds.Contains(e.RequisitoId))
                .ToListAsync(cancellationToken);
        var ajustes = await plantillasContext.AjustesRequisitoContrato.AsNoTracking()
            .Where(a => contratoIds.Contains(a.ContratoAccesoId))
            .ToListAsync(cancellationToken);
        var tipoIds = capasPorContrato.Values.SelectMany(c => c).Select(c => c.Requisito.TipoDocumentoId)
            .Concat(equivalencias.Select(e => e.TipoDocumentoId))
            .Concat(ajustes.Where(a => a.TipoDocumentoId is not null).Select(a => a.TipoDocumentoId!.Value))
            .Distinct().ToList();
        var tipos = tipoIds.Count == 0
            ? new Dictionary<Guid, TipoDocumento>()
            : await tiposContext.TiposDocumento.AsNoTracking().Where(t => tipoIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, cancellationToken);

        // Lo que se exige a un sujeto de un contrato: un requisito por tipo de documento, con un nivel por capa que lo pide
        // («Cubre N niveles»). El modelo de contratación del Trabajador no se conoce en el Tenant TCE (vive en el Tenant TEC y
        // la evidencia no lo trae): se pasa nulo y se pide todo, que falla cerrado. Solo cuentan los niveles que bloquean con
        // los valores del contrato (un «Modificar» puede hacer que uno bloquee o deje de bloquear): uno que no bloquea no cambia
        // la aptitud aunque falte.
        List<ExigidoEfectivo> Exigidos(ContratoAcceso contrato, EntidadRequisito entidad, Guid? sujetoId) =>
            ResolucionRequisitosPorCapas.Resolver(
                    capasPorContrato[contrato.Id], contrato.Id, contrato.PaisEmpresaContratista, excepciones, equivalencias, ajustes,
                    entidad, sujetoId, null, hoy)
                .Select(r => (r.TipoDocumentoId, Niveles: r.Niveles.Where(n => n.BloqueaAcceso).ToList()))
                .Where(r => r.Niveles.Count > 0)
                .Select(r =>
                {
                    tipos.TryGetValue(r.TipoDocumentoId, out var tipo);
                    var niveles = r.Niveles
                        .Select(n => new Exigido(
                            n.Vigencias, tipo?.Nombre ?? "Requisito sin nombre",
                            // R-6 sobre el tipo de hoy, como RequisitoPlantilla.ToleranciaEfectiva.
                            tipo is not null && ReglaToleranciaRequisito.AdmiteTolerancia(tipo) ? n.ToleranciaDias : 0,
                            // Un tipo que no se encuentra se trata como si revelara salud: falla cerrado. Revela salud también
                            // si lo revela cualquier tipo que cubre el nivel.
                            n.TiposQueLoCubren.Any(id => !tipos.TryGetValue(id, out var cubre) || cubre.RevelaSalud),
                            n.TiposQueLoCubren,
                            // R-6 se decide por el tipo que acredita: la evidencia de un tipo equivalente que no admite
                            // tolerancia (o que no se encuentra) no la tiene, aunque la admita el tipo propio del requisito.
                            n.TiposQueLoCubren
                                .Where(id => id != r.TipoDocumentoId
                                             && (!tipos.TryGetValue(id, out var cubre) || !ReglaToleranciaRequisito.AdmiteTolerancia(cubre)))
                                .ToHashSet()))
                        .ToList();
                    return new ExigidoEfectivo(niveles[0].Nombre, r.TipoDocumentoId, niveles);
                })
                .OrderBy(x => x.Nombre, StringComparer.CurrentCultureIgnoreCase).ThenBy(x => x.TipoDocumentoId)
                .ToList();

        var filas = new Dictionary<Guid, FilaInterna>();
        var contratosPorId = contratos.ToDictionary(c => c.Id);
        var identidades = new Dictionary<(Guid Trabajador, Guid Contrato), EvidenciaInbound>();
        var empresasPorTrabajador = new Dictionary<Guid, List<Guid>>();
        // Los contratos van del más reciente al más antiguo: el primero en el que sale un Trabajador es el más reciente que cuenta.
        // Junto con la identidad (nombre y documento) que trae su evidencia más reciente: la proyección restringida cita ese contrato.
        var masRecientePorTrabajador = new Dictionary<Guid, (ContratoAcceso Contrato, EvidenciaInbound Identidad)>();
        foreach (var contrato in contratos)
        {
            var delContrato = evidencias.Where(e => e.ContratoAccesoId == contrato.Id).ToList();
            var evaluadasEmpresa = Evaluar(
                Exigidos(contrato, EntidadRequisito.Empresa, null),
                delContrato.Where(e => e.TrabajadorOrigenId is null).ToList(), hoy, SujetoDelRequisitoInbound.EmpresaContratista);

            foreach (var porTrabajador in delContrato.Where(e => e.TrabajadorOrigenId is not null).GroupBy(e => e.TrabajadorOrigenId!.Value))
            {
                var propias = porTrabajador.ToList();
                // Los «No apto» Aceptados de los demás contratos visibles del Centro (cuenten o no) se suman a lo propio; nunca una
                // acreditación positiva. Los del propio contrato ya están en `propias`.
                var ajenas = noAptosDelCentro[porTrabajador.Key].Where(e => e.ContratoAccesoId != contrato.Id).ToList();
                var evaluadas = evaluadasEmpresa.Concat(
                    Evaluar(Exigidos(contrato, EntidadRequisito.Trabajador, porTrabajador.Key), propias.Concat(ajenas).ToList(), hoy,
                        SujetoDelRequisitoInbound.Trabajador,
                        ajenas.Select(e => e.Id).ToHashSet())).ToList();
                var identidad = propias.OrderByDescending(e => e.ValidadaEnUtc).ThenBy(e => e.Id).First();
                identidades[(porTrabajador.Key, contrato.Id)] = identidad;
                var fila = Resumir(porTrabajador.Key, identidad, contrato, evaluadas, hoy);

                // Decisión del 2026-11-17 (P3, punto 4 y ronda 7): con varios contratos en el Centro, el Trabajador toma el estado
                // menos favorable de todos. Con el mismo estado gana la fila cuyo estado procede de las evidencias propias de su
                // contrato (no de un «No apto» ajeno); si no hay ninguna así, o hay varias, se queda la primera (la más reciente).
                if (!filas.TryGetValue(porTrabajador.Key, out var previa)
                    || fila.Dto.Estado > previa.Dto.Estado
                    || (fila.Dto.Estado == previa.Dto.Estado && previa.ContratoOrigenAjenoId is not null && fila.ContratoOrigenAjenoId is null))
                    filas[porTrabajador.Key] = fila;
                if (!empresasPorTrabajador.TryGetValue(porTrabajador.Key, out var empresas))
                    empresasPorTrabajador[porTrabajador.Key] = empresas = [];
                if (!empresas.Contains(contrato.EmpresaContratistaId))
                    empresas.Add(contrato.EmpresaContratistaId);
                masRecientePorTrabajador.TryAdd(porTrabajador.Key, (contrato, identidad));
            }
        }

        var trabajadores = filas
            .Select(par => new AptitudTrabajadorEvaluada(
                par.Value.Dto with { EmpresasContratistaIds = empresasPorTrabajador[par.Key] },
                par.Value.ContratoOrigenAjenoId,
                masRecientePorTrabajador[par.Key].Contrato,
                masRecientePorTrabajador[par.Key].Identidad,
                par.Value.Pendientes))
            .ToList();
        return new EvaluacionAptitudCentro(trabajadores, contratosPorId, identidades);
    }

    /// <summary>
    /// Los requisitos de las capas que alcanzan a cada contrato del Centro: la del Centro, las exigencias de su Cliente empresarial,
    /// las de sus Actividades (Q-5) y las de sus riesgos Validados (CA-4: uno propuesto o descartado no suma). Cada contrato recibe
    /// solo las suyas: las exigencias de otro Cliente empresarial, o las Actividades de otro contrato del mismo Centro, no le
    /// alcanzan. Se leen también los que no bloquean: un ajuste «Modificar» puede hacer que bloqueen en un contrato.
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, IReadOnlyList<RequisitoEnCapa>>> CapasPorContratoAsync(
        Guid centroId, IReadOnlyList<ContratoAcceso> contratos, CancellationToken cancellationToken)
    {
        var contratoIds = contratos.Select(c => c.Id).ToList();
        var clientesEmpresariales = contratos.Select(c => c.ClienteEmpresarialId).Distinct().ToList();
        var actividades = (await contratosContext.ActividadesContrato.AsNoTracking()
                .Where(a => contratoIds.Contains(a.ContratoAccesoId))
                .Select(a => new { a.ContratoAccesoId, a.ActividadId })
                .ToListAsync(cancellationToken))
            .ToLookup(a => a.ContratoAccesoId, a => a.ActividadId);
        var riesgos = (await contratosContext.RiesgosContrato.AsNoTracking()
                .Where(r => contratoIds.Contains(r.ContratoAccesoId) && r.Validado)
                .Select(r => new { r.ContratoAccesoId, r.RiesgoId })
                .ToListAsync(cancellationToken))
            .ToLookup(r => r.ContratoAccesoId, r => r.RiesgoId);
        var actividadIds = actividades.SelectMany(a => a).Distinct().ToList();
        var riesgoIds = riesgos.SelectMany(r => r).Distinct().ToList();

        var plantillas = await plantillasContext.PlantillasRequisitos
            .Where(p => p.Activa
                && (p.Tipo == TipoPlantillaRequisitos.DeCentro && p.CentroId == centroId
                    || p.Tipo == TipoPlantillaRequisitos.ExigenciasClienteEmpresarial
                    && p.ClienteEmpresarialId != null && clientesEmpresariales.Contains(p.ClienteEmpresarialId.Value)
                    || p.Tipo == TipoPlantillaRequisitos.PorActividad && p.ActividadId != null && actividadIds.Contains(p.ActividadId.Value)
                    || p.Tipo == TipoPlantillaRequisitos.PorRiesgo && p.RiesgoId != null && riesgoIds.Contains(p.RiesgoId.Value)))
            .Select(p => new PlantillaEnCapa(p.Id, p.Tipo, p.ClienteEmpresarialId, p.ActividadId, p.RiesgoId))
            .ToListAsync(cancellationToken);
        var requisitos = new List<RequisitoPlantilla>();
        if (plantillas.Count > 0)
        {
            var plantillaIds = plantillas.Select(p => p.Id).ToList();
            requisitos = await plantillasContext.RequisitosPlantilla
                .Where(r => plantillaIds.Contains(r.PlantillaId) && r.Activo && r.Entidad != EntidadRequisito.VehiculoOMaquina)
                .ToListAsync(cancellationToken);
        }

        var plantillaPorId = plantillas.ToDictionary(p => p.Id);
        bool Alcanza(PlantillaEnCapa p, ContratoAcceso c) => p.Tipo switch
        {
            TipoPlantillaRequisitos.DeCentro => true,
            TipoPlantillaRequisitos.ExigenciasClienteEmpresarial => p.ClienteEmpresarialId == c.ClienteEmpresarialId,
            TipoPlantillaRequisitos.PorActividad => p.ActividadId is { } actividad && actividades[c.Id].Contains(actividad),
            TipoPlantillaRequisitos.PorRiesgo => p.RiesgoId is { } riesgo && riesgos[c.Id].Contains(riesgo),
            _ => false,
        };
        return contratos.ToDictionary(
            c => c.Id,
            IReadOnlyList<RequisitoEnCapa> (c) => requisitos
                .Where(r => Alcanza(plantillaPorId[r.PlantillaId], c))
                .Select(r => new RequisitoEnCapa(r, plantillaPorId[r.PlantillaId].Tipo))
                .ToList());
    }

    /// <summary>De una plantilla, lo que decide a qué contratos alcanza.</summary>
    private sealed record PlantillaEnCapa(
        Guid Id, TipoPlantillaRequisitos Tipo, Guid? ClienteEmpresarialId, Guid? ActividadId, Guid? RiesgoId);

    /// <summary>
    /// Evalúa cada requisito efectivo con todos sus niveles y se queda con el peor («Cubre N niveles»: un solo documento, cada
    /// nivel cumplido con su propia vigencia y tolerancia, DECISION_LOG 2026-11-14; manda el más exigente, Q13). Un nivel acepta
    /// las evidencias de su tipo y de sus equivalencias.
    /// </summary>
    private static List<Evaluado> Evaluar(
        IReadOnlyList<ExigidoEfectivo> exigidos, IReadOnlyList<EvidenciaInbound> delSujeto, DateOnly hoy, SujetoDelRequisitoInbound sujeto,
        IReadOnlySet<Guid>? ajenas = null) =>
        exigidos
            .Select(efectivo =>
            {
                // Revela salud si lo revela el tipo de cualquier nivel (propio o equivalente) o cualquier evidencia que llegó como
                // solo conclusión de aptitud: la marca dice de qué clase es el documento, no qué concluye, así que no delata nada.
                // Se decide para el requisito entero, antes de evaluar: un nivel que no es de salud no puede dejarlo en tolerancia
                // ni sacarle una fecha.
                var revelaSalud = efectivo.Niveles.Any(x =>
                    x.RevelaSalud || delSujeto.Any(e => e.SoloConclusionAptitud && x.Tipos.Contains(e.TipoDocumentoId)));
                var porNivel = efectivo.Niveles
                    .Select(x =>
                    {
                        var delTipo = delSujeto.Where(e => x.Tipos.Contains(e.TipoDocumentoId)).ToList();
                        // R-6: la tolerancia nunca se aplica a la aptitud médica, tampoco cuando lo dice la marca de la evidencia y
                        // no el tipo del Tenant TCE.
                        var exigido = revelaSalud ? x with { ToleranciaDias = 0 } : x;
                        var resultado = MejorDe(
                            exigido, delTipo.Where(EvidenciasInboundProyeccion.EstaAceptada).ToList(), ajenas ?? new HashSet<Guid>(), hoy);
                        return (Resultado: resultado, HayRechazada: delTipo.Any(EvidenciasInboundProyeccion.EstaRechazada));
                    })
                    .ToList();
                // El peor nivel; a igualdad, el que vence antes.
                var peor = porNivel
                    .OrderByDescending(n => Rango(n.Resultado))
                    .ThenBy(n => n.Resultado.Vencimiento ?? DateOnly.MaxValue)
                    .First().Resultado;
                // El estado procede de un «No apto» ajeno solo si todos los niveles que lo fijan lo deben a uno ajeno: si otro
                // nivel ya lo deja igual por lo propio, procede de lo propio (la misma regla que Resumir entre requisitos).
                if (peor.ContratoAjenoId is not null
                    && porNivel.Any(n => n.Resultado.Estado == peor.Estado && n.Resultado.ContratoAjenoId is null))
                    peor = peor with { ContratoAjenoId = null };
                return new Evaluado(efectivo.Nombre, sujeto, peor, revelaSalud, !revelaSalud && porNivel.Any(n => n.HayRechazada));
            })
            .ToList();

    private static FilaInterna Resumir(
        Guid trabajadorId, EvidenciaInbound identidad, ContratoAcceso contrato, IReadOnlyList<Evaluado> evaluadas, DateOnly hoy)
    {
        // Las evaluaciones de la Empresa contratista van primero en la lista: lo que deja fuera a todos (D3) se cita antes que
        // lo propio del Trabajador.
        var peor = evaluadas.Where(e => e.Resultado.Estado == EstadoAptitudInbound.NoApto).Select(e => (Evaluado?)e).FirstOrDefault()
                   ?? evaluadas.Where(e => e.Resultado.Estado == EstadoAptitudInbound.EnTolerancia).Select(e => (Evaluado?)e).FirstOrDefault();

        var estado = peor?.Resultado.Estado ?? EstadoAptitudInbound.Apto;
        var proximo = evaluadas
            .Select(e => e.Resultado.Vencimiento)
            .Where(v => v is { } dia && dia >= hoy)
            .Min();

        // Art. 9 RGPD: en un requisito que revela salud, sin documento, vencido, sin fecha o «No apto» salen igual (una sola
        // causa y sin fecha), para que la causa no delate la conclusión médica.
        var ocultaCausa = estado == EstadoAptitudInbound.NoApto && peor!.RevelaSalud;
        var causa = estado != EstadoAptitudInbound.NoApto ? null
            : ocultaCausa ? CausaNoAptitudInbound.NoAcreditado : peor!.Resultado.Causa;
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
                e.RevelaSalud ? CausaNoAptitudInbound.NoAcreditado : e.Resultado.Causa,
                e.RevelaSalud ? null : e.Resultado.Vencimiento,
                e.RevelaSalud, e.HayRechazada))
            .ToList();

        return new FilaInterna(
            new AptoHoyDto(
                trabajadorId, identidad.SujetoNombre, identidad.SujetoDocumentoIdentidad, contrato.Id, contrato.EmpresaContratistaId,
                contrato.Tipo, estado,
                peor?.Nombre, peor?.Sujeto, causa, fecha),
            origenAjeno, pendientes);
    }

    /// <summary>
    /// El mejor resultado de un requisito con las evidencias Aceptadas del sujeto, propias y «No apto» ajenos (<paramref name="ajenas"/>,
    /// los ids de estos últimos). Si los ajenos cambian el estado respecto de evaluar solo lo propio, el resultado lleva el contrato
    /// del «No apto» ajeno que lo provoca: el que bloquea y, si no hay, el de la emisión más reciente (el que fija el corte).
    /// </summary>
    private static Resultado MejorDe(
        Exigido exigido, IReadOnlyList<EvidenciaInbound> candidatas, IReadOnlySet<Guid> ajenas, DateOnly hoy)
    {
        var conAjenas = Calcular(exigido, candidatas, hoy);
        var delTipoAjenas = candidatas.Where(e => ajenas.Contains(e.Id)).ToList();
        if (delTipoAjenas.Count == 0)
            return conAjenas;

        var soloPropias = Calcular(exigido, candidatas.Where(e => !ajenas.Contains(e.Id)).ToList(), hoy);
        if (soloPropias.Estado == conAjenas.Estado)
            return conAjenas;

        // El que bloquea (vigente) y, si ninguno bloquea, el que fija el corte (el de emisión más reciente); a igualdad, el de menor Id.
        var bloqueantes = delTipoAjenas.Where(e => EsNoAptoVigente(exigido, e, hoy)).ToList();
        var entre = bloqueantes.Count > 0 ? bloqueantes : delTipoAjenas;
        var emisionMasReciente = entre.Max(e => e.FechaEmision);
        var provoca = entre.Where(e => e.FechaEmision == emisionMasReciente).OrderBy(e => e.Id).First();
        return conAjenas with { ContratoAjenoId = provoca.ContratoAccesoId };
    }

    private static Resultado Calcular(Exigido exigido, IReadOnlyList<EvidenciaInbound> lista, DateOnly hoy)
    {
        if (lista.Count == 0)
            return new Resultado(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.SinDocumentoValidado, null);

        // Decisión del 2026-11-17 (P3, punto 2): un «No apto» transcrito, Aceptado y vigente bloquea siempre al Trabajador, aunque
        // haya otra evidencia mejor del mismo tipo (un apto anterior o posterior). Si ya caducó, deja de bloquear y compite como
        // cualquier otra evidencia (sin acreditar nada).
        if (lista.Any(e => EsNoAptoVigente(exigido, e, hoy)))
            return new Resultado(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.NoAcreditado, null);

        // Lectura que falla cerrado de la misma regla (decisión del 2026-11-17, P3, revisión, punto 1): con un «No apto»
        // Aceptado, vigente o ya caducado, solo acredita un apto emitido después de él. Un apto anterior, o emitido el mismo día,
        // no revive cuando el «No apto» caduca. La vigencia del «No apto» no cambia (D4, sin tolerancia).
        var noAptos = lista.Where(EsNoApto).ToList();
        if (noAptos.Count > 0)
        {
            var corte = noAptos.Max(e => e.FechaEmision);
            lista = lista.Where(e => EsNoApto(e) || e.FechaEmision > corte).ToList();
        }

        var resultados = lista.Select(e => Valorar(exigido, e, hoy)).ToList();

        return resultados
            .OrderBy(r => Rango(r))
            .ThenByDescending(r => r.Vencimiento ?? DateOnly.MaxValue)
            .First();
    }

    private static int Rango(Resultado r) => r.Estado switch
    {
        EstadoAptitudInbound.Apto => 0,
        EstadoAptitudInbound.EnTolerancia => 1,
        _ => r.Causa switch
        {
            CausaNoAptitudInbound.Vencido => 2,
            CausaNoAptitudInbound.SinFechaDeVencimiento => 3,
            _ => 4,
        },
    };

    private static Resultado Valorar(Exigido exigido, EvidenciaInbound evidencia, DateOnly hoy)
    {
        // Una conclusión «No apto» transcrita no acredita nada, aunque la evidencia esté Aceptada y en plazo: solo se sabe
        // que no acredita, no por qué.
        if (evidencia.SoloConclusionAptitud && evidencia.ConclusionAptitud == ConclusionAptitud.NoApto)
            return new Resultado(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.NoAcreditado, null);

        // Con varias vigencias (un N1 con un «Modificar» que solo puede endurecerlo), la que peor deja la evidencia; a igualdad,
        // la que vence antes.
        var tolerancia = exigido.TiposSinTolerancia.Contains(evidencia.TipoDocumentoId) ? 0 : exigido.ToleranciaDias;
        return exigido.Vigencias
            .Select(vigencia => ValorarCon(vigencia, tolerancia, evidencia, hoy))
            .OrderByDescending(Rango)
            .ThenBy(r => r.Vencimiento ?? DateOnly.MaxValue)
            .First();
    }

    private static Resultado ValorarCon(VigenciaNivel vigencia, int tolerancia, EvidenciaInbound evidencia, DateOnly hoy)
    {
        if (VencimientoDe(vigencia, evidencia) is not { } dia)
        {
            return vigencia.Modo == ModoVigenciaRequisito.SinVencimiento
                ? new Resultado(EstadoAptitudInbound.Apto, null, null)
                : new Resultado(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.SinFechaDeVencimiento, null);
        }

        if (hoy.DayNumber <= dia.DayNumber)
            return new Resultado(EstadoAptitudInbound.Apto, null, dia);
        if (hoy.DayNumber <= dia.DayNumber + tolerancia)
            return new Resultado(EstadoAptitudInbound.EnTolerancia, null, dia);
        return new Resultado(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.Vencido, dia);
    }

    /// <summary>
    /// El vencimiento de la evidencia para una vigencia del nivel (D4, sin cambios): con «Fija N meses», la fecha más temprana
    /// entre la emisión más N meses y la del documento; con «Sin vencimiento» o «Lo pone el documento», la del documento si la trae.
    /// </summary>
    private static DateOnly? VencimientoDe(VigenciaNivel vigencia, EvidenciaInbound evidencia) =>
        vigencia.Modo switch
        {
            ModoVigenciaRequisito.Fija => MasTemprana(
                vigencia.Meses is { } meses ? evidencia.FechaEmision.AddMonths(meses) : null, evidencia.FechaVencimiento),
            _ => evidencia.FechaVencimiento,
        };

    /// <summary>
    /// Una conclusión «No apto» transcrita sigue vigente hasta su vencimiento, sin tolerancia (R-6). Sin fecha que la caduque
    /// (el requisito no la fija y el documento no la trae) se da por vigente: falla cerrado. Con varias vigencias, sigue vigente
    /// mientras lo esté con alguna.
    /// </summary>
    private static bool EsNoAptoVigente(Exigido exigido, EvidenciaInbound evidencia, DateOnly hoy) =>
        EsNoApto(evidencia)
        && exigido.Vigencias.Any(v => VencimientoDe(v, evidencia) is not { } dia || hoy.DayNumber <= dia.DayNumber);

    private static bool EsNoApto(EvidenciaInbound evidencia) =>
        evidencia.SoloConclusionAptitud && evidencia.ConclusionAptitud == ConclusionAptitud.NoApto;

    private static DateOnly? MasTemprana(DateOnly? a, DateOnly? b) =>
        a is null ? b : b is null ? a : a < b ? a : b;

    /// <summary>
    /// Un nivel exigido: sus vigencias con los valores del contrato (una, salvo en un N1 endurecido), su tolerancia efectiva, los
    /// tipos que lo cubren y, de ellos, los equivalentes cuya evidencia no tiene tolerancia (R-6 por el tipo que acredita).
    /// </summary>
    private sealed record Exigido(
        IReadOnlyList<VigenciaNivel> Vigencias, string Nombre, int ToleranciaDias, bool RevelaSalud, IReadOnlySet<Guid> Tipos,
        IReadOnlySet<Guid> TiposSinTolerancia);

    /// <summary>Un requisito efectivo para el sujeto: un tipo de documento y sus niveles (al menos uno).</summary>
    private sealed record ExigidoEfectivo(string Nombre, Guid TipoDocumentoId, IReadOnlyList<Exigido> Niveles);

    private sealed record Resultado(
        EstadoAptitudInbound Estado, CausaNoAptitudInbound? Causa, DateOnly? Vencimiento, Guid? ContratoAjenoId = null);

    /// <summary>
    /// La fila de un contrato, antes de escoger la del Trabajador. <paramref name="ContratoOrigenAjenoId"/> (dato privado de la
    /// query, no sale en el DTO) es el contrato cuyo «No apto» ajeno provoca el estado de la fila; nulo si procede de lo propio.
    /// </summary>
    private sealed record FilaInterna(
        AptoHoyDto Dto, Guid? ContratoOrigenAjenoId, IReadOnlyList<RequisitoPendienteEvaluado> Pendientes);

    private sealed record Evaluado(
        string Nombre, SujetoDelRequisitoInbound Sujeto, Resultado Resultado, bool RevelaSalud, bool HayRechazada);
}
