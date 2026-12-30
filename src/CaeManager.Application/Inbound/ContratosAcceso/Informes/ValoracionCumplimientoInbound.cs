using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Inbound.ContratosAcceso.Informes;

/// <summary>
/// El valor de un requisito obligatorio para un sujeto de un contrato de acceso: la Empresa contratista
/// (<see cref="TrabajadorOrigenId"/> nulo) o uno de sus Trabajadores. <see cref="TipoDocumentoId"/> es el tipo por el que el
/// valorador lo exige (uno por tipo, B-15a); <see cref="TiposPorNivel"/>, por cada nivel que lo exige y en su orden, los tipos con
/// los que se acredita ese nivel, el propio y los de las equivalencias activas sin tipos archivados. Un equivalente que solo
/// bloquea por «No apto» vigente no evita reclamar el tipo propio. El valorador valora cada nivel con sus tipos
/// y se queda con el peor, así que un tipo equivalente de un nivel no acredita otro nivel que no lo admite.
/// </summary>
internal sealed record RequisitoDeSujetoInbound(
    Guid TipoDocumentoId, Guid? TrabajadorOrigenId, string? TrabajadorNombre, RequisitoValorado Valorado,
    IReadOnlyList<IReadOnlySet<Guid>> TiposPorNivel)
{
    internal bool ReservadoEnPrevision { get; init; }

    /// <summary>
    /// IN-D7: lo subido sin validar cubre el requisito si cada nivel que lo exige tiene algo subido de un tipo de ese nivel
    /// (<paramref name="subidoDelTipo"/> dice si hay una entrada pendiente de veredicto de ese tipo para este contrato y este
    /// sujeto). Si un nivel no tiene nada suyo subido, ese nivel seguiría sin acreditar tras el veredicto y el requisito se reclama.
    /// Sin niveles («No aplica» en todos) no lo cubre nada: el valorador ya lo da por cumplido.
    /// </summary>
    public bool LoCubreLoSubidoSinValidar(Func<Guid, bool> subidoDelTipo) =>
        Valorado.HayRevalidacionPendiente
            ? Valorado.TiposPorNivelBloqueado.All(tipos => tipos.Any(subidoDelTipo))
            : TiposPorNivel.Count > 0 && TiposPorNivel.All(tipos => tipos.Any(subidoDelTipo));
}

/// <summary>Un contrato de acceso visible que cuenta en el Centro, con el valor de todos sus requisitos obligatorios.</summary>
internal sealed record ContratoValoradoInbound(ContratoAcceso Contrato, IReadOnlyList<RequisitoDeSujetoInbound> Requisitos);

internal sealed record ParticipacionValoradaInbound(
    Guid ContratoAccesoId, ParticipacionContratoAcceso Participacion, IReadOnlyList<RequisitoDeSujetoInbound> Requisitos);

/// <summary>
/// Recorrido por Centro que comparten el informe de cumplimiento (IN-53a), el selector de reclamación (IN-52a) y las
/// caducidades (IN-42). El Actor Sistema aporta la lectura por lote para el día de la pasada de Madrid.
/// El recorrido resuelve el universo de
/// Centros, el recorte por Asignación de Cartera y, por cada contrato visible, el valor de cada requisito por sujeto. Es una capa
/// fina sobre <see cref="ValoradorRequisitoInbound"/>: no decide qué se exige ni qué está al día (eso lo hacen
/// <see cref="ValoradorRequisitoInbound.ExigidosAsync"/>, <see cref="ExigenciasDelCentro.De"/> y
/// <see cref="ValoradorRequisitoInbound.Evaluar"/>, los mismos que la aptitud), solo lo recorre y conserva el tipo y el sujeto de
/// cada resultado. En la lectura interactiva, quien lo usa comprueba la capacidad y el lado de gestión del actor.
/// En caducidades, el adaptador exige el Actor Sistema y un ámbito explícito del Tenant TCE.
/// </summary>
internal static class ValoracionCumplimientoInbound
{
    /// <summary>
    /// Centros vigentes visibles por Asignación de Cartera, para lo que se exige hoy. En un Centro dado de baja el contrato puede
    /// seguir Activo, pero ya no se exige nada, tampoco para quien no tiene recorte por cartera. La reclamación incluye también los
    /// Centros sin vínculos para poder avisar de las participaciones vigentes sin vincular antes de descartar sus contratos.
    /// </summary>
    public static Task<List<Guid>> CentrosDelInformeAsync(
        IContratosAccesoQueryContext contratosContext, IAlcanceDatosService alcanceDatos, DateOnly hoy, CancellationToken cancellationToken,
        bool incluirSinVinculo = false)
    {
        var vigentes = contratosContext.CentrosVigentes;
        var contratos = contratosContext.ContratosAcceso.Where(c => vigentes.Contains(c.CentroId));
        if (!incluirSinVinculo)
            contratos = contratos.Where(c => c.Participaciones.Any(p => p.TenantContratistaId != null));
        return CentrosVisiblesAsync(contratos, alcanceDatos, hoy, cancellationToken);
    }

    // Las caducidades siguen valorando el contrato completo con su vínculo de compatibilidad. Incluye los Centros dados de baja a
    // propósito: sus hechos recalculan el historial de cumplimiento (SuscriptorCumplimientoInbound), que se consulta a fecha y en
    // el expediente de inspección. Los avisos a personas filtran aparte los Centros vigentes (HechosAvisosInbound).
    public static Task<List<Guid>> CentrosDelUniversoAsync(
        IContratosAccesoQueryContext contratosContext, IAlcanceDatosService alcanceDatos, DateOnly hoy, CancellationToken cancellationToken) =>
        CentrosVisiblesAsync(contratosContext.ContratosAcceso.Where(c => c.TenantContratistaId != null),
            alcanceDatos, hoy, cancellationToken);

    private static async Task<List<Guid>> CentrosVisiblesAsync(
        IQueryable<ContratoAcceso> vinculados, IAlcanceDatosService alcanceDatos, DateOnly hoy, CancellationToken cancellationToken)
    {
        // Sin lecturas con seguimiento: el DbContext del circuito vive mucho y no refrescaría un veredicto de otra sesión.
        var centroIds = await vinculados.AsNoTracking()
            .Where(c => c.Estado == EstadoContratoAcceso.Activo)
            .Where(ContratoAcceso.EstaVigenteEn(hoy))
            .Select(c => c.CentroId)
            .Distinct()
            .ToListAsync(cancellationToken);
        var centrosVisibles = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);
        return centrosVisibles is null ? centroIds : centroIds.Where(centrosVisibles.Contains).ToList();
    }

    /// <summary>
    /// Los contratos del Centro que cuentan en <paramref name="hoy"/> y que el actor ve (Cliente empresarial dentro de su cartera),
    /// con el valor de sus requisitos según el valorador. Vacío si ninguno es visible.
    /// </summary>
    public static async Task<List<ContratoValoradoInbound>> ValorarCentroAsync(
        IContratosAccesoQueryContext contratosContext, IEvidenciasInboundQueryContext evidenciasContext,
        IPlantillasRequisitosQueryContext plantillasContext, ITiposDocumentoQueryContext tiposContext, IAlcanceDatosService alcanceDatos,
        Guid centroId, DateOnly hoy, ConfirmarLoteCaducidades confirmadas, CancellationToken cancellationToken)
    {
        var centros = await CargarCentrosAsync(
            contratosContext, evidenciasContext, plantillasContext, tiposContext, alcanceDatos, [centroId], hoy,
            cancellationToken, confirmadasDeProceso: confirmadas);
        return centros.Count == 0 ? [] : ValorarContratos(centros.Single(), hoy);
    }

    public static List<ContratoValoradoInbound> ValorarContratos(DatosCentro datos, DateOnly hoy) =>
        datos.Contratos.Select(contrato => new ContratoValoradoInbound(
            contrato, ValorarSujetos(datos, contrato, datos.Evidencias[contrato.Id], hoy, null))).ToList();

    /// <summary>
    /// El informe y la reclamación cuentan una vez por participación vigente, incluso sin evidencias de Empresa.
    /// Como en la aptitud, solo acreditan las evidencias propias de ese Tenant TEC dentro del contrato.
    /// </summary>
    public static List<ParticipacionValoradaInbound> ValorarPorParticipacion(DatosCentro datos, DateOnly hoy, bool paraPago = false)
    {
        var resultado = new List<ParticipacionValoradaInbound>();
        foreach (var contrato in datos.Contratos)
        {
            var porTenantTec = datos.Evidencias[contrato.Id].ToLookup(e => e.TenantOrigenId);
            foreach (var participacion in contrato.Participaciones)
            {
                if (participacion.TenantContratistaId is not { } tenantTecId
                    || contrato.ParticipacionVigenteDe(tenantTecId, hoy)?.Id != participacion.Id)
                    continue;

                resultado.Add(new ParticipacionValoradaInbound(
                    contrato.Id, participacion, ValorarSujetos(datos, contrato, porTenantTec[tenantTecId], hoy, participacion, paraPago)));
            }
        }

        return resultado;
    }

    internal sealed record DatosCentro(
        Guid CentroId, IReadOnlyList<ContratoAcceso> Contratos, ILookup<Guid, IEvidenciaValorable> Evidencias,
        ILookup<Guid, IEvidenciaValorable> ConclusionesDelCentro, ExigenciasDelCentro Exigencias,
        ILookup<(Guid TenantTec, Guid Contrato), Guid>? AsignadosDelInforme = null)
    {
        /// <summary>Los de la aptitud, solo si se piden las reemisiones: <see cref="EvaluadorAptitudInbound.EvaluarDia"/> los exige.</summary>
        internal ILookup<(Guid TenantTec, Guid Contrato), Guid>? AsignadosDeAptitud { get; init; }
    }

    public static async Task<List<DatosCentro>> CargarCentrosAsync(
        IContratosAccesoQueryContext contratosContext, IEvidenciasInboundQueryContext evidenciasContext,
        IPlantillasRequisitosQueryContext plantillasContext, ITiposDocumentoQueryContext tiposContext, IAlcanceDatosService alcanceDatos,
        List<Guid> centroIds, DateOnly hoy, CancellationToken cancellationToken,
        ILogger? registroVinculos = null, Action<int>? informarSinValorar = null, ConfirmarLoteCaducidades? confirmadasDeProceso = null,
        Guid? soloContrato = null, HashSet<(Guid TenantTec, Guid Trabajador, Guid Contrato)>? reemisiones = null,
        bool incluirAsignadosSinEvidencia = false, IReadOnlyCollection<Guid>? soloTrabajadores = null)
    {
        if (centroIds.Count == 0)
            return [];

        var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(
            contratosContext.ContratosAcceso.AsNoTracking().Where(c => centroIds.Contains(c.CentroId)), alcanceDatos, cancellationToken);
        var sinVinculo = 0;
        var conVinculoAmbiguo = 0;
        // En una previsión solo se valora un contrato. Los demás visibles siguen aportando
        // los bloqueos del Centro en la consulta de «otros» de más abajo.
        var seleccion = soloContrato is { } idElegido ? visibles.Where(c => c.Id == idElegido) : visibles;
        var contratos = await ValoradorRequisitoInbound.ContratosDelLoteQueCuentanAsync(
            seleccion, hoy, cancellationToken, informarSinValorar is null && registroVinculos is null ? null : RevisarVinculos);
        informarSinValorar?.Invoke(sinVinculo + conVinculoAmbiguo);
        if (sinVinculo > 0)
            registroVinculos?.LogWarning(
                "Reclamación Inbound con {ParticipacionesSinVinculo} Participaciones sin valorar por vínculo ausente.", sinVinculo);
        if (contratos.Count == 0)
            return [];

        var contratoIds = contratos.Select(c => c.Id).ToList();
        // Con filtro, solo las evidencias de esos Trabajadores y las de la Empresa contratista, como el filtro por Trabajador del
        // evaluador de aptitud: las de otros Trabajadores no entran en su evaluación, así que el resultado es el de la lista completa.
        var delLote = await EvidenciaValorable.LeerAsync(evidenciasContext.EvidenciasInbound.AsNoTracking()
            .Where(e => contratoIds.Contains(e.ContratoAccesoId))
            .Where(e => soloTrabajadores == null || e.TrabajadorOrigenId == null || soloTrabajadores.Contains(e.TrabajadorOrigenId.Value)),
            evidenciasContext.PendientesDeIdentidad, cancellationToken);
        if (registroVinculos is not null)
        {
            // Una procedencia desconocida es distinta de la de una Participación histórica, que simplemente ya no cuenta.
            var origenes = contratos.SelectMany(c => c.Participaciones.Select(p => (c.Id, p.TenantContratistaId))).ToHashSet();
            foreach (var contratoId in delLote.Where(e => !origenes.Contains((e.ContratoAccesoId, e.TenantOrigenId)))
                .Select(e => e.ContratoAccesoId).Distinct())
                registroVinculos.LogWarning("Reclamación Inbound con evidencias sin vínculo de procedencia en el contrato {ContratoId}.", contratoId);
        }

        // Los «No apto», y los «Apto» que pueden levantarlos, se reparten por Centro antes de filtrar las asignaciones. También cuentan los de
        // contratos visibles que no generan filas, pero solo en Centros con algún contrato que sí cuenta.
        var porCentro = contratos.ToLookup(c => c.CentroId);
        var conContratos = porCentro.Select(g => g.Key).ToList();
        var otros = await visibles.Where(c => conContratos.Contains(c.CentroId) && !contratoIds.Contains(c.Id))
            .Select(c => new { c.Id, c.CentroId })
            .ToDictionaryAsync(c => c.Id, c => c.CentroId, cancellationToken);
        var centroPorContrato = contratos.ToDictionary(c => c.Id, c => c.CentroId);
        var conclusiones = (await ValoradorRequisitoInbound.ConclusionesAceptadasAsync(
            contratosContext, evidenciasContext, otros.Keys.ToList(), delLote, null, cancellationToken))
            .ToLookup(e => centroPorContrato.TryGetValue(e.ContratoAccesoId, out var centro) ? centro : otros[e.ContratoAccesoId]);

        IReadOnlyList<IEvidenciaValorable> evidencias;
        ILookup<(Guid TenantTec, Guid Contrato), Guid>? asignados = null;
        ILookup<(Guid TenantTec, Guid Contrato), Guid>? asignadosDeAptitud = null;
        if (incluirAsignadosSinEvidencia)
        {
            if (confirmadasDeProceso is not null || reemisiones is not null)
                throw new InvalidOperationException("La consulta de asignaciones completas es exclusiva del informe interactivo.");
            var universo = contratos.SelectMany(c => c.Participaciones
                .Where(p => p.TenantContratistaId is { } tec && c.ParticipacionVigenteDe(tec, hoy)?.Id == p.Id)
                .Select(p => (p.TenantContratistaId!.Value, c.Id, (Guid?)null)));
            var todas = await ValoradorRequisitoInbound.AsignacionesDelLoteAsync(
                contratosContext, universo, null, id => centroPorContrato[id], cancellationToken);
            asignados = todas.ToLookup(a => (a.TenantTec, a.Contrato), a => a.Trabajador);
            evidencias = delLote.Where(e => e.TrabajadorOrigenId is not { } trabajador
                || todas.Contains((e.TenantOrigenId, trabajador, e.ContratoAccesoId, centroPorContrato[e.ContratoAccesoId]))).ToList();
        }
        else if (reemisiones is not null)
        {
            if (confirmadasDeProceso is not null)
                throw new InvalidOperationException("La aptitud lee las asignaciones con usuario firmado, no las de un proceso.");
            var confirmados = await ValoradorRequisitoInbound.ConfirmadosDeAptitudAsync(
                contratosContext, contratos, delLote, null, hoy, cancellationToken, reemisiones,
                soloSusTrabajadores: soloTrabajadores is not null);
            evidencias = confirmados.Evidencias;
            asignadosDeAptitud = confirmados.Asignados;
        }
        else if (confirmadasDeProceso is null)
        {
            evidencias = await ValoradorRequisitoInbound.FiltrarConfirmadosDelLoteAsync(
                contratosContext, delLote, null, id => centroPorContrato[id], cancellationToken,
                soloSusTrabajadores: soloTrabajadores is not null);
        }
        else
        {
            // Una sola consulta de confirmaciones por lote. Un error debe llegar al servicio antes de emitir ningún hecho.
            var ids = delLote.Where(e => e.TrabajadorOrigenId != null).Select(e => e.Id).ToArray();
            HashSet<Guid> confirmadas = ids.Length == 0 ? [] : (await confirmadasDeProceso(ids, cancellationToken)).ToHashSet();
            evidencias = delLote.Where(e => e.TrabajadorOrigenId == null || confirmadas.Contains(e.Id)).ToList();
        }
        var porContrato = evidencias.ToLookup(e => e.ContratoAccesoId);

        // Lo mismo que la aptitud: las capas que alcanzan a cada contrato (Centro, su Cliente empresarial, sus Actividades y sus
        // riesgos Validados), el país de la Empresa contratista, sus ajustes, sus «No aplica» y sus equivalencias, resueltas por
        // contrato y sujeto en el valorador (B-15). Un requisito con «No aplica» vigente en todos sus niveles sale del valorador
        // Apto y marcado (DECISION_LOG 2026-11-26, «Como cumplido»).
        var exigencias = await ValoradorRequisitoInbound.ExigidosAsync(
            contratosContext, plantillasContext, tiposContext, null, contratos, hoy, ignorarInicioDelContrato: false,
            cancellationToken, noAptos: reemisiones is null ? null : conclusiones.SelectMany(g => g).Where(ValoradorRequisitoInbound.EsNoApto).ToList(),
            // La búsqueda global solo valora copias y asignaciones. No abre el Perfil del
            // Trabajador en el Tenant de origen, ni siquiera para los candidatos descartados.
            sujetos: soloTrabajadores is not null ? [] : (asignados ?? asignadosDeAptitud)?.SelectMany(g => g.Select(id => (g.Key.Contrato, id)))
                ?? evidencias.Where(e => e.TrabajadorOrigenId.HasValue).Select(e => (e.ContratoAccesoId, e.TrabajadorOrigenId!.Value)));

        return centroIds.Where(porCentro.Contains)
            .Select(id => new DatosCentro(id, porCentro[id].ToList(), porContrato,
                conclusiones[id].ToLookup(e => e.TrabajadorOrigenId!.Value), exigencias, asignados)
            { AsignadosDeAptitud = asignadosDeAptitud })
            .ToList();

        // Se comprueba antes de descartar los contratos sin ninguna Participación vinculada.
        void RevisarVinculos(ContratoAcceso contrato)
        {
            foreach (var grupo in contrato.Participaciones.Where(p => p.VigenteEn(hoy)).GroupBy(p => p.TenantContratistaId))
            {
                var cantidad = grupo.Count();
                if (grupo.Key is null)
                    sinVinculo += cantidad;
                else if (cantidad > 1)
                {
                    conVinculoAmbiguo += cantidad;
                    registroVinculos?.LogWarning("Reclamación Inbound sin atribución por vínculo ambiguo en el contrato {ContratoId}.", contrato.Id);
                }
            }
        }
    }

    private static List<RequisitoDeSujetoInbound> ValorarSujetos(
        DatosCentro datos, ContratoAcceso contrato, IEnumerable<IEvidenciaValorable> evidencias, DateOnly hoy,
        ParticipacionContratoAcceso? participacion, bool paraPago = false)
    {
        var requisitos = Valorar(
            datos.Exigencias.De(contrato, EntidadRequisito.Empresa, null, paraPago), evidencias.Where(e => e.TrabajadorOrigenId is null).ToList(), hoy,
            SujetoDelRequisitoInbound.EmpresaContratista, null, null, contrato, participacion);
        var porTrabajador = evidencias.Where(e => e.TrabajadorOrigenId is not null).ToLookup(e => e.TrabajadorOrigenId!.Value);
        var trabajadores = datos.AsignadosDelInforme is { } asignados && participacion?.TenantContratistaId is { } tec
            ? asignados[(tec, contrato.Id)] : porTrabajador.Select(g => g.Key);
        foreach (var trabajador in trabajadores)
        {
            // Como el gate: lo propio del contrato más los «No apto» Aceptados de los demás contratos del Centro. Sus «Apto» solo levantan.
            var propias = porTrabajador[trabajador].ToList();
            var conclusiones = datos.ConclusionesDelCentro[trabajador].ToList();
            var ajenas = conclusiones.Where(e => e.ContratoAccesoId != contrato.Id && ValoradorRequisitoInbound.EsNoApto(e)).ToList();
            var nombre = propias.MinBy(e => e.Id)?.SujetoNombre;
            requisitos.AddRange(Valorar(
                datos.Exigencias.De(contrato, EntidadRequisito.Trabajador, trabajador, paraPago), propias.Concat(ajenas).ToList(), hoy,
                SujetoDelRequisitoInbound.Trabajador, trabajador, nombre, contrato, participacion, ajenas.Select(e => e.Id).ToHashSet(), conclusiones));
        }

        return requisitos;
    }

    /// <summary>
    /// Al día es lo que el gate deja pasar: Apto o dentro de su tolerancia (Q-10). Un requisito con «No aplica» vigente en todos
    /// sus niveles sale del valorador Apto, así que cuenta al día.
    /// </summary>
    public static bool AlDia(RequisitoValorado evaluado) => evaluado.Resultado.Estado != EstadoAptitudInbound.NoApto;

    /// <summary>
    /// Evalúa con el valorador y pega a cada resultado su tipo, su sujeto y los tipos de cada nivel.
    /// <see cref="ValoradorRequisitoInbound.Evaluar"/> devuelve un resultado por requisito exigido y en su orden; si no devuelve
    /// tantos como exigidos, se falla en vez de emparejar mal o perder requisitos en silencio.
    /// </summary>
    private static List<RequisitoDeSujetoInbound> Valorar(
        IReadOnlyList<RequisitoExigido> exigidos, IReadOnlyList<IEvidenciaValorable> delSujeto, DateOnly hoy,
        SujetoDelRequisitoInbound sujeto, Guid? trabajadorId, string? trabajadorNombre,
        ContratoAcceso contrato, ParticipacionContratoAcceso? participacion, IReadOnlySet<Guid>? ajenas = null,
        IReadOnlyCollection<IEvidenciaValorable>? conclusiones = null)
    {
        var valorados = ValoradorRequisitoInbound.Evaluar(exigidos, delSujeto, hoy, sujeto, ajenas, participacion, contrato, conclusiones);
        if (valorados.Count != exigidos.Count)
        {
            throw new InvalidOperationException(
                $"El valorador devolvió {valorados.Count} resultados para {exigidos.Count} requisitos exigidos.");
        }

        return exigidos
            .Select((exigido, i) => new RequisitoDeSujetoInbound(
                exigido.TipoDocumentoId, trabajadorId, trabajadorNombre, valorados[i],
                exigido.Niveles.Select(IReadOnlySet<Guid> (n) => n.Tipos).ToList())
            {
                ReservadoEnPrevision = exigido.ReservadoEnPrevision(delSujeto)
            })
            .ToList();
    }
}
