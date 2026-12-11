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
/// <b>Solo degradar</b> (decisión de 2026-12-10, #393): la reconstrucción de un día anterior al día de proceso puede dejarlo
/// igual o bajarlo (de Apto a «En tolerancia» o a «No apto», o retirarlo), pero nunca le da una acreditación que no tenía
/// grabada (<see cref="SubeAcreditacion"/>). Un rechazo procesado tarde se fecha en su día y degrada los días posteriores
/// ya grabados; una validación procesada tarde no acredita su día ni los siguientes: su Apto se fecha el día de proceso.
/// </para>
/// <para>
/// Un veredicto procesado después de su día revisa, solo para degradar, todas las filas grabadas del sujeto cuyo requisito
/// admite el tipo documental de la evidencia, también las de participaciones, contratos o requisitos que empiezan después
/// de ese día y las de un contrato que ya no está Activo, en los días en que tienen grabada una acreditación. Un aviso v1 cuyo veredicto no se identifica con certeza no adivina el candidato: revisa así, solo para
/// degradar, todos los requisitos del contrato desde su día, con los avisos v2 posteriores a él, y queda registrado.
/// </para>
/// <para>
/// Hueco aceptado: la configuración documental (plantilla, equivalencias, tolerancia) no tiene vigencia versionada, así que
/// la valoración de un día pasado usa la que hay al procesar, y un cambio de configuración posterior a ese día puede dejar
/// en él un «No apto» falso; nunca un Apto falso, porque solo se degrada. Seguimiento en la issue #486.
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

    public async Task ProcesarAsync(EventoBandejaSalidaLeido evento, CancellationToken cancellationToken)
    {
        var porVeredicto = evento.Tipo == RecalcularCumplimientoInbound.TipoPorVeredicto;
        var avisoV1SinDetalle = porVeredicto && evento.VersionEsquema == 1;
        if (evento.VersionEsquema != 1 && !(porVeredicto && evento.VersionEsquema == 2))
            throw new InvalidOperationException("Versión de evento de cumplimiento Inbound desconocida.");

        await escritura.SerializarRecalculoAsync(evento.AgregadoId);
        var hoy = DiaDeNegocio.Hoy(reloj);
        var estados = lectura.EstadosCumplimientoInbound.Where(e => e.ContratoAccesoId == evento.AgregadoId);
        var actuales = await estados.AsTracking()
            .ToDictionaryAsync(e => (e.ParticipacionId, e.TrabajadorOrigenId, e.TipoDocumentoId), cancellationToken);
        var ultimos = await UltimosCambiosAsync(hoy);
        var veredicto = porVeredicto && evento.VersionEsquema == 2
            ? RecalcularCumplimientoInbound.Leer(evento.Payload) : null;
        var historicos = new Dictionary<(Guid Participacion, Guid Trabajador, Guid Tipo), Reconstruido>();
        // Los cambios grabados en este proceso: el contexto falso de los tests ya los devuelve en sus consultas.
        var propios = new HashSet<CambioCumplimientoInbound>(ReferenceEqualityComparer.Instance);
        var retiradasPorRechazo = new Dictionary<(Guid Participacion, Guid Trabajador, Guid Tipo), DateOnly>();
        var contrato = await contratos.ContratosAcceso.AsNoTracking().Include(c => c.Participaciones).Include(c => c.HistorialVigencia)
            .SingleOrDefaultAsync(c => c.Id == evento.AgregadoId, cancellationToken);
        var cortes = ultimos;
        var exigenciasPorDia = new Dictionary<DateOnly, ExigenciasDelCentro>();
        HashSet<DateOnly>? fechasDeCambioDeExigencias = null;

        if (contrato is not null)
        {
            var delContrato = await evidencias.EvidenciasInbound.AsNoTracking()
                .Where(e => e.ContratoAccesoId == contrato.Id).ToListAsync(cancellationToken);
            var candidatosV1 = 0;
            if (avisoV1SinDetalle)
                (veredicto, candidatosV1) = RecuperarVeredictoV1(contrato.Id, evento.OcurridoEnUtc, delContrato);

            if (veredicto is { Aceptada: { } aceptada, InstanteVeredictoUtc: { } instante, FechaEfectiva: { } fecha }
                && veredicto.ContratoAccesoId == contrato.Id && fecha <= hoy && fecha == DiaDeNegocio.De(instante)
                && delContrato.SingleOrDefault(e => e.Id == veredicto.EvidenciaId) is { SoloConclusionAptitud: false } origen)
            {
                var reconstruye = VigenciaCumplimientoInbound.ContratoEn(contrato, fecha)
                    || VigenciaCumplimientoInbound.RechazoQueRetira(contrato, aceptada, fecha);
                var soloRetirar = !VigenciaCumplimientoInbound.ContratoEn(contrato, fecha);
                var exigencias = await ExigenciasAsync(contrato, fecha);
                var delSujeto = delContrato.Where(e => e.TrabajadorOrigenId == origen.TrabajadorOrigenId).ToList();
                // La sensibilidad es la del tipo de la evidencia, no la de las capas que cuentan el día del veredicto: un requisito
                // que empieza después (una Actividad o un contrato posteriores) puede pedir un tipo que ese día no pedía nadie.
                var tipoDeLaEvidencia = await tipos.TiposDocumento.AsNoTracking()
                    .SingleOrDefaultAsync(t => t.Id == origen.TipoDocumentoId, cancellationToken);
                var admiteDetalle = RecalcularCumplimientoInbound.AdmiteDetalleDelVeredicto(tipoDeLaEvidencia?.Sensibilidad);
                var exigidos = reconstruye && admiteDetalle
                    ? exigencias.De(contrato, EntidadDe(origen.TrabajadorOrigenId), origen.TrabajadorOrigenId)
                        .Where(r => r.Niveles.Any(n => n.Tipos.Contains(origen.TipoDocumentoId))).ToList()
                    : [];
                // Un contrato en el que el día del veredicto aún no contaba, o que ya no está Activo, puede tener días posteriores
                // grabados que el bucle del día no cubre.
                var revisaPosteriores = admiteDetalle && fecha < hoy;
                // La bandeja conserva los veredictos previos aunque la evidencia se haya vuelto a validar o rechazar.
                var inicioUtc = DiaDeNegocio.InicioEnUtc(fecha);
                var corteUtc = DiaDeNegocio.InicioEnUtc(fecha.AddDays(1));
                var avisos = (exigidos.Count > 0 || revisaPosteriores)
                    && delSujeto.Any(e => e.RechazadaEnUtc.HasValue && e.ValidadaEnUtc >= inicioUtc)
                    ? await escritura.LeerVeredictosAsync(contrato.Id, cancellationToken) : [];
                var porEvidencia = PorEvidencia(avisos.Select(RecalcularCumplimientoInbound.Leer)
                    .OfType<RecalcularCumplimientoInbound>().Append(veredicto), contrato.Id);
                if (exigidos.Count > 0)
                {
                    bool AceptadaAntesDe(EvidenciaInbound e, DateTime hastaUtc) =>
                        SuscriptorCumplimientoInbound.AceptadaAntesDe(e, hastaUtc, porEvidencia);

                    var valorados = ValoradorRequisitoInbound.Evaluar(exigidos, delSujeto, fecha,
                        SujetoDe(origen.TrabajadorOrigenId), estaAceptada: e => AceptadaAntesDe(e, corteUtc));
                    var alInicioDelDia = ValoradorRequisitoInbound.Evaluar(exigidos, delSujeto, fecha,
                        SujetoDe(origen.TrabajadorOrigenId), estaAceptada: e => AceptadaAntesDe(e, inicioUtc));
                    var antesDelVeredicto = ValoradorRequisitoInbound.Evaluar(exigidos, delSujeto, fecha,
                        SujetoDe(origen.TrabajadorOrigenId), estaAceptada: e => AceptadaAntesDe(e, APrecisionDePostgres(instante)));
                    var participaciones = ParticipacionesEn(contrato, fecha);
                    if (fecha < hoy)
                        cortes = await UltimosCambiosAsync(fecha);
                    for (var i = 0; i < exigidos.Count; i++)
                    {
                        var exigido = exigidos[i];
                        var tipo = exigido.TipoDocumentoId;
                        var valorado = valorados[i];
                        var enDiaAsync = EnDia(origen.TrabajadorOrigenId, tipo, fecha, delSujeto, porEvidencia);
                        var valor = Valor(valorado.Resultado);
                        if (RevelaSalud(exigencias, tipo, valorado, delSujeto))
                            continue;

                        foreach (var participacion in participaciones)
                        {
                            var sujeto = origen.TrabajadorOrigenId ?? Guid.Empty;
                            var clave = (participacion.Id, sujeto, tipo);
                            var cambioDelDia = actuales.TryGetValue(clave, out var fila) ? cortes.GetValueOrDefault(fila.Id) : null;
                            bool VigenteEn(DateOnly dia) => VigenciaCumplimientoInbound.ContratoEn(contrato, dia)
                                && VigenciaCumplimientoInbound.ParticipacionEn(contrato, participacion, dia);
                            if (valor == Valor(alInicioDelDia[i].Resultado) && valor == Valor(antesDelVeredicto[i].Resultado)
                                && !(cambioDelDia?.FechaEfecto == fecha && valor != Valor(cambioDelDia)))
                            {
                                // El día no cambia, pero un día posterior grabado antes de conocer el veredicto puede contradecirlo.
                                if (fila is not null && !soloRetirar && fecha < hoy)
                                    historicos.TryAdd(clave, new Reconstruido(fecha, null, enDiaAsync, VigenteEn));
                                continue;
                            }

                            if (soloRetirar)
                            {
                                // Sin saber si el contrato contaba ese día no se reconstruye: si el historial de ese día no
                                // coincide con el veredicto, la fila se retira desde el día del rechazo.
                                if (fila is not null && valor != Valor(cambioDelDia))
                                    retiradasPorRechazo[clave] = fecha;
                                continue;
                            }

                            if (fila is null)
                            {
                                // Sin nada grabado ese día, una acreditación del pasado no se escribe (solo degradar): la
                                // fila nace el día de proceso.
                                if (fecha < hoy && Acredita(valor))
                                    continue;
                                actuales.Add(clave, NuevaFila(contrato, participacion, sujeto, tipo));
                            }
                            historicos.Add(clave, new Reconstruido(fecha, valorado.Resultado, enDiaAsync, VigenteEn));
                        }
                    }
                }

                if (revisaPosteriores)
                {
                    // Las filas del sujeto que el bucle anterior no cubre (participación, contrato o requisito que empiezan
                    // después del día del veredicto) pueden tener grabado un Apto que el veredicto desmiente: se revisan
                    // solo para degradar, y solo los días en que su requisito admite el tipo de la evidencia. Un contrato que ya
                    // no está Activo no cuenta ningún día (ContratoEn) y no guarda desde cuándo dejó de contar: sus filas se
                    // revisan los días en que tienen grabada una acreditación, que es cuando contaban. La revisión solo baja lo
                    // grabado (ReconciliarPosterioresAsync sin arrastre) y no escribe en un día sin acreditación grabada. Lo que
                    // un rechazo ya retira (RechazoQueRetira) no se revisa: se retira entero.
                    var sujetoDeLaFila = origen.TrabajadorOrigenId ?? Guid.Empty;
                    var activo = contrato.Estado == EstadoContratoAcceso.Activo;
                    foreach (var (clave, fila) in actuales)
                    {
                        if (clave.TrabajadorOrigenId != sujetoDeLaFila || fila.SoloEstadoActual || historicos.ContainsKey(clave)
                            || retiradasPorRechazo.ContainsKey(clave)
                            || contrato.Participaciones.SingleOrDefault(p => p.Id == fila.ParticipacionId) is not { } participacion)
                            continue;

                        historicos.Add(clave, new Reconstruido(fecha, null,
                            EnDia(origen.TrabajadorOrigenId, fila.TipoDocumentoId, fecha, delSujeto, porEvidencia, origen.TipoDocumentoId),
                            dia => !activo || (VigenciaCumplimientoInbound.ContratoEn(contrato, dia)
                                && VigenciaCumplimientoInbound.ParticipacionEn(contrato, participacion, dia))));
                    }
                }
            }

            var diaDelAviso = DiaDeNegocio.De(APrecisionDePostgres(evento.OcurridoEnUtc));
            if (avisoV1SinDetalle && veredicto is null && diaDelAviso < hoy)
                await RevalorarSinVeredictoCiertoAsync(contrato, delContrato, diaDelAviso, candidatosV1);

            if (VigenciaCumplimientoInbound.ContratoEn(contrato, hoy))
                await ValorarActualAsync(contrato, delContrato);
        }

        // shortcut: solo el hecho de la finalización fecha la retirada de un contrato finalizado; cualquier otro aviso procesado
        // después la fecha el día en que se observa, porque el contrato no guarda cuándo se finalizó; solo un rechazo que
        // retira (VigenciaCumplimientoInbound.RechazoQueRetira) la adelanta, a su día, para las filas que cambia.
        var diaDeFinalizacion = evento.Tipo == ContratoAccesoFinalizado.TipoEstable ? DiaDeNegocio.De(evento.OcurridoEnUtc) : (DateOnly?)null;
        DateOnly FechaDeRetirada((Guid, Guid, Guid) clave, Guid participacionId) =>
            contrato?.Participaciones.SingleOrDefault(p => p.Id == participacionId) is { } participacion
                ? VigenciaCumplimientoInbound.FechaDeRetirada(contrato, participacion, hoy, diaDeFinalizacion,
                    retiradasPorRechazo.TryGetValue(clave, out var rechazo) ? rechazo : (DateOnly?)null)
                : hoy;

        foreach (var grupo in actuales.GroupBy(f => FechaDeRetirada(f.Key, f.Value.ParticipacionId)))
        {
            var alRetirar = grupo.Key < hoy ? await UltimosCambiosAsync(grupo.Key) : ultimos;
            foreach (var (clave, retirado) in grupo)
            {
                await RegistrarAsync(retirado, null, null, null, grupo.Key, historicos.GetValueOrDefault(clave),
                    alRetirar: alRetirar.GetValueOrDefault(retirado.Id));
                if (!retiradasPorRechazo.ContainsKey(clave) || retirado.SoloEstadoActual)
                    continue;

                // Lo grabado después del día de la retirada se observó sin conocer el rechazo: también se retira.
                var posteriores = (await HistorialGrabadoAsync(retirado.Id)).Where(c => c.FechaEfecto > grupo.Key)
                    .GroupBy(c => c.FechaEfecto).Select(g => g.Last());
                foreach (var delDia in posteriores)
                {
                    if (delDia.Estado is not null
                        && retirado.RegistrarCambioHistorico(null, null, null, delDia.FechaEfecto) is { } baja)
                        Grabar(baja);
                }
            }
        }

        void Grabar(CambioCumplimientoInbound cambio)
        {
            escritura.Agregar(cambio);
            propios.Add(cambio);
        }

        async Task<List<CambioCumplimientoInbound>> HistorialGrabadoAsync(Guid filaId)
        {
            var cambios = await lectura.CambiosCumplimientoInbound.AsNoTracking()
                .Where(c => c.EstadoCumplimientoId == filaId).ToListAsync(cancellationToken);
            return cambios.Where(c => !propios.Contains(c)).OrderBy(c => c.FechaEfecto).ThenBy(c => c.Revision).ToList();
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

        Func<DateOnly, Task<ResultadoRequisito?>> EnDia(Guid? trabajador, Guid tipo, DateOnly desde,
            List<EvidenciaInbound> delSujeto, IReadOnlyDictionary<Guid, List<RecalcularCumplimientoInbound>> porEvidencia,
            Guid? tipoDeLaEvidencia = null) =>
            async posterior =>
            {
                var inicioDelPeriodo = await InicioDelPeriodoDeExigenciasAsync(contrato!, desde, posterior);
                var deEseDia = await ExigenciasAsync(contrato!, inicioDelPeriodo);
                var exigidoEseDia = deEseDia.De(contrato!, EntidadDe(trabajador), trabajador)
                    .SingleOrDefault(r => r.TipoDocumentoId == tipo);
                if (exigidoEseDia is null
                    || tipoDeLaEvidencia is { } deLaEvidencia && !exigidoEseDia.Niveles.Any(n => n.Tipos.Contains(deLaEvidencia)))
                    return null;

                // Cada veredicto cuenta desde su propio día, aunque su aviso aún no se haya procesado.
                var hastaUtc = DiaDeNegocio.InicioEnUtc(posterior.AddDays(1));
                var resultado = ValoradorRequisitoInbound.Evaluar([exigidoEseDia], delSujeto, posterior,
                    SujetoDe(trabajador), estaAceptada: e => AceptadaAntesDe(e, hastaUtc, porEvidencia))[0];
                return RevelaSalud(deEseDia, tipo, resultado, delSujeto) ? null : resultado.Resultado;
            };

        async Task RevalorarSinVeredictoCiertoAsync(ContratoAcceso delContrato, List<EvidenciaInbound> delContratoEvidencias,
            DateOnly desde, int candidatos)
        {
            // Solo referencias técnicas (evento, contrato, día): ni nombres, ni documentos, ni datos de salud.
            registro?.LogWarning(
                "Aviso de cumplimiento Inbound v1 {EventoId} sin veredicto identificable con certeza ({Candidatos} candidatos del día) "
                + "en el contrato {ContratoAccesoId}: se revaloran sus requisitos desde {Desde} solo para degradar.",
                evento.Id, candidatos, delContrato.Id, desde);
            if (delContrato.Estado != EstadoContratoAcceso.Activo)
            {
                // Sin saber si fue un rechazo ni si el contrato contaba ese día, lo que sigue proyectado se retira desde entonces.
                if (VigenciaCumplimientoInbound.VentanaDelContratoIncluye(delContrato, desde))
                {
                    foreach (var (clave, fila) in actuales)
                    {
                        if (fila.Estado is not null)
                            retiradasPorRechazo[clave] = desde;
                    }
                }
                return;
            }

            // El veredicto de este aviso no está entre los v2 conservados y no se sabe de qué evidencia es: cuenta como un
            // rechazo de cada evidencia en el instante del aviso. Un aviso v2 posterior de esa evidencia vuelve a decidir; antes
            // de él solo acredita lo que demuestran los dos últimos veredictos de la evidencia (AceptadaAntesDe). En caso de
            // empate el rechazo supuesto va primero, así que falla cerrado.
            var instanteDelAviso = APrecisionDePostgres(evento.OcurridoEnUtc);
            var conAvisos = PorEvidencia(delContratoEvidencias
                .Select(e => new RecalcularCumplimientoInbound(delContrato.Id, string.Empty, PorVeredicto: true, EvidenciaId: e.Id,
                    InstanteVeredictoUtc: instanteDelAviso, FechaEfectiva: desde, Aceptada: false))
                .Concat((await escritura.LeerVeredictosAsync(delContrato.Id, cancellationToken))
                    .Select(RecalcularCumplimientoInbound.Leer).OfType<RecalcularCumplimientoInbound>()), delContrato.Id);
            foreach (var (clave, fila) in actuales)
            {
                if (fila.SoloEstadoActual || historicos.ContainsKey(clave)
                    || delContrato.Participaciones.SingleOrDefault(p => p.Id == fila.ParticipacionId) is not { } participacion)
                    continue;

                Guid? trabajador = fila.TrabajadorOrigenId == Guid.Empty ? null : fila.TrabajadorOrigenId;
                var delSujeto = delContratoEvidencias.Where(e => e.TrabajadorOrigenId == trabajador).ToList();
                historicos.Add(clave, new Reconstruido(desde.AddDays(-1), null,
                    EnDia(trabajador, fila.TipoDocumentoId, desde, delSujeto, conAvisos),
                    dia => VigenciaCumplimientoInbound.ContratoEn(delContrato, dia)
                        && VigenciaCumplimientoInbound.ParticipacionEn(delContrato, participacion, dia)));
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

        async Task ValorarActualAsync(ContratoAcceso contratoActual, List<EvidenciaInbound> delContrato)
        {
            // shortcut: revalora el contrato del hecho, acotar por sujeto y equivalencias cuando el volumen lo requiera
            var participaciones = ParticipacionesEn(contratoActual, hoy);
            var exigencias = await ExigenciasAsync(contratoActual, hoy);
            // El suscriptor del Tenant TCE incorpora los «No apto» de otros contratos del Centro sin recortar por Asignación de Cartera.
            var noAptosDelCentro = await ValoradorRequisitoInbound.NoAptosDelCentroAsync(
                contratos, evidencias, contratoActual.CentroId, [contratoActual], delContrato, null, _ => Task.FromResult(true), cancellationToken);
            var porTrabajador = delContrato.ToLookup(e => e.TrabajadorOrigenId);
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
                    var revelaSalud = RevelaSalud(exigencias, tipo, valorado, delSujeto);
                    var resultado = valorado.Resultado;
                    // La fecha por tiempo no depende del aviso que se procese: cualquier veredicto posterior a esa fecha la
                    // descarta (FechaPorTiempoAsync) y RegistrarAsync no la aplica si el vencimiento ya grabado es otro.
                    var porTiempo = revelaSalud ? null : await FechaPorTiempoAsync(exigido, resultado);
                    var sujeto = trabajador ?? Guid.Empty;
                    foreach (var participacion in participaciones)
                    {
                        var clave = (participacion.Id, sujeto, tipo);
                        if (!actuales.Remove(clave, out var actual))
                            actual = NuevaFila(contratoActual, participacion, sujeto, tipo);

                        var efecto = porTiempo is { } dia && VigenciaCumplimientoInbound.ParticipacionEn(contratoActual, participacion, dia)
                            ? dia : (DateOnly?)null;
                        await RegistrarAsync(actual, resultado.Estado.ToString(), resultado.Causa?.ToString(),
                            resultado.Vencimiento, hoy, historicos.GetValueOrDefault(clave), revelaSalud, efecto);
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

        async Task RegistrarAsync(EstadoCumplimientoInbound actual, string? estado, string? causa, DateOnly? vencimiento,
            DateOnly fecha, Reconstruido? reconstruido, bool revelaSalud = false, DateOnly? porTiempo = null,
            CambioCumplimientoInbound? alRetirar = null)
        {
            ultimos.TryGetValue(actual.Id, out var ultimo);
            var observado = (estado, causa, vencimiento);
            var registrarVeredicto = false;
            if (!revelaSalud && !actual.SoloEstadoActual && reconstruido is not null)
            {
                var dia = reconstruido.Fecha;
                (string? Estado, string? Causa, DateOnly? Vencimiento)? arrastre = null;
                var alCierre = cortes.GetValueOrDefault(actual.Id);
                // Una transición anterior puede llegar después y cambiar el valor que arrastra este día.
                if (reconstruido.Resultado is { } resultadoDelDia
                    && (alCierre?.FechaEfecto != dia || Valor(resultadoDelDia) != Valor(alCierre)))
                {
                    var valor = Valor(resultadoDelDia);
                    if (valor == observado && dia == fecha)
                    {
                        registrarVeredicto = true;
                    }
                    // Solo degradar: un día pasado que ganaría acreditación conserva lo grabado, y la acreditación se fecha
                    // el día de proceso (ValorarActualAsync).
                    else if (!(dia < hoy && SubeAcreditacion(Valor(alCierre), valor))
                        && actual.RegistrarCambioHistorico(valor.Estado, valor.Causa, valor.Vencimiento, dia) is { } historico)
                    {
                        Grabar(historico);
                        if (ultimo is null || ultimo.FechaEfecto <= dia)
                            ultimo = historico;
                        arrastre = valor;
                    }
                }

                if (await ReconciliarPosterioresAsync(actual, reconstruido, arrastre) is { } posterior
                    && (ultimo is null || ultimo.FechaEfecto <= posterior.FechaEfecto))
                    ultimo = posterior;
            }

            if (!registrarVeredicto && porTiempo is { } caducidad && (ultimo is null || ultimo.Vencimiento == vencimiento))
                fecha = caducidad;
            if (ultimo is not null && fecha < ultimo.FechaEfecto)
            {
                if (estado is null)
                    ultimo = alRetirar;
                else
                    fecha = ultimo.FechaEfecto;
            }
            // Solo degradar: un cambio fechado en un día pasado (por tiempo, o arrastrado al último cambio grabado) no da a
            // ese día una acreditación que no tenía; entonces se fecha el día de proceso.
            if (estado is not null && fecha < hoy && SubeAcreditacion(Valor(ultimo), observado))
                fecha = hoy;
            var cambioDeHistorial = registrarVeredicto || observado != Valor(ultimo);
            var revision = actual.Revision;
            var cambio = actual.Aplicar(estado, causa, vencimiento, fecha, revelaSalud, cambioDeHistorial);
            if (revision == actual.Revision && cambioDeHistorial && !revelaSalud)
                cambio = actual.RegistrarCambioHistorico(estado, causa, vencimiento, fecha);
            if (cambio is not null)
                Grabar(cambio);
        }

        // Rehace los días posteriores a la reconstrucción hasta hoy. Mientras no haya otro cambio grabado, cada día toma la
        // valoración con los veredictos conocidos a su cierre (arrastre del día registrado) hasta la primera retirada, sin
        // superar en un día pasado la acreditación que tenía grabada. Desde el primer cambio grabado, o sin arrastre, solo se
        // degrada lo grabado. En ningún caso un día pasado gana una acreditación (solo degradar, #393).
        // shortcut: N+1 dentro del cerrojo (una lectura del historial por fila revisada), acotarlo cuando el volumen por sujeto
        // lo justifique.
        async Task<CambioCumplimientoInbound?> ReconciliarPosterioresAsync(EstadoCumplimientoInbound fila, Reconstruido reconstruido,
            (string? Estado, string? Causa, DateOnly? Vencimiento)? arrastre)
        {
            if (reconstruido.Fecha >= hoy)
                return null;

            var grabados = await HistorialGrabadoAsync(fila.Id);
            var original = Valor(grabados.LastOrDefault(c => c.FechaEfecto <= reconstruido.Fecha));
            var efectivo = arrastre ?? original;
            var arrastrando = arrastre.HasValue;
            var retirado = false;
            CambioCumplimientoInbound? ultimoGrabado = null;
            for (var dia = reconstruido.Fecha.AddDays(1); dia <= hoy; dia = dia.AddDays(1))
            {
                if (grabados.LastOrDefault(c => c.FechaEfecto == dia) is { } delDia)
                {
                    original = Valor(delDia);
                    efectivo = original;
                    arrastrando = false;
                }

                (string? Estado, string? Causa, DateOnly? Vencimiento) objetivo;
                if (arrastrando)
                {
                    if (retirado)
                        continue;
                    var vigente = reconstruido.VigenteEn(dia);
                    objetivo = vigente ? Valor(await reconstruido.EnDiaAsync(dia)) : default;
                    retirado = !vigente;
                    // Solo degradar: un día pasado no supera lo que tenía grabado; sin nada grabado se mantiene el arrastre.
                    if (dia < hoy && SubeAcreditacion(original, objetivo))
                        objetivo = Gravedad(original) >= 0 ? original : efectivo;
                }
                else
                {
                    if (efectivo == original && !Acredita(original))
                        continue;
                    var enDia = reconstruido.VigenteEn(dia) ? Valor(await reconstruido.EnDiaAsync(dia)) : default;
                    objetivo = Empeora(original, enDia) ? enDia : original;
                }

                if (objetivo != efectivo
                    && fila.RegistrarCambioHistorico(objetivo.Estado, objetivo.Causa, objetivo.Vencimiento, dia) is { } cambio)
                {
                    Grabar(cambio);
                    efectivo = objetivo;
                    ultimoGrabado = cambio;
                }
            }
            return ultimoGrabado;
        }
    }

    private static Dictionary<Guid, List<RecalcularCumplimientoInbound>> PorEvidencia(
        IEnumerable<RecalcularCumplimientoInbound> veredictos, Guid contratoId) =>
        veredictos
            .Where(v => v.ContratoAccesoId == contratoId && v.EvidenciaId.HasValue
                && v.Aceptada.HasValue && v.InstanteVeredictoUtc.HasValue)
            .GroupBy(v => v.EvidenciaId!.Value)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(v => v.InstanteVeredictoUtc).ToList());

    private static bool AceptadaAntesDe(EvidenciaInbound e, DateTime hastaUtc,
        IReadOnlyDictionary<Guid, List<RecalcularCumplimientoInbound>> porEvidencia)
    {
        var aceptadaHoy = EvidenciasInboundProyeccion.EstaAceptada(e);
        var validada = APrecisionDePostgres(e.ValidadaEnUtc);
        var rechazada = e.RechazadaEnUtc is { } rechazo ? APrecisionDePostgres(rechazo) : (DateTime?)null;
        if ((aceptadaHoy ? validada : rechazada) < hastaUtc)
            return aceptadaHoy;
        // Entre los dos últimos veredictos basta la evidencia. Para un corte anterior hacen falta los avisos; sin ellos, falla
        // cerrado: un veredicto sobrescrito sin aviso v2 no acredita.
        if (aceptadaHoy && rechazada < hastaUtc)
            return false;
        if (!aceptadaHoy && validada < hastaUtc)
            return true;
        return porEvidencia.GetValueOrDefault(e.Id)?.FirstOrDefault(v =>
            APrecisionDePostgres(v.InstanteVeredictoUtc!.Value) < hastaUtc)?.Aceptada == true;
    }

    private static bool Acredita((string? Estado, string? Causa, DateOnly? Vencimiento) valor) =>
        Gravedad(valor) is >= 0 and < (int)EstadoAptitudInbound.NoApto;

    /// <summary>
    /// ¿Escribir <paramref name="nuevo"/> sobre un día que tenía <paramref name="previo"/> le da una acreditación que no tenía?
    /// Apto o «En tolerancia» sobre nada, una retirada o un «No apto», o Apto sobre «En tolerancia». La regla «solo degradar»
    /// (#393) lo prohíbe en cualquier día anterior al de proceso.
    /// </summary>
    private static bool SubeAcreditacion((string? Estado, string? Causa, DateOnly? Vencimiento) previo,
        (string? Estado, string? Causa, DateOnly? Vencimiento) nuevo) =>
        Acredita(nuevo) && (!Acredita(previo) || Gravedad(nuevo) < Gravedad(previo));

    private static bool Empeora((string? Estado, string? Causa, DateOnly? Vencimiento) grabado,
        (string? Estado, string? Causa, DateOnly? Vencimiento) valorado) =>
        Gravedad(grabado) >= 0 && Gravedad(valorado) > Gravedad(grabado);

    private static int Gravedad((string? Estado, string? Causa, DateOnly? Vencimiento) valor) =>
        Enum.TryParse<EstadoAptitudInbound>(valor.Estado, out var estado) ? (int)estado : -1;

    private static List<ParticipacionContratoAcceso> ParticipacionesEn(ContratoAcceso contrato, DateOnly dia) =>
        contrato.Participaciones.Where(p => VigenciaCumplimientoInbound.ParticipacionEn(contrato, p, dia)).ToList();

    private static (RecalcularCumplimientoInbound? Veredicto, int Candidatos) RecuperarVeredictoV1(
        Guid contratoId, DateTime ocurridoEnUtc, IReadOnlyList<EvidenciaInbound> evidenciasDelContrato)
    {
        // El aviso antiguo no identifica la evidencia. Solo se recupera con certeza si hay un único veredicto local del mismo
        // día, anterior o simultáneo al registro del aviso, y ningún veredicto posterior del contrato pudo sobrescribir el
        // instante de otro de ese día (EvidenciaInbound solo guarda la última validación y el último rechazo). También cuentan
        // los sensibles para detectar ambigüedad.
        var ocurrencia = APrecisionDePostgres(ocurridoEnUtc);
        var fecha = DiaDeNegocio.De(ocurrencia);
        var inicio = DiaDeNegocio.InicioEnUtc(fecha);
        var veredictos = evidenciasDelContrato.SelectMany(e => new[]
            {
                (Evidencia: e, Instante: (DateTime?)e.ValidadaEnUtc, Aceptada: true),
                (Evidencia: e, Instante: e.RechazadaEnUtc, Aceptada: false)
            })
            .Where(v => v.Instante.HasValue).ToList();
        var candidatos = veredictos
            .Where(v => v.Instante >= inicio && APrecisionDePostgres(v.Instante!.Value) <= ocurrencia).ToList();
        var sobrescrito = veredictos.Any(v => APrecisionDePostgres(v.Instante!.Value) > ocurrencia);
        if (candidatos.Count != 1 || sobrescrito)
            return (null, candidatos.Count);

        var candidato = candidatos[0];
        return (new(contratoId, string.Empty, PorVeredicto: true, EvidenciaId: candidato.Evidencia.Id,
            InstanteVeredictoUtc: candidato.Instante, FechaEfectiva: fecha, Aceptada: candidato.Aceptada), 1);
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

    /// <summary>
    /// Valor al cierre del día del veredicto y cómo evoluciona hasta el fin de su vigencia. Sin <see cref="Resultado"/>, el
    /// día no se registra y los posteriores a <see cref="Fecha"/> solo se revisan para degradar lo grabado.
    /// </summary>
    private sealed record Reconstruido(DateOnly Fecha, ResultadoRequisito? Resultado, Func<DateOnly, Task<ResultadoRequisito?>> EnDiaAsync,
        Func<DateOnly, bool> VigenteEn);

    private static (string? Estado, string? Causa, DateOnly? Vencimiento) Valor(ResultadoRequisito? resultado) =>
        resultado is null ? default : (resultado.Estado.ToString(), resultado.Causa?.ToString(), resultado.Vencimiento);

    private static (string? Estado, string? Causa, DateOnly? Vencimiento) Valor(CambioCumplimientoInbound? cambio) =>
        (cambio?.Estado, cambio?.Causa, cambio?.Vencimiento);
}
