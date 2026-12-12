using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Eventos;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Cumplimiento;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;

/// <summary>
/// Reconcilia el estado documental de cada participación con la valoración de su contrato en el Tenant TCE.
/// <para>
/// <b>Nunca sube un día pasado</b> (DECISION_LOG de 2026-12-10, «el historial de cumplimiento reconstruido solo degrada»,
/// #393). El día de proceso se escribe con la valoración ordinaria y puede acreditar. Un veredicto solo reescribe días
/// anteriores por una vía, la reconciliación del historial: para cada día <c>d</c> de <c>[F, hoy)</c> de cada fila del
/// alcance, el estado nuevo es <c>min(estado grabado, valoración(d))</c> con el orden «No apto» &lt; «En tolerancia» &lt;
/// Apto. Una retirada o un día sin nada grabado no se suben nunca. A igual estado se conserva lo grabado, salvo la causa: si
/// la valoración del día da otra causa, y la daría igual contando cada evidencia aceptada desde su veredicto (no depende de
/// la espera del despacho), se reescriben la causa y su vencimiento: un rechazo deja «sin documento validado» en un día que
/// estaba «vencido». A igual causa no se toca nada, así que una renovación o una validación procesada tarde no cambian el
/// vencimiento ni la causa de un día pasado. Bajar de Apto a «En tolerancia» está permitido si la valoración de ese día lo da: sigue siendo degradar y no
/// acredita nada que no estuviera grabado; la regla es «nunca sube», no «solo baja a No apto».
/// </para>
/// <para>
/// En la valoración de un día pasado una evidencia cuenta solo si hoy está aceptada, y solo desde el mayor entre el día de su
/// veredicto favorable y el día en que este suscriptor procesó el aviso de ese veredicto (la marca del despachador; sin
/// procesar, o si es el aviso en curso, hoy). Una evidencia rechazada o retirada no cuenta ningún día. Así una validación,
/// revalidación o renovación procesada tarde no acredita ningún día anterior a su proceso, y la reconciliación es
/// determinista e idempotente: no depende del orden de entrega de los avisos ni de lo que dejó un barrido anterior. Un día en
/// que la fila no contaba tal como se conocía ese día (<see cref="VigenciaCumplimientoInbound.ContabaSegunSeConocia"/>) no
/// se valora y conserva lo grabado, que ya es la retirada escrita al conocerla. Si con la configuración de hoy el requisito de
/// la fila ya no se resuelve ese día (requisito quitado de la plantilla), el día baja a «No apto»: no se puede valorar, y
/// conservar lo grabado dejaría en pie un Apto que la evidencia rechazada sostenía. Un «No aplica» marcado después con
/// vigencia retroactiva no se distingue de uno conocido ese día y sigue sin degradar (shortcut en la valoración).
/// </para>
/// <para>
/// Todos los avisos de veredicto la llaman: el v2, y el v1 que se identifica con certeza, sobre todas las filas de su sujeto
/// desde el día del veredicto (no solo las cuyo requisito admite hoy el tipo de la evidencia: una equivalencia quitada después
/// no puede ocultar la fila que esa evidencia cubría); el v1 incierto, sobre todas las filas del contrato desde el día del
/// aviso y, para cada sujeto con un rechazo del día anterior, desde ese día (el guardado del veredicto puede cruzar
/// medianoche; un rechazo más antiguo no cuenta). Un v2 ajeno al contrato (el reparto a
/// los demás contratos del Centro de un veredicto de Trabajador) no reconcilia el pasado: la valoración de un día pasado solo
/// lee las evidencias del contrato, así que ese aviso no le aporta nada, y la observación de hoy ya lo incorpora. Recorre las
/// filas del historial que existen, no la proyección de hoy: también las de un contrato que ya no está Activo y las de
/// requisitos o participaciones que empiezan después de F. Corre después de la observación de hoy y de las retiradas, que no
/// dependen de ella. Una retirada vale desde su fecha pero nunca antes del día en que se registró (A1): lo grabado antes de
/// conocerla se conserva y la consulta a fecha lo muestra; lo grabado después sin conocerla se retira.
/// </para>
/// <para>
/// Hueco aceptado: la configuración documental (plantilla, equivalencias, tolerancia) no tiene vigencia versionada, así que
/// la valoración de un día pasado usa la que hay al procesar, y un cambio de configuración posterior a ese día puede dejar
/// en él un «No apto» falso. Nunca sube un día, pero una configuración más laxa hoy (una equivalencia añadida después) puede
/// dejar sin degradar un día que la de entonces habría degradado. Seguimiento en la issue #486.
/// </para>
/// </summary>
public sealed class SuscriptorCumplimientoInbound(
    IEstadoCumplimientoInboundContext escritura, IEstadoCumplimientoInboundQueryContext lectura,
    IContratosAccesoQueryContext contratos, IEvidenciasInboundQueryContext evidencias,
    IPlantillasRequisitosQueryContext plantillas, ITiposDocumentoQueryContext tipos, TimeProvider reloj,
    ILogger<SuscriptorCumplimientoInbound>? registro = null)
    : ISuscriptorEventoBandejaSalida
{
    public string Nombre => "Inbound.EstadoCumplimiento";

    public bool Atiende(string tipo) => tipo is RecalcularCumplimientoInbound.TipoEstable or RecalcularCumplimientoInbound.TipoPorVeredicto
        or DocumentoCaducado.TipoEstable or DocumentoPorVencer.TipoEstable or ContratoAccesoFinalizado.TipoEstable;

    public async Task<DateTime> ProcesarAsync(EventoBandejaSalidaLeido evento, CancellationToken cancellationToken)
    {
        var porVeredicto = evento.Tipo == RecalcularCumplimientoInbound.TipoPorVeredicto;
        var avisoV1SinDetalle = porVeredicto && evento.VersionEsquema == 1;
        if (evento.VersionEsquema != 1 && !(porVeredicto && evento.VersionEsquema == 2))
            throw new InvalidOperationException("Versión de evento de cumplimiento Inbound desconocida.");

        await escritura.SerializarRecalculoAsync(evento.AgregadoId);
        var estados = lectura.EstadosCumplimientoInbound.Where(e => e.ContratoAccesoId == evento.AgregadoId);
        var actuales = await estados.AsTracking()
            .ToDictionaryAsync(e => (e.ParticipacionId, e.TrabajadorOrigenId, e.TipoDocumentoId), cancellationToken);
        // Las filas del historial que existen, también las que la observación de hoy ya no incluye.
        var filasDelHistorial = actuales.Values.ToList();
        // Los cambios grabados en este proceso: el contexto falso de los tests ya los devuelve en sus consultas.
        var propios = new HashSet<CambioCumplimientoInbound>(ReferenceEqualityComparer.Instance);
        var contrato = await contratos.ContratosAcceso.AsNoTracking().Include(c => c.Participaciones).Include(c => c.HistorialVigencia)
            .SingleOrDefaultAsync(c => c.Id == evento.AgregadoId, cancellationToken);
        List<EvidenciaInbound> evidenciasDelContrato = contrato is null ? [] : await evidencias.EvidenciasInbound.AsNoTracking()
            .Where(e => e.ContratoAccesoId == contrato.Id).ToListAsync(cancellationToken);
        // Una sola lectura del reloj, dentro del cerrojo y después de cargar el contrato y sus evidencias: de ella salen «hoy»
        // y la marca de proceso que guarda el despachador. La espera del cerrojo o el guardado pueden cruzar medianoche, y un
        // veredicto visible en la carga se confirmó antes de esta lectura, así que su día nunca es posterior a «hoy».
        var procesadoEnUtc = reloj.GetUtcNow().UtcDateTime;
        var hoy = DiaDeNegocio.De(procesadoEnUtc);
        var ultimos = await UltimosCambiosAsync(hoy);
        var exigenciasPorDia = new Dictionary<DateOnly, ExigenciasDelCentro>();
        HashSet<DateOnly>? fechasDeCambioDeExigencias = null;
        Alcance? alcance = null;

        if (contrato is not null)
        {
            if (porVeredicto)
                alcance = AlcanceDelVeredicto(contrato);

            if (VigenciaCumplimientoInbound.ContratoEn(contrato, hoy))
                await ValorarActualAsync(contrato);
        }

        // shortcut: solo el hecho de la finalización fecha la retirada de un contrato finalizado; cualquier otro aviso procesado
        // después la fecha el día en que se observa, porque el contrato no guarda cuándo se finalizó.
        var diaDeFinalizacion = evento.Tipo == ContratoAccesoFinalizado.TipoEstable ? DiaDeNegocio.De(evento.OcurridoEnUtc) : (DateOnly?)null;
        DateOnly FechaDeRetirada(Guid participacionId) =>
            contrato?.Participaciones.SingleOrDefault(p => p.Id == participacionId) is { } participacion
                ? VigenciaCumplimientoInbound.FechaDeRetirada(contrato, participacion, hoy, diaDeFinalizacion)
                : hoy;

        foreach (var grupo in actuales.Values.GroupBy(f => FechaDeRetirada(f.ParticipacionId)))
        {
            var alRetirar = grupo.Key < hoy ? await UltimosCambiosAsync(grupo.Key) : ultimos;
            foreach (var retirado in grupo)
            {
                Registrar(retirado, null, null, null, grupo.Key, alRetirar: alRetirar.GetValueOrDefault(retirado.Id));
                if (grupo.Key >= hoy || retirado.SoloEstadoActual)
                    continue;

                // Desde la retirada la fila no cuenta: lo grabado después se observó sin conocerla.
                var posteriores = (await HistorialAsync(retirado.Id)).Where(c => c.FechaEfecto > grupo.Key)
                    .GroupBy(c => c.FechaEfecto).Select(g => g.Last());
                foreach (var delDia in posteriores)
                {
                    if (delDia.Estado is not null
                        && retirado.RegistrarCambioHistorico(null, null, null, delDia.FechaEfecto) is { } baja)
                        Grabar(baja);
                }
            }
        }

        // Después de la observación de hoy y de las retiradas: solo baja lo que queda grabado, así que no depende de ellas.
        if (contrato is not null && alcance is { } delVeredicto && delVeredicto.AfectaAlPasado(hoy))
            await ReconciliarHistorialAsync(contrato, delVeredicto);

        return procesadoEnUtc;

        void Grabar(CambioCumplimientoInbound cambio)
        {
            escritura.Agregar(cambio);
            propios.Add(cambio);
        }

        // El historial de la fila con lo grabado en este proceso, que la base de datos aún no devuelve.
        async Task<List<CambioCumplimientoInbound>> HistorialAsync(Guid filaId)
        {
            var cambios = await lectura.CambiosCumplimientoInbound.AsNoTracking()
                .Where(c => c.EstadoCumplimientoId == filaId).ToListAsync(cancellationToken);
            return cambios.Where(c => !propios.Contains(c)).Concat(propios.Where(c => c.EstadoCumplimientoId == filaId))
                .OrderBy(c => c.FechaEfecto).ThenBy(c => c.Revision).ToList();
        }

        async Task<Dictionary<Guid, CambioCumplimientoInbound>> UltimosCambiosAsync(DateOnly dia)
        {
            var cambios = await lectura.CambiosCumplimientoInbound.AsNoTracking()
                .Where(c => c.FechaEfecto <= dia && estados.Any(e => e.Id == c.EstadoCumplimientoId && !e.SoloEstadoActual))
                .GroupBy(c => c.EstadoCumplimientoId)
                .Select(g => g.OrderByDescending(c => c.FechaEfecto).ThenByDescending(c => c.Revision).First())
                .ToListAsync(cancellationToken);
            return cambios.ToDictionary(c => c.EstadoCumplimientoId);
        }

        Alcance? AlcanceDelVeredicto(ContratoAcceso delContrato)
        {
            if (avisoV1SinDetalle)
            {
                var (revision, candidatos) = AlcanceV1(evento.OcurridoEnUtc, evidenciasDelContrato);
                if (revision.Sujeto is null && revision.AfectaAlPasado(hoy))
                {
                    // El registro solo identifica el aviso y el contrato, sin datos de los sujetos ni de sus rechazos.
                    registro?.LogWarning(
                        "Aviso de cumplimiento Inbound v1 {EventoId} sin veredicto identificable con certeza ({Candidatos} candidatos) "
                        + "en el contrato {ContratoAccesoId}: se revalora desde {Desde} y se incluyen los rechazos anteriores por sujeto.",
                        evento.Id, candidatos, delContrato.Id, revision.Desde);
                }
                return revision;
            }

            var veredicto = RecalcularCumplimientoInbound.Leer(evento.Payload);
            // El reparto de un veredicto de Trabajador a los demás contratos del Centro lleva la evidencia de su contrato. La
            // valoración de un día pasado no lee evidencias de otros contratos, así que el aviso no puede degradar nada aquí:
            // no se reconcilia el pasado (la observación de hoy sí incorpora sus «No apto»). Sin abrir ninguna subida.
            if (veredicto is { EvidenciaId: { } ajena } && evidenciasDelContrato.All(e => e.Id != ajena))
                return null;

            if (veredicto is { InstanteVeredictoUtc: { } instante, FechaEfectiva: { } fecha, EvidenciaId: { } evidenciaId }
                && veredicto.ContratoAccesoId == delContrato.Id && fecha == DiaDeNegocio.De(instante)
                && evidenciasDelContrato.SingleOrDefault(e => e.Id == evidenciaId) is { SoloConclusionAptitud: false } origen)
                return new Alcance(fecha, origen.TrabajadorOrigenId ?? Guid.Empty);

            return new Alcance(DiaDeNegocio.De(APrecisionDePostgres(evento.OcurridoEnUtc)), null);
        }

        // La única vía que reescribe un día pasado a partir de un veredicto: min(estado grabado, valoración del día).
        // shortcut: N+1 dentro del cerrojo (una lectura del historial por fila del alcance), acotarlo cuando el volumen por
        // sujeto lo justifique.
        // shortcut: los avisos de veredicto del contrato se leen enteros, con sus payloads, dentro del cerrojo. Filtrarlos por
        // las evidencias del alcance exige buscar dentro del jsonb sin índice (no hay índice por AgregadoId ni por el payload),
        // que no ahorra la lectura de la tabla; acotarlo con un índice propio (migración) cuando el volumen lo justifique.
        async Task ReconciliarHistorialAsync(ContratoAcceso delContrato, Alcance delVeredicto)
        {
            var avisos = (await escritura.LeerAvisosDeVeredictoAsync(delContrato.Id, Nombre, cancellationToken))
                .Select(a => (Aviso: a, Detalle: a.VersionEsquema == 2 ? RecalcularCumplimientoInbound.Leer(a.Payload) : null))
                .ToList();
            var cuentaDesde = new Dictionary<Guid, DateOnly>();

            foreach (var fila in filasDelHistorial)
            {
                if (fila.SoloEstadoActual || delVeredicto.Sujeto is { } sujeto && fila.TrabajadorOrigenId != sujeto
                    || delContrato.Participaciones.SingleOrDefault(p => p.Id == fila.ParticipacionId) is not { } participacion)
                    continue;

                var inicio = delVeredicto.DesdePara(fila.TrabajadorOrigenId);
                if (inicio >= hoy)
                    continue;
                var grabados = await HistorialAsync(fila.Id);
                if (grabados.Count == 0)
                    continue;

                Guid? trabajador = fila.TrabajadorOrigenId == Guid.Empty ? null : fila.TrabajadorOrigenId;
                var delSujeto = evidenciasDelContrato.Where(e => e.TrabajadorOrigenId == trabajador).ToList();
                var desde = grabados[0].FechaEfecto > inicio ? grabados[0].FechaEfecto : inicio;
                var efectivo = Valor(grabados.LastOrDefault(c => c.FechaEfecto < desde));
                for (var dia = desde; dia <= hoy; dia = dia.AddDays(1))
                {
                    var guardado = Valor(grabados.LastOrDefault(c => c.FechaEfecto <= dia));
                    // Un cambio grabado ese día sustituye lo escrito antes en esta reconciliación.
                    if (grabados.Any(c => c.FechaEfecto == dia))
                        efectivo = guardado;

                    var objetivo = guardado;
                    if (dia < hoy && guardado.Estado is not null
                        && await ValoracionAsync(participacion, fila, trabajador, delSujeto, dia) is { } valoracion)
                    {
                        if (Gravedad(valoracion.Valor) > Gravedad(guardado))
                            objetivo = valoracion.Valor;
                        // A igual estado, la causa de la valoración (y el vencimiento que va con ella); a igual causa, nada.
                        else if (valoracion.ParaLaCausa is { } paraLaCausa && paraLaCausa.Estado == guardado.Estado
                            && paraLaCausa.Causa != guardado.Causa)
                            objetivo = paraLaCausa;
                    }

                    if (objetivo != efectivo
                        && fila.RegistrarCambioHistorico(objetivo.Estado, objetivo.Causa, objetivo.Vencimiento, dia) is { } cambio)
                    {
                        Grabar(cambio);
                        efectivo = objetivo;
                    }
                }
            }

            // Si la fila no contaba ese día tal como se conocía entonces (A1), o si revela salud, no hay valoración y se
            // conserva lo grabado: en el primer caso ya es la retirada que se grabó al conocerla. Si con la configuración de hoy
            // el requisito de la fila no se resuelve ese día (requisito quitado), no se puede valorar y el día baja a «No apto»:
            // conservarlo dejaría en pie el Apto que sostenía una evidencia que ya no cuenta. Si se resuelve, se valora aunque
            // hoy no admita el tipo de la evidencia del aviso: una equivalencia quitada después no oculta la fila.
            // shortcut: un «No aplica» marcado después con vigencia retroactiva deja el requisito sin niveles y la valoración
            // de ese día da Apto, así que no degrada lo grabado (como en main). No se fuerza «No apto», porque un «No aplica»
            // vigente y conocido ese día da el mismo resultado y no se distinguen: ExcepcionRequisito no guarda cuándo se marcó
            // o editó su vigencia. Pendiente de decisión.
            // La causa, a igual estado, solo se reescribe si no depende de la espera del despacho: la valoración da la misma
            // con cada evidencia aceptada desde su proceso que desde su veredicto. La espera decide si un día se acredita, no
            // por qué no lo está: una validación procesada tarde no cambia el «vencido» ni el «sin documento» de un día ya
            // observado; un rechazo sí deja «sin documento validado».
            async Task<Valoracion?> ValoracionAsync(
                ParticipacionContratoAcceso participacion, EstadoCumplimientoInbound fila, Guid? trabajador,
                List<EvidenciaInbound> delSujeto, DateOnly dia)
            {
                if (!VigenciaCumplimientoInbound.ContabaSegunSeConocia(delContrato, participacion, dia))
                    return null;

                var inicioDelPeriodo = await InicioDelPeriodoDeExigenciasAsync(delContrato, delVeredicto.DesdePara(fila.TrabajadorOrigenId), dia);
                var deEseDia = await ExigenciasAsync(delContrato, inicioDelPeriodo);
                var exigido = deEseDia.De(delContrato, EntidadDe(trabajador), trabajador)
                    .SingleOrDefault(r => r.TipoDocumentoId == fila.TipoDocumentoId);
                if (exigido is null)
                    return new((nameof(EstadoAptitudInbound.NoApto), nameof(CausaNoAptitudInbound.SinDocumentoValidado), null), null);

                var valorado = ValoradorRequisitoInbound.Evaluar([exigido], delSujeto, dia, SujetoDe(trabajador),
                    estaAceptada: e => CuentaEn(e, dia))[0];
                if (RevelaSalud(deEseDia, fila.TipoDocumentoId, valorado, delSujeto))
                    return null;

                var valor = Valor(valorado.Resultado);
                var sinEsperarAlProceso = ValoradorRequisitoInbound.Evaluar([exigido], delSujeto, dia, SujetoDe(trabajador),
                    estaAceptada: e => EvidenciasInboundProyeccion.EstaAceptada(e)
                        && DiaDeNegocio.De(APrecisionDePostgres(e.ValidadaEnUtc)) <= dia)[0];
                var desdeSuVeredicto = Valor(sinEsperarAlProceso.Resultado);
                var causaFirme = !RevelaSalud(deEseDia, fila.TipoDocumentoId, sinEsperarAlProceso, delSujeto)
                    && desdeSuVeredicto.Estado == valor.Estado && desdeSuVeredicto.Causa == valor.Causa;
                return new(valor, causaFirme ? valor : null);
            }

            bool CuentaEn(EvidenciaInbound evidencia, DateOnly dia)
            {
                if (!EvidenciasInboundProyeccion.EstaAceptada(evidencia))
                    return false;
                if (!cuentaDesde.TryGetValue(evidencia.Id, out var desde))
                {
                    var veredicto = APrecisionDePostgres(evidencia.ValidadaEnUtc);
                    var diaDelVeredicto = DiaDeNegocio.De(veredicto);
                    desde = DiaDeProceso(evidencia.Id, veredicto, diaDelVeredicto) is { } proceso && proceso > diaDelVeredicto
                        ? proceso : diaDelVeredicto;
                    cuentaDesde.Add(evidencia.Id, desde);
                }
                return dia >= desde;
            }

            // El día en que este suscriptor procesó el aviso del veredicto favorable vigente; sin procesar, o si es el aviso en
            // curso, hoy. Varios candidatos: el más tardío.
            DateOnly? DiaDeProceso(Guid evidenciaId, DateTime veredicto, DateOnly diaDelVeredicto)
            {
                var suyos = avisos.Where(a => a.Detalle is { Aceptada: true, InstanteVeredictoUtc: { } instante } detalle
                    && detalle.EvidenciaId == evidenciaId && APrecisionDePostgres(instante) == veredicto).ToList();
                // Un aviso v1 no nombra la evidencia: cualquiera del mismo día y no anterior al veredicto puede ser el suyo.
                if (suyos.Count == 0)
                    suyos = avisos.Where(a => a.Aviso.VersionEsquema == 1
                        && APrecisionDePostgres(a.Aviso.OcurridoEnUtc) >= veredicto
                        && DiaDeNegocio.De(APrecisionDePostgres(a.Aviso.OcurridoEnUtc)) == diaDelVeredicto).ToList();
                // shortcut: un veredicto sin aviso conservado (anterior a los avisos de veredicto, o sembrado) cuenta desde su
                // día, porque no hay registro de cuándo se observó.
                if (suyos.Count == 0)
                    return null;
                return suyos.Max(a => a.Aviso.EventoId == evento.Id || a.Aviso.ProcesadoEnUtc is not { } procesado
                    ? hoy : DiaDeNegocio.De(procesado));
            }
        }

        async Task<ExigenciasDelCentro> ExigenciasAsync(ContratoAcceso delContrato, DateOnly dia)
        {
            if (!exigenciasPorDia.TryGetValue(dia, out var exigencias))
            {
                exigencias = await ValoradorRequisitoInbound.ExigidosAsync(contratos, plantillas, tipos, delContrato.CentroId,
                    [delContrato], dia, false, cancellationToken);
                exigenciasPorDia.Add(dia, exigencias);
            }
            return exigencias;
        }

        async Task<DateOnly> InicioDelPeriodoDeExigenciasAsync(ContratoAcceso delContrato, DateOnly desde, DateOnly dia)
        {
            if (fechasDeCambioDeExigencias is null)
            {
                var actividades = await contratos.ActividadesContrato.AsNoTracking().Where(a => a.ContratoAccesoId == delContrato.Id)
                    .Select(a => new { Desde = a.VigenteDesde, Hasta = a.VigenteHasta }).ToListAsync(cancellationToken);
                var excepciones = await plantillas.ExcepcionesRequisito.AsNoTracking().Where(e => e.ContratoAccesoId == delContrato.Id)
                    .Select(e => new { Desde = (DateOnly?)e.VigenteDesde, Hasta = e.VigenteHasta }).ToListAsync(cancellationToken);
                var ajustes = await plantillas.AjustesRequisitoContrato.AsNoTracking().Where(a => a.ContratoAccesoId == delContrato.Id)
                    .Select(a => new { Desde = (DateOnly?)a.VigenteDesde, Hasta = a.VigenteHasta }).ToListAsync(cancellationToken);
                // Antes del inicio del contrato no cuenta ninguna de sus Actividades (ActividadCuentaEn): el inicio también
                // cambia lo exigido.
                fechasDeCambioDeExigencias = [delContrato.FechaInicio];
                foreach (var ventana in actividades.Concat(excepciones).Concat(ajustes))
                {
                    if (ventana.Desde is { } inicio)
                        fechasDeCambioDeExigencias.Add(inicio);
                    if (ventana.Hasta is { } fin && fin < DateOnly.MaxValue)
                        fechasDeCambioDeExigencias.Add(fin.AddDays(1));
                }
            }

            return fechasDeCambioDeExigencias.Where(fecha => fecha > desde && fecha <= dia).DefaultIfEmpty(desde).Max();
        }

        async Task ValorarActualAsync(ContratoAcceso contratoActual)
        {
            // shortcut: revalora el contrato del hecho, acotar por sujeto y equivalencias cuando el volumen lo requiera
            var participaciones = ParticipacionesEn(contratoActual, hoy);
            var exigencias = await ExigenciasAsync(contratoActual, hoy);
            // El suscriptor del Tenant TCE incorpora los «No apto» de otros contratos del Centro sin recortar por Asignación de Cartera.
            var noAptosDelCentro = await ValoradorRequisitoInbound.NoAptosDelCentroAsync(
                contratos, evidencias, contratoActual.CentroId, [contratoActual], evidenciasDelContrato, null, _ => Task.FromResult(true), cancellationToken);
            var porTrabajador = evidenciasDelContrato.ToLookup(e => e.TrabajadorOrigenId);
            await ValorarAsync(null, porTrabajador[null].ToList(), []);
            foreach (var trabajador in porTrabajador.Where(g => g.Key.HasValue))
            {
                var ajenas = noAptosDelCentro[trabajador.Key!.Value].Where(e => e.ContratoAccesoId != contratoActual.Id).ToList();
                await ValorarAsync(trabajador.Key, trabajador.Concat(ajenas).ToList(), ajenas);
            }

            async Task ValorarAsync(Guid? trabajador, IReadOnlyList<EvidenciaInbound> delSujeto, IReadOnlyList<EvidenciaInbound> ajenas)
            {
                var exigidos = exigencias.De(contratoActual, EntidadDe(trabajador), trabajador);
                var valorados = ValoradorRequisitoInbound.Evaluar(exigidos, delSujeto, hoy, SujetoDe(trabajador),
                    ajenas.Select(e => e.Id).ToHashSet());
                for (var i = 0; i < exigidos.Count; i++)
                {
                    var exigido = exigidos[i];
                    var tipo = exigido.TipoDocumentoId;
                    var valorado = valorados[i];
                    // Límite aceptado (#393): una equivalencia de salud en N2/N3 impone SoloEstadoActual aunque oculte
                    // un «No apto» histórico. La protección de los datos de salud prevalece sobre el historial.
                    var revelaSalud = RevelaSalud(exigencias, tipo, valorado, delSujeto);
                    var resultado = valorado.Resultado;
                    // La fecha por tiempo no depende del aviso que se procese: cualquier veredicto posterior a esa fecha la
                    // descarta (FechaPorTiempoAsync) y Registrar no la aplica si el vencimiento ya grabado es otro.
                    var porTiempo = revelaSalud ? null : await FechaPorTiempoAsync(exigido, resultado);
                    var sujeto = trabajador ?? Guid.Empty;
                    foreach (var participacion in participaciones)
                    {
                        var clave = (participacion.Id, sujeto, tipo);
                        if (!actuales.Remove(clave, out var actual))
                            actual = NuevaFila(contratoActual, participacion, sujeto, tipo);

                        var efecto = porTiempo is { } dia && VigenciaCumplimientoInbound.ParticipacionEn(contratoActual, participacion, dia)
                            ? dia : (DateOnly?)null;
                        Registrar(actual, resultado.Estado.ToString(), resultado.Causa?.ToString(),
                            resultado.Vencimiento, hoy, revelaSalud, efecto);
                    }
                }

                async Task<DateOnly?> FechaPorTiempoAsync(RequisitoExigido exigido, ResultadoRequisito resultado)
                {
                    // ContratoEn mira el fin contratado que se conocía ese día: una renovación posterior no cambia la fecha.
                    if (resultado.FechaEfectoPorTiempo is not { } dia || dia >= hoy
                        || !VigenciaCumplimientoInbound.ContratoEn(contratoActual, dia))
                        return null;

                    // El peor nivel propone la fecha. Todos los niveles y las equivalencias tienen que respaldar
                    // el resultado con veredictos ya vigentes en esa fecha. Ante un veredicto posterior se espera su aviso.
                    var corteUtc = DiaDeNegocio.InicioEnUtc(dia.AddDays(1));
                    var deEseDia = await ExigenciasAsync(contratoActual, dia);
                    var exigidoEseDia = deEseDia.De(contratoActual, EntidadDe(trabajador), trabajador)
                        .SingleOrDefault(r => r.TipoDocumentoId == exigido.TipoDocumentoId);
                    if (exigidoEseDia is null)
                        return null;

                    var tiposRelevantes = exigido.Niveles.Concat(exigidoEseDia.Niveles).SelectMany(n => n.Tipos).ToHashSet();
                    if (delSujeto.Any(e => tiposRelevantes.Contains(e.TipoDocumentoId)
                        && (e.ValidadaEnUtc >= corteUtc || e.RechazadaEnUtc >= corteUtc)))
                        return null;

                    var eseDia = ValoradorRequisitoInbound.Evaluar([exigidoEseDia], delSujeto, dia, SujetoDe(trabajador))[0];
                    return !RevelaSalud(deEseDia, exigido.TipoDocumentoId, eseDia, delSujeto) && Valor(eseDia.Resultado) == Valor(resultado)
                        ? dia : null;
                }
            }
        }

        EstadoCumplimientoInbound NuevaFila(ContratoAcceso delContrato, ParticipacionContratoAcceso participacion, Guid sujeto, Guid tipo)
        {
            var actual = new EstadoCumplimientoInbound(delContrato.Id, participacion.Id, participacion.EmpresaContratistaId, sujeto, tipo);
            escritura.Agregar(actual);
            return actual;
        }

        // La observación de hoy, o la retirada. Solo la caducidad por tiempo y la retirada se fechan antes de hoy, y nunca
        // antes del último cambio grabado ni para dar a un día pasado una acreditación que no tenía.
        void Registrar(EstadoCumplimientoInbound actual, string? estado, string? causa, DateOnly? vencimiento,
            DateOnly fecha, bool revelaSalud = false, DateOnly? porTiempo = null, CambioCumplimientoInbound? alRetirar = null)
        {
            ultimos.TryGetValue(actual.Id, out var ultimo);
            var observado = (estado, causa, vencimiento);
            if (porTiempo is { } caducidad && (ultimo is null || ultimo.Vencimiento == vencimiento))
                fecha = caducidad;
            if (ultimo is not null && fecha < ultimo.FechaEfecto)
            {
                if (estado is null)
                    ultimo = alRetirar;
                else
                    fecha = ultimo.FechaEfecto;
            }
            if (estado is not null && fecha < hoy && SubeAcreditacion(Valor(ultimo), observado))
                fecha = hoy;
            var cambioDeHistorial = observado != Valor(ultimo);
            var revision = actual.Revision;
            var cambio = actual.Aplicar(estado, causa, vencimiento, fecha, revelaSalud, cambioDeHistorial);
            if (revision == actual.Revision && cambioDeHistorial && !revelaSalud)
                cambio = actual.RegistrarCambioHistorico(estado, causa, vencimiento, fecha);
            if (cambio is not null)
                Grabar(cambio);
        }
    }

    /// <summary>Desde qué día y sobre qué filas reconcilia un aviso de veredicto (sin sujeto, todas las del contrato).</summary>
    private sealed record Alcance(DateOnly Desde, Guid? Sujeto, Dictionary<Guid, DateOnly>? RechazosAnteriores = null)
    {
        public DateOnly DesdePara(Guid sujeto) => RechazosAnteriores?.GetValueOrDefault(sujeto, Desde) ?? Desde;
        public bool AfectaAlPasado(DateOnly hoy) => Desde < hoy || RechazosAnteriores?.Values.Any(d => d < hoy) == true;
    }

    /// <summary>
    /// La valoración de un día pasado: <see cref="Valor"/> decide si baja; <see cref="ParaLaCausa"/>, a igual estado, la causa
    /// (null si no se pudo valorar, con el requisito sin resolver).
    /// </summary>
    private sealed record Valoracion(
        (string? Estado, string? Causa, DateOnly? Vencimiento) Valor,
        (string? Estado, string? Causa, DateOnly? Vencimiento)? ParaLaCausa);

    private static bool Acredita((string? Estado, string? Causa, DateOnly? Vencimiento) valor) =>
        Gravedad(valor) is >= 0 and < (int)EstadoAptitudInbound.NoApto;

    /// <summary>
    /// ¿Escribir <paramref name="nuevo"/> sobre un día que tenía <paramref name="previo"/> le da una acreditación que no tenía?
    /// Apto o «En tolerancia» sobre nada, una retirada o un «No apto», o Apto sobre «En tolerancia». La regla «nunca sube»
    /// (#393) lo prohíbe en cualquier día anterior al de proceso.
    /// </summary>
    private static bool SubeAcreditacion((string? Estado, string? Causa, DateOnly? Vencimiento) previo,
        (string? Estado, string? Causa, DateOnly? Vencimiento) nuevo) =>
        Acredita(nuevo) && (!Acredita(previo) || Gravedad(nuevo) < Gravedad(previo));

    private static int Gravedad((string? Estado, string? Causa, DateOnly? Vencimiento) valor) =>
        Enum.TryParse<EstadoAptitudInbound>(valor.Estado, out var estado) ? (int)estado : -1;

    private static List<ParticipacionContratoAcceso> ParticipacionesEn(ContratoAcceso contrato, DateOnly dia) =>
        contrato.Participaciones.Where(p => VigenciaCumplimientoInbound.ParticipacionEn(contrato, p, dia)).ToList();

    private static (Alcance Revision, int Candidatos) AlcanceV1(
        DateTime ocurridoEnUtc, IReadOnlyList<EvidenciaInbound> evidenciasDelContrato)
    {
        // El aviso v1 no identifica la evidencia. Se registra en el mismo comando que su veredicto, pero ese guardado puede
        // cruzar medianoche: por eso cuentan también los rechazos del día anterior, y solo los de ese día. Un rechazo más
        // antiguo no es el de este aviso (EvidenciaInbound conserva el último rechazo aunque se revalide), y contarlo haría
        // revisar meses de historial con cualquier aviso v1 ajeno. Una validación anterior no adelanta el inicio.
        var ocurrencia = APrecisionDePostgres(ocurridoEnUtc);
        var fecha = DiaDeNegocio.De(ocurrencia);
        var inicio = DiaDeNegocio.InicioEnUtc(fecha);
        var inicioDeRechazos = DiaDeNegocio.InicioEnUtc(fecha.AddDays(-1));
        var veredictos = evidenciasDelContrato.SelectMany(e => new[]
            {
                (Evidencia: e, Instante: (DateTime?)e.ValidadaEnUtc, Aceptada: true),
                (Evidencia: e, Instante: e.RechazadaEnUtc, Aceptada: false)
            })
            .Where(v => v.Instante.HasValue).ToList();
        var candidatos = veredictos.Where(v => v.Instante >= (v.Aceptada ? inicio : inicioDeRechazos)
            && APrecisionDePostgres(v.Instante!.Value) <= ocurrencia).ToList();
        // Solo se conserva la última validación y el último rechazo. Un veredicto posterior puede haber sustituido al del aviso.
        var sobrescrito = veredictos.Any(v => APrecisionDePostgres(v.Instante!.Value) > ocurrencia);
        if (!sobrescrito && candidatos is [var unico] && !unico.Evidencia.SoloConclusionAptitud)
            return (new(DiaDeNegocio.De(unico.Instante!.Value), unico.Evidencia.TrabajadorOrigenId ?? Guid.Empty), 1);

        var anteriores = candidatos.Where(v => !v.Evidencia.SoloConclusionAptitud && v.Instante < inicio)
            .GroupBy(v => v.Evidencia.TrabajadorOrigenId ?? Guid.Empty)
            .ToDictionary(g => g.Key, g => DiaDeNegocio.De(g.Min(v => v.Instante!.Value)));
        return (new(fecha, null, anteriores), candidatos.Count);
    }

    // PostgreSQL conserva microsegundos. El JSON del aviso puede conservar los ticks originales del reloj.
    private static DateTime APrecisionDePostgres(DateTime instante) => instante.AddTicks(-(instante.Ticks % 10));

    private static EntidadRequisito EntidadDe(Guid? trabajador) =>
        trabajador.HasValue ? EntidadRequisito.Trabajador : EntidadRequisito.Empresa;

    private static SujetoDelRequisitoInbound SujetoDe(Guid? trabajador) =>
        trabajador.HasValue ? SujetoDelRequisitoInbound.Trabajador : SujetoDelRequisitoInbound.EmpresaContratista;

    private static bool RevelaSalud(ExigenciasDelCentro exigencias, Guid tipo, RequisitoValorado valorado,
        IReadOnlyList<EvidenciaInbound> delSujeto) =>
        // Cuando «No aplica» elimina todos los niveles, se conserva la protección del tipo y de la evidencia.
        valorado.RevelaSalud || !RecalcularCumplimientoInbound.AdmiteDetalleDelVeredicto(exigencias.Tipo(tipo)?.Sensibilidad)
        || delSujeto.Any(e => e.TipoDocumentoId == tipo && e.SoloConclusionAptitud);

    private static (string? Estado, string? Causa, DateOnly? Vencimiento) Valor(ResultadoRequisito? resultado) =>
        resultado is null ? default : (resultado.Estado.ToString(), resultado.Causa?.ToString(), resultado.Vencimiento);

    private static (string? Estado, string? Causa, DateOnly? Vencimiento) Valor(CambioCumplimientoInbound? cambio) =>
        (cambio?.Estado, cambio?.Causa, cambio?.Vencimiento);
}
