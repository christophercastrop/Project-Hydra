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

/// <summary>
/// Cada aviso v1 o v2 provoca una observación del contrato en el Tenant TCE. El historial de un día cerrado
/// es inmutable (DECISION_LOG de 2026-12-12, #393). Solo se registran transiciones del día de proceso,
/// incluidas caducidades, rechazos y bajas. El aviso no determina el estado ni la fecha de la transición.
/// </summary>
public sealed class SuscriptorCumplimientoInbound(
    IEstadoCumplimientoInboundContext escritura, IEstadoCumplimientoInboundQueryContext lectura,
    IContratosAccesoQueryContext contratos, IEvidenciasInboundQueryContext evidencias,
    IPlantillasRequisitosQueryContext plantillas, ITiposDocumentoQueryContext tipos, TimeProvider reloj)
    : ISuscriptorEventoBandejaSalida
{
    public string Nombre => "Inbound.EstadoCumplimiento";

    public bool Atiende(string tipo) => tipo is RecalcularCumplimientoInbound.TipoEstable or RecalcularCumplimientoInbound.TipoPorVeredicto
        or DocumentoCaducado.TipoEstable or DocumentoPorVencer.TipoEstable or ContratoAccesoFinalizado.TipoEstable;

    public async Task<DateTime> ProcesarAsync(EventoBandejaSalidaLeido evento, CancellationToken cancellationToken)
    {
        var porVeredicto = evento.Tipo == RecalcularCumplimientoInbound.TipoPorVeredicto;
        if (evento.VersionEsquema != 1 && !(porVeredicto && evento.VersionEsquema == 2))
            throw new InvalidOperationException("Versión de evento de cumplimiento Inbound desconocida.");

        await escritura.SerializarRecalculoAsync(evento.AgregadoId);
        var estados = lectura.EstadosCumplimientoInbound.Where(e => e.ContratoAccesoId == evento.AgregadoId);
        var actuales = await estados.AsTracking()
            .ToDictionaryAsync(e => (e.ParticipacionId, e.TrabajadorOrigenId, e.TipoDocumentoId), cancellationToken);
        var contrato = await contratos.ContratosAcceso.AsNoTracking().Include(c => c.Participaciones).Include(c => c.HistorialVigencia)
            .SingleOrDefaultAsync(c => c.Id == evento.AgregadoId, cancellationToken);
        List<EvidenciaInbound> evidenciasDelContrato = contrato is null ? [] : await evidencias.EvidenciasInbound.AsNoTracking()
            .Where(e => e.ContratoAccesoId == contrato.Id).ToListAsync(cancellationToken);

        // Cargamos también las exigencias y los «No apto» de otros contratos antes de fijar el instante.
        // La vigencia de las Actividades se resuelve en memoria una vez conocido el día de negocio.
        Func<DateOnly, ExigenciasDelCentro>? exigenciasEn = null;
        ILookup<Guid, EvidenciaInbound>? noAptosDelCentro = null;
        if (contrato is { Estado: EstadoContratoAcceso.Activo })
        {
            exigenciasEn = await ValoradorRequisitoInbound.PrepararExigenciasAsync(
                contratos, plantillas, tipos, contrato.CentroId, [contrato], null, false, cancellationToken);
            noAptosDelCentro = await ValoradorRequisitoInbound.NoAptosDelCentroAsync(
                contratos, evidencias, contrato.CentroId, [contrato], evidenciasDelContrato, null, _ => Task.FromResult(true), cancellationToken);
        }

        // El cerrojo protege hasta la confirmación tanto la observación como la marca que guarda el despachador.
        var procesadoEnUtc = reloj.GetUtcNow().UtcDateTime;
        var hoy = DiaDeNegocio.De(procesadoEnUtc);
        if (contrato is not null && exigenciasEn is not null && noAptosDelCentro is not null
            && VigenciaCumplimientoInbound.ContratoEn(contrato, hoy))
        {
            // Una nueva vigencia puede empezar con el mismo valor. Solo se vuelve a fechar la primera
            // observación si la revisión actual aún pertenece al tramo anterior.
            HashSet<Guid> delTramoAnterior = [];
            if (VigenciaCumplimientoInbound.InicioDelTramoAmpliado(contrato, hoy) is { } inicio)
                delTramoAnterior = await (from estado in estados
                                          join cambio in lectura.CambiosCumplimientoInbound on estado.Id equals cambio.EstadoCumplimientoId
                                          where !estado.SoloEstadoActual && cambio.Revision == estado.Revision && cambio.FechaEfecto < inicio
                                          select estado.Id).ToHashSetAsync(cancellationToken);
            ValorarActual(contrato, exigenciasEn(hoy), noAptosDelCentro, delTramoAnterior);
        }

        foreach (var retirada in actuales.Values)
        {
            if (retirada.Aplicar(null, null, null, hoy) is { } baja)
                escritura.Agregar(baja);
        }

        return procesadoEnUtc;

        void ValorarActual(ContratoAcceso contratoActual, ExigenciasDelCentro exigencias, ILookup<Guid, EvidenciaInbound> noAptos,
            HashSet<Guid> delTramoAnterior)
        {
            // shortcut: revalora el contrato del hecho, acotar por sujeto y equivalencias cuando el volumen lo requiera
            var participaciones = ParticipacionesEn(contratoActual, hoy);
            var porTrabajador = evidenciasDelContrato.ToLookup(e => e.TrabajadorOrigenId);
            Valorar(null, porTrabajador[null].ToList(), []);
            foreach (var trabajador in porTrabajador.Where(g => g.Key.HasValue))
            {
                var ajenas = noAptos[trabajador.Key!.Value].Where(e => e.ContratoAccesoId != contratoActual.Id).ToList();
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
                    // Límite aceptado (#393): una equivalencia de salud en N2/N3 impone SoloEstadoActual aunque oculte
                    // un «No apto» histórico. La protección de los datos de salud prevalece sobre el historial.
                    var revelaSalud = RevelaSalud(exigencias, tipo, valorado, delSujeto);
                    var resultado = valorado.Resultado;
                    var sujeto = trabajador ?? Guid.Empty;
                    foreach (var participacion in participaciones)
                    {
                        var clave = (participacion.Id, sujeto, tipo);
                        if (!actuales.Remove(clave, out var actual))
                        {
                            actual = new EstadoCumplimientoInbound(contratoActual.Id, participacion.Id,
                                participacion.EmpresaContratistaId, sujeto, tipo);
                            escritura.Agregar(actual);
                        }

                        if (actual.Aplicar(resultado.Estado.ToString(), resultado.Causa?.ToString(),
                                resultado.Vencimiento, hoy, revelaSalud, iniciaNuevaVigencia: delTramoAnterior.Contains(actual.Id)) is { } cambio)
                            escritura.Agregar(cambio);
                    }
                }
            }
        }
    }

    private static List<ParticipacionContratoAcceso> ParticipacionesEn(ContratoAcceso contrato, DateOnly dia) =>
        contrato.Participaciones.Where(p => VigenciaCumplimientoInbound.ParticipacionEn(contrato, p, dia)).ToList();

    private static EntidadRequisito EntidadDe(Guid? trabajador) =>
        trabajador.HasValue ? EntidadRequisito.Trabajador : EntidadRequisito.Empresa;

    private static SujetoDelRequisitoInbound SujetoDe(Guid? trabajador) =>
        trabajador.HasValue ? SujetoDelRequisitoInbound.Trabajador : SujetoDelRequisitoInbound.EmpresaContratista;

    private static bool RevelaSalud(ExigenciasDelCentro exigencias, Guid tipo, RequisitoValorado valorado,
        IReadOnlyList<EvidenciaInbound> delSujeto) =>
        // Cuando «No aplica» elimina todos los niveles, se conserva la protección del tipo y de la evidencia.
        valorado.RevelaSalud || !RecalcularCumplimientoInbound.AdmiteDetalleDelVeredicto(exigencias.Tipo(tipo)?.Sensibilidad)
        || delSujeto.Any(e => e.TipoDocumentoId == tipo && e.SoloConclusionAptitud);
}
