using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Eventos;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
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
        var contrato = await contratos.ContratosAcceso.AsNoTracking().Include(c => c.Participaciones)
            .SingleOrDefaultAsync(c => c.Id == evento.AgregadoId, cancellationToken);
        var diaDelVeredicto = veredicto?.FechaEfectiva;
        var cortes = ultimos;

        if (contrato is not null)
        {
            var delContrato = await evidencias.EvidenciasInbound.AsNoTracking()
                .Where(e => e.ContratoAccesoId == contrato.Id).ToListAsync(cancellationToken);
            if (veredicto is { Aceptada: not null, InstanteVeredictoUtc: { } instante, FechaEfectiva: { } fecha }
                && fecha <= hoy && fecha == DiaDeNegocio.De(instante) && contrato.VigenteEn(fecha)
                && delContrato.SingleOrDefault(e => e.Id == veredicto.EvidenciaId) is { SoloConclusionAptitud: false } origen)
            {
                var exigencias = await ExigenciasAsync(contrato, fecha);
                var delSujeto = delContrato.Where(e => e.TrabajadorOrigenId == origen.TrabajadorOrigenId).ToList();
                var exigidos = exigencias.De(contrato, EntidadDe(origen.TrabajadorOrigenId), origen.TrabajadorOrigenId)
                    .Where(r => r.Niveles.Any(n => n.Tipos.Contains(origen.TipoDocumentoId))).ToList();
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
                        .Where(v => v.EvidenciaId.HasValue && v.Aceptada.HasValue && v.InstanteVeredictoUtc.HasValue)
                        .GroupBy(v => v.EvidenciaId!.Value)
                        .ToDictionary(g => g.Key, g => g.OrderByDescending(v => v.InstanteVeredictoUtc).ToList());

                    bool AceptadaAntesDe(EvidenciaInbound e, DateTime hastaUtc)
                    {
                        var ultimoInstante = e.Estado == EstadoAcreditacion.Aceptada ? e.ValidadaEnUtc : e.RechazadaEnUtc;
                        if (ultimoInstante < hastaUtc)
                            return e.Estado == EstadoAcreditacion.Aceptada;
                        var previo = porEvidencia.GetValueOrDefault(e.Id)?.FirstOrDefault(v => v.InstanteVeredictoUtc < hastaUtc);
                        return previo?.Aceptada ?? (e.ValidadaEnUtc < hastaUtc && !(e.RechazadaEnUtc < hastaUtc));
                    }

                    var valorados = ValoradorRequisitoInbound.Evaluar(exigidos, delSujeto, fecha,
                        SujetoDe(origen.TrabajadorOrigenId), estaAceptada: e => AceptadaAntesDe(e, corteUtc));
                    var alInicioDelDia = ValoradorRequisitoInbound.Evaluar(exigidos, delSujeto, fecha,
                        SujetoDe(origen.TrabajadorOrigenId), estaAceptada: e => AceptadaAntesDe(e, inicioUtc));
                    var antesDelVeredicto = ValoradorRequisitoInbound.Evaluar(exigidos, delSujeto, fecha,
                        SujetoDe(origen.TrabajadorOrigenId), estaAceptada: e => AceptadaAntesDe(e, instante));
                    var participaciones = ParticipacionesEn(contrato, fecha);
                    for (var i = 0; i < exigidos.Count; i++)
                    {
                        var exigido = exigidos[i];
                        var tipo = exigido.TipoDocumentoId;
                        var valorado = valorados[i];
                        // Un día posterior se valora con los veredictos conocidos a su cierre: cada uno cuenta desde su propio
                        // día, también los que aún no tienen cambio en el historial, y el resto de la evolución es por tiempo.
                        Func<DateOnly, ResultadoRequisito> enDia = posterior => ValoradorRequisitoInbound.Evaluar([exigido], delSujeto, posterior,
                            SujetoDe(origen.TrabajadorOrigenId),
                            estaAceptada: e => AceptadaAntesDe(e, DiaDeNegocio.InicioEnUtc(posterior.AddDays(1))))[0].Resultado;
                        var valor = Valor(valorado.Resultado);
                        if (RevelaSalud(exigencias, tipo, valorado, delSujeto)
                            || (valor == Valor(alInicioDelDia[i].Resultado) && valor == Valor(antesDelVeredicto[i].Resultado)))
                            continue;

                        foreach (var participacion in participaciones)
                        {
                            var sujeto = origen.TrabajadorOrigenId ?? Guid.Empty;
                            var clave = (participacion.Id, sujeto, tipo);
                            if (!actuales.ContainsKey(clave))
                                actuales.Add(clave, NuevaFila(contrato, participacion, sujeto, tipo));
                            historicos.Add(clave, new Reconstruido(valorado.Resultado, enDia));
                        }
                    }

                    if (historicos.Count > 0 && fecha < hoy)
                    {
                        cortes = await UltimosCambiosAsync(fecha);
                        siguientes = await PrimerosCambiosDespuesDeAsync(fecha);
                    }
                }
            }

            if (contrato.Estado == EstadoContratoAcceso.Activo && contrato.VigenteEn(hoy))
                await ValorarActualAsync(contrato, delContrato);
        }

        var fechaDeRetirada = evento.Tipo == ContratoAccesoFinalizado.TipoEstable
            ? DiaDeNegocio.De(evento.OcurridoEnUtc) : hoy;
        foreach (var (clave, retirado) in actuales)
            Registrar(retirado, null, null, null, fechaDeRetirada, historicos.GetValueOrDefault(clave));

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

        Task<ExigenciasDelCentro> ExigenciasAsync(ContratoAcceso delContrato, DateOnly dia) =>
            ValoradorRequisitoInbound.ExigidosAsync(contratos, plantillas, tipos, delContrato.CentroId,
                [delContrato], dia, false, cancellationToken);

        async Task ValorarActualAsync(ContratoAcceso contratoActual, List<EvidenciaInbound> delContrato)
        {
            // shortcut: revalora el contrato del hecho, acotar por sujeto y equivalencias cuando el volumen lo requiera
            var participaciones = ParticipacionesEn(contratoActual, hoy);
            var exigencias = await ExigenciasAsync(contratoActual, hoy);
            // El suscriptor del Tenant TCE incorpora los «No apto» de otros contratos del Centro sin recortar por Asignación de Cartera.
            var noAptosDelCentro = await ValoradorRequisitoInbound.NoAptosDelCentroAsync(
                contratos, evidencias, contratoActual.CentroId, [contratoActual], delContrato, null, _ => Task.FromResult(true), cancellationToken);
            var porTrabajador = delContrato.ToLookup(e => e.TrabajadorOrigenId);
            Valorar(null, porTrabajador[null].ToList(), []);
            foreach (var trabajador in porTrabajador.Where(g => g.Key.HasValue))
            {
                var ajenas = noAptosDelCentro[trabajador.Key!.Value].Where(e => e.ContratoAccesoId != contratoActual.Id).ToList();
                Valorar(trabajador.Key, trabajador.Concat(ajenas).ToList(), ajenas);
            }

            void Valorar(Guid? trabajador, IReadOnlyList<EvidenciaInbound> delSujeto, IReadOnlyList<EvidenciaInbound> ajenas)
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
                    var sujeto = trabajador ?? Guid.Empty;
                    foreach (var participacion in participaciones)
                    {
                        var clave = (participacion.Id, sujeto, tipo);
                        if (!actuales.Remove(clave, out var actual))
                            actual = NuevaFila(contratoActual, participacion, sujeto, tipo);

                        var porTiempo = resultado.FechaValidacion <= resultado.FechaEfectoPorTiempo
                            ? resultado.FechaEfectoPorTiempo : null;
                        Registrar(actual, resultado.Estado.ToString(), resultado.Causa?.ToString(),
                            resultado.Vencimiento, hoy, historicos.GetValueOrDefault(clave), revelaSalud, porTiempo);
                    }
                }
            }
        }

        EstadoCumplimientoInbound NuevaFila(ContratoAcceso delContrato, ParticipacionContratoAcceso participacion, Guid sujeto, Guid tipo)
        {
            var actual = new EstadoCumplimientoInbound(delContrato.Id, participacion.Id, participacion.EmpresaContratistaId, sujeto, tipo);
            escritura.Agregar(actual);
            return actual;
        }

        void Registrar(EstadoCumplimientoInbound actual, string? estado, string? causa, DateOnly? vencimiento,
            DateOnly fecha, Reconstruido? reconstruido, bool revelaSalud = false, DateOnly? porTiempo = null)
        {
            ultimos.TryGetValue(actual.Id, out var ultimo);
            var observado = (estado, causa, vencimiento);
            var registrarVeredicto = false;
            if (!revelaSalud && !actual.SoloEstadoActual && reconstruido is not null && diaDelVeredicto is { } dia)
            {
                var valor = Valor(reconstruido.Resultado);
                var alCierre = cortes.GetValueOrDefault(actual.Id);
                // Una transición anterior puede llegar después y cambiar el valor que arrastra este día.
                if (alCierre?.FechaEfecto != dia || valor != Valor(alCierre))
                {
                    if (valor == observado && (ultimo is null || ultimo.FechaEfecto <= dia))
                    {
                        fecha = dia;
                        registrarVeredicto = true;
                    }
                    else if (actual.RegistrarCambioHistorico(valor.Estado, valor.Causa, valor.Vencimiento, dia) is { } historico)
                    {
                        escritura.Agregar(historico);
                        if (ultimo is null || ultimo.FechaEfecto <= dia)
                            ultimo = historico;

                        // El valor reconstruido también vence por tiempo antes del siguiente cambio ya grabado; sin esas
                        // transiciones, el valor del día del veredicto se arrastraría hasta ese cambio.
                        var hasta = siguientes.GetValueOrDefault(actual.Id)?.FechaEfecto.AddDays(-1) ?? hoy;
                        if (hasta > hoy)
                            hasta = hoy;
                        var anterior = valor;
                        for (var diaPosterior = dia.AddDays(1); diaPosterior <= hasta; diaPosterior = diaPosterior.AddDays(1))
                        {
                            var enDia = Valor(reconstruido.EnDia(diaPosterior));
                            if (enDia == anterior)
                                continue;
                            anterior = enDia;
                            if (actual.RegistrarCambioHistorico(enDia.Estado, enDia.Causa, enDia.Vencimiento, diaPosterior) is { } porTiempoHistorico)
                            {
                                escritura.Agregar(porTiempoHistorico);
                                if (ultimo is null || ultimo.FechaEfecto <= diaPosterior)
                                    ultimo = porTiempoHistorico;
                            }
                        }
                    }
                }
            }

            if (!registrarVeredicto && porTiempo is { } caducidad && (ultimo is null || ultimo.Vencimiento == vencimiento))
                fecha = caducidad;
            if (ultimo is not null && fecha < ultimo.FechaEfecto)
                fecha = ultimo.FechaEfecto;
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
        contrato.Participaciones.Where(p => p.TenantContratistaId is { } tec
            && contrato.ParticipacionVigenteDe(tec, dia)?.Id == p.Id).ToList();

    private static EntidadRequisito EntidadDe(Guid? trabajador) =>
        trabajador.HasValue ? EntidadRequisito.Trabajador : EntidadRequisito.Empresa;

    private static SujetoDelRequisitoInbound SujetoDe(Guid? trabajador) =>
        trabajador.HasValue ? SujetoDelRequisitoInbound.Trabajador : SujetoDelRequisitoInbound.EmpresaContratista;

    private static bool RevelaSalud(ExigenciasDelCentro exigencias, Guid tipo, RequisitoValorado valorado,
        IReadOnlyList<EvidenciaInbound> delSujeto) =>
        // Cuando «No aplica» elimina todos los niveles, se conserva la protección del tipo y de la evidencia.
        valorado.RevelaSalud || exigencias.Tipo(tipo)?.RevelaSalud != false
        || delSujeto.Any(e => e.TipoDocumentoId == tipo && e.SoloConclusionAptitud);

    /// <summary>Valor de un requisito al cierre del día del veredicto y cómo evoluciona después solo por tiempo.</summary>
    private sealed record Reconstruido(ResultadoRequisito Resultado, Func<DateOnly, ResultadoRequisito> EnDia);

    private static (string? Estado, string? Causa, DateOnly? Vencimiento) Valor(ResultadoRequisito resultado) =>
        (resultado.Estado.ToString(), resultado.Causa?.ToString(), resultado.Vencimiento);

    private static (string? Estado, string? Causa, DateOnly? Vencimiento) Valor(CambioCumplimientoInbound? cambio) =>
        (cambio?.Estado, cambio?.Causa, cambio?.Vencimiento);
}
