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

namespace CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;

/// <summary>Reconcilia el estado documental de cada participación con la valoración de su contrato en el Tenant TCE.</summary>
public sealed class SuscriptorCumplimientoInbound(
    IEstadoCumplimientoInboundContext escritura, IEstadoCumplimientoInboundQueryContext lectura,
    IContratosAccesoQueryContext contratos, IEvidenciasInboundQueryContext evidencias,
    IPlantillasRequisitosQueryContext plantillas, ITiposDocumentoQueryContext tipos, TimeProvider reloj)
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
        var siguientes = new Dictionary<Guid, CambioCumplimientoInbound>();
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
            if (avisoV1SinDetalle)
                veredicto = RecuperarVeredictoV1(contrato.Id, evento.OcurridoEnUtc, delContrato);

            if (veredicto is { Aceptada: { } aceptada, InstanteVeredictoUtc: { } instante, FechaEfectiva: { } fecha }
                && veredicto.ContratoAccesoId == contrato.Id && fecha <= hoy && fecha == DiaDeNegocio.De(instante)
                && (VigenciaCumplimientoInbound.ContratoEn(contrato, fecha)
                    || VigenciaCumplimientoInbound.RechazoQueRetira(contrato, aceptada, fecha))
                && delContrato.SingleOrDefault(e => e.Id == veredicto.EvidenciaId) is { SoloConclusionAptitud: false } origen)
            {
                var soloRetirar = !VigenciaCumplimientoInbound.ContratoEn(contrato, fecha);
                var exigencias = await ExigenciasAsync(contrato, fecha);
                var delSujeto = delContrato.Where(e => e.TrabajadorOrigenId == origen.TrabajadorOrigenId).ToList();
                var exigidos = RecalcularCumplimientoInbound.AdmiteDetalleDelVeredicto(exigencias.Tipo(origen.TipoDocumentoId)?.Sensibilidad)
                    ? exigencias.De(contrato, EntidadDe(origen.TrabajadorOrigenId), origen.TrabajadorOrigenId)
                        .Where(r => r.Niveles.Any(n => n.Tipos.Contains(origen.TipoDocumentoId))).ToList()
                    : [];
                if (exigidos.Count > 0)
                {
                    // La bandeja conserva los veredictos previos aunque la evidencia se haya vuelto a validar o rechazar.
                    var inicioUtc = DiaDeNegocio.InicioEnUtc(fecha);
                    var corteUtc = DiaDeNegocio.InicioEnUtc(fecha.AddDays(1));
                    var avisos = delSujeto.Any(e => e.RechazadaEnUtc.HasValue && e.ValidadaEnUtc >= inicioUtc)
                        ? await escritura.LeerVeredictosAsync(contrato.Id, cancellationToken) : [];
                    var porEvidencia = avisos
                        .Select(RecalcularCumplimientoInbound.Leer)
                        .OfType<RecalcularCumplimientoInbound>()
                        .Append(veredicto)
                        .Where(v => v.ContratoAccesoId == contrato.Id && v.EvidenciaId.HasValue
                            && v.Aceptada.HasValue && v.InstanteVeredictoUtc.HasValue)
                        .GroupBy(v => v.EvidenciaId!.Value)
                        .ToDictionary(g => g.Key, g => g.OrderByDescending(v => v.InstanteVeredictoUtc).ToList());

                    bool AceptadaAntesDe(EvidenciaInbound e, DateTime hastaUtc)
                    {
                        var aceptadaHoy = EvidenciasInboundProyeccion.EstaAceptada(e);
                        var validada = APrecisionDePostgres(e.ValidadaEnUtc);
                        var rechazada = e.RechazadaEnUtc is { } rechazo ? APrecisionDePostgres(rechazo) : (DateTime?)null;
                        if ((aceptadaHoy ? validada : rechazada) < hastaUtc)
                            return aceptadaHoy;
                        // Entre los dos últimos veredictos basta la evidencia. Para un corte anterior hacen falta los avisos.
                        if (aceptadaHoy && rechazada < hastaUtc)
                            return false;
                        if (!aceptadaHoy && validada < hastaUtc)
                            return true;
                        return porEvidencia.GetValueOrDefault(e.Id)?.FirstOrDefault(v =>
                            APrecisionDePostgres(v.InstanteVeredictoUtc!.Value) < hastaUtc)?.Aceptada == true;
                    }

                    var valorados = ValoradorRequisitoInbound.Evaluar(exigidos, delSujeto, fecha,
                        SujetoDe(origen.TrabajadorOrigenId), estaAceptada: e => AceptadaAntesDe(e, corteUtc));
                    var alInicioDelDia = ValoradorRequisitoInbound.Evaluar(exigidos, delSujeto, fecha,
                        SujetoDe(origen.TrabajadorOrigenId), estaAceptada: e => AceptadaAntesDe(e, inicioUtc));
                    var antesDelVeredicto = ValoradorRequisitoInbound.Evaluar(exigidos, delSujeto, fecha,
                        SujetoDe(origen.TrabajadorOrigenId), estaAceptada: e => AceptadaAntesDe(e, APrecisionDePostgres(instante)));
                    var participaciones = ParticipacionesEn(contrato, fecha);
                    if (fecha < hoy)
                    {
                        cortes = await UltimosCambiosAsync(fecha);
                        siguientes = await PrimerosCambiosDespuesDeAsync(fecha);
                    }
                    for (var i = 0; i < exigidos.Count; i++)
                    {
                        var exigido = exigidos[i];
                        var tipo = exigido.TipoDocumentoId;
                        var valorado = valorados[i];
                        async Task<ResultadoRequisito?> EnDiaAsync(DateOnly posterior)
                        {
                            var inicioDelPeriodo = await InicioDelPeriodoDeExigenciasAsync(contrato, fecha, posterior);
                            var deEseDia = await ExigenciasAsync(contrato, inicioDelPeriodo);
                            var exigidoEseDia = deEseDia.De(contrato, EntidadDe(origen.TrabajadorOrigenId), origen.TrabajadorOrigenId)
                                .SingleOrDefault(r => r.TipoDocumentoId == tipo);
                            if (exigidoEseDia is null)
                                return null;

                            // Cada veredicto cuenta desde su propio día, aunque su aviso aún no se haya procesado.
                            var hastaUtc = DiaDeNegocio.InicioEnUtc(posterior.AddDays(1));
                            var resultado = ValoradorRequisitoInbound.Evaluar([exigidoEseDia], delSujeto, posterior,
                                SujetoDe(origen.TrabajadorOrigenId), estaAceptada: e => AceptadaAntesDe(e, hastaUtc))[0];
                            return RevelaSalud(deEseDia, tipo, resultado, delSujeto) ? null : resultado.Resultado;
                        }
                        var valor = Valor(valorado.Resultado);
                        if (RevelaSalud(exigencias, tipo, valorado, delSujeto))
                            continue;

                        foreach (var participacion in participaciones)
                        {
                            var sujeto = origen.TrabajadorOrigenId ?? Guid.Empty;
                            var clave = (participacion.Id, sujeto, tipo);
                            var cambioDelDia = actuales.TryGetValue(clave, out var fila) ? cortes.GetValueOrDefault(fila.Id) : null;
                            if (valor == Valor(alInicioDelDia[i].Resultado) && valor == Valor(antesDelVeredicto[i].Resultado)
                                && !(cambioDelDia?.FechaEfecto == fecha && valor != Valor(cambioDelDia)))
                                continue;

                            if (soloRetirar)
                            {
                                // Sin saber si el contrato contaba ese día no se reconstruye: si el historial de ese día no
                                // coincide con el veredicto, la fila se retira desde el día del rechazo.
                                if (fila is not null && valor != Valor(cambioDelDia))
                                    retiradasPorRechazo[clave] = fecha;
                                continue;
                            }

                            if (fila is null)
                                actuales.Add(clave, NuevaFila(contrato, participacion, sujeto, tipo));
                            historicos.Add(clave, new Reconstruido(fecha, valorado.Resultado, EnDiaAsync,
                                dia => VigenciaCumplimientoInbound.ContratoEn(contrato, dia)
                                    && VigenciaCumplimientoInbound.ParticipacionEn(contrato, participacion, dia)));
                        }
                    }
                }
            }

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
                await RegistrarAsync(retirado, null, null, null, grupo.Key, historicos.GetValueOrDefault(clave),
                    alRetirar: alRetirar.GetValueOrDefault(retirado.Id));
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

        async Task<Dictionary<Guid, CambioCumplimientoInbound>> PrimerosCambiosDespuesDeAsync(DateOnly dia)
        {
            var cambios = await lectura.CambiosCumplimientoInbound.AsNoTracking()
                .Where(c => c.FechaEfecto > dia && estados.Any(e => e.Id == c.EstadoCumplimientoId && !e.SoloEstadoActual))
                .GroupBy(c => c.EstadoCumplimientoId)
                .Select(g => g.OrderBy(c => c.FechaEfecto).ThenBy(c => c.Revision).First())
                .ToListAsync(cancellationToken);
            return cambios.ToDictionary(c => c.EstadoCumplimientoId);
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
                fechasDeCambioDeExigencias = [];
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
                var valor = Valor(reconstruido.Resultado);
                var alCierre = cortes.GetValueOrDefault(actual.Id);
                // Una transición anterior puede llegar después y cambiar el valor que arrastra este día.
                if (alCierre?.FechaEfecto != dia || valor != Valor(alCierre))
                {
                    if (valor == observado && dia == fecha)
                    {
                        registrarVeredicto = true;
                    }
                    else if (actual.RegistrarCambioHistorico(valor.Estado, valor.Causa, valor.Vencimiento, dia) is { } historico)
                    {
                        escritura.Agregar(historico);
                        if (ultimo is null || ultimo.FechaEfecto <= dia)
                            ultimo = historico;

                        // Reconcilia los días hasta el siguiente cambio grabado o hasta la primera retirada.
                        var hasta = siguientes.GetValueOrDefault(actual.Id)?.FechaEfecto.AddDays(-1) ?? hoy;
                        if (hasta > hoy)
                            hasta = hoy;
                        var anterior = valor;
                        for (var diaPosterior = dia.AddDays(1); diaPosterior <= hasta; diaPosterior = diaPosterior.AddDays(1))
                        {
                            var vigente = reconstruido.VigenteEn(diaPosterior);
                            var enDia = vigente ? Valor(await reconstruido.EnDiaAsync(diaPosterior)) : default;
                            if (enDia != anterior
                                && actual.RegistrarCambioHistorico(enDia.Estado, enDia.Causa, enDia.Vencimiento, diaPosterior) is { } cambioDelDia)
                            {
                                escritura.Agregar(cambioDelDia);
                                if (ultimo is null || ultimo.FechaEfecto <= diaPosterior)
                                    ultimo = cambioDelDia;
                            }
                            if (!vigente)
                                break;
                            anterior = enDia;
                        }
                    }
                }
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
            var cambioDeHistorial = registrarVeredicto || observado != Valor(ultimo);
            var revision = actual.Revision;
            var cambio = actual.Aplicar(estado, causa, vencimiento, fecha, revelaSalud, cambioDeHistorial);
            if (revision == actual.Revision && cambioDeHistorial && !revelaSalud)
                cambio = actual.RegistrarCambioHistorico(estado, causa, vencimiento, fecha);
            if (cambio is not null)
                escritura.Agregar(cambio);
        }
    }

    private static List<ParticipacionContratoAcceso> ParticipacionesEn(ContratoAcceso contrato, DateOnly dia) =>
        contrato.Participaciones.Where(p => VigenciaCumplimientoInbound.ParticipacionEn(contrato, p, dia)).ToList();

    private static RecalcularCumplimientoInbound? RecuperarVeredictoV1(
        Guid contratoId, DateTime ocurridoEnUtc, IReadOnlyList<EvidenciaInbound> evidenciasDelContrato)
    {
        // El aviso antiguo no identifica la evidencia. Solo se puede recuperar si hay un único veredicto local
        // del mismo día, anterior o simultáneo al registro del aviso. También cuentan los sensibles para detectar ambigüedad.
        var ocurrencia = APrecisionDePostgres(ocurridoEnUtc);
        var fecha = DiaDeNegocio.De(ocurrencia);
        var inicio = DiaDeNegocio.InicioEnUtc(fecha);
        var candidatos = evidenciasDelContrato.SelectMany(e => new[]
            {
                (Evidencia: e, Instante: (DateTime?)e.ValidadaEnUtc, Aceptada: true),
                (Evidencia: e, Instante: e.RechazadaEnUtc, Aceptada: false)
            })
            .Where(v => v.Instante is { } instante && instante >= inicio && APrecisionDePostgres(instante) <= ocurrencia)
            .Take(2).ToList();
        if (candidatos.Count != 1)
            return null;

        var candidato = candidatos[0];
        return new(contratoId, string.Empty, PorVeredicto: true, EvidenciaId: candidato.Evidencia.Id,
            InstanteVeredictoUtc: candidato.Instante, FechaEfectiva: fecha, Aceptada: candidato.Aceptada);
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

    /// <summary>Valor al cierre del día del veredicto y cómo evoluciona hasta el fin de su vigencia.</summary>
    private sealed record Reconstruido(DateOnly Fecha, ResultadoRequisito Resultado, Func<DateOnly, Task<ResultadoRequisito?>> EnDiaAsync,
        Func<DateOnly, bool> VigenteEn);

    private static (string? Estado, string? Causa, DateOnly? Vencimiento) Valor(ResultadoRequisito? resultado) =>
        resultado is null ? default : (resultado.Estado.ToString(), resultado.Causa?.ToString(), resultado.Vencimiento);

    private static (string? Estado, string? Causa, DateOnly? Vencimiento) Valor(CambioCumplimientoInbound? cambio) =>
        (cambio?.Estado, cambio?.Causa, cambio?.Vencimiento);
}
