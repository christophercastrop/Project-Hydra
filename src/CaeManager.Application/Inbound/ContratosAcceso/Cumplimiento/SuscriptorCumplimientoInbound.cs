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
        if (evento.VersionEsquema != 1)
            throw new InvalidOperationException("Versión de evento de cumplimiento Inbound desconocida.");

        await escritura.SerializarRecalculoAsync(evento.AgregadoId);
        // El despacho puede llegar fuera de orden: se valora lo observado hoy y se conserva el orden del historial por requisito.
        var hoy = DiaDeNegocio.Hoy(reloj);
        DateOnly? diaDelVeredicto = evento.Tipo == RecalcularCumplimientoInbound.TipoPorVeredicto
            ? DiaDeNegocio.De(evento.OcurridoEnUtc) : null;
        var estados = lectura.EstadosCumplimientoInbound.Where(e => e.ContratoAccesoId == evento.AgregadoId);
        var actuales = await estados.AsTracking()
            .ToDictionaryAsync(e => (e.ParticipacionId, e.TrabajadorOrigenId, e.TipoDocumentoId), cancellationToken);
        var ultimasFechas = await lectura.CambiosCumplimientoInbound.AsNoTracking()
            .Where(c => estados.Any(e => e.Id == c.EstadoCumplimientoId && !e.SoloEstadoActual))
            .GroupBy(c => c.EstadoCumplimientoId)
            .Select(g => new { Id = g.Key, Fecha = g.Max(c => c.FechaEfecto) })
            .ToDictionaryAsync(c => c.Id, c => c.Fecha, cancellationToken);
        var contrato = await contratos.ContratosAcceso.AsNoTracking().Include(c => c.Participaciones)
            .Where(c => c.Id == evento.AgregadoId && c.Estado == EstadoContratoAcceso.Activo)
            .Where(ContratoAcceso.EstaVigenteEn(hoy)).SingleOrDefaultAsync(cancellationToken);

        // shortcut: revalora el contrato del hecho, acotar por sujeto y equivalencias cuando el volumen lo requiera
        if (contrato is not null)
        {
            var participaciones = contrato.Participaciones.Where(p => p.TenantContratistaId is { } tec
                && contrato.ParticipacionVigenteDe(tec, hoy)?.Id == p.Id).ToList();
            var exigencias = await ValoradorRequisitoInbound.ExigidosAsync(
                contratos, plantillas, tipos, contrato.CentroId, [contrato], hoy, false, cancellationToken);
            var delContrato = await evidencias.EvidenciasInbound.AsNoTracking()
                .Where(e => e.ContratoAccesoId == contrato.Id).ToListAsync(cancellationToken);
            // El suscriptor del Tenant TCE incorpora los «No apto» de otros contratos del Centro sin recortar por Asignación de Cartera.
            var noAptosDelCentro = await ValoradorRequisitoInbound.NoAptosDelCentroAsync(
                contratos, evidencias, contrato.CentroId, [contrato], delContrato, null, _ => Task.FromResult(true), cancellationToken);
            var porTrabajador = delContrato.ToLookup(e => e.TrabajadorOrigenId);
            Valorar(null, porTrabajador[null].ToList(), []);
            foreach (var trabajador in porTrabajador.Where(g => g.Key.HasValue))
            {
                var ajenas = noAptosDelCentro[trabajador.Key!.Value].Where(e => e.ContratoAccesoId != contrato.Id).ToList();
                Valorar(trabajador.Key, trabajador.Concat(ajenas).ToList(), ajenas);
            }

            void Valorar(Guid? trabajador, IReadOnlyList<EvidenciaInbound> delSujeto, IReadOnlyList<EvidenciaInbound> ajenas)
            {
                var exigidos = exigencias.De(contrato, trabajador.HasValue ? EntidadRequisito.Trabajador : EntidadRequisito.Empresa, trabajador);
                var valorados = ValoradorRequisitoInbound.Evaluar(exigidos, delSujeto, hoy,
                    trabajador.HasValue ? SujetoDelRequisitoInbound.Trabajador : SujetoDelRequisitoInbound.EmpresaContratista,
                    ajenas.Select(e => e.Id).ToHashSet());
                for (var i = 0; i < exigidos.Count; i++)
                {
                    var exigido = exigidos[i];
                    var tipo = exigido.TipoDocumentoId;
                    var valorado = valorados[i];
                    // Cuando «No aplica» elimina todos los niveles, se conserva la protección del tipo y de la evidencia.
                    var revelaSalud = valorado.RevelaSalud || exigencias.Tipo(tipo)?.RevelaSalud != false
                        || delSujeto.Any(e => e.TipoDocumentoId == tipo && e.SoloConclusionAptitud);
                    var resultado = valorado.Resultado;
                    var fecha = diaDelVeredicto ?? resultado.FechaEfectoPorTiempo ?? hoy;
                    if (resultado.FechaEfectoPorTiempo is { } porTiempo && porTiempo > fecha)
                        fecha = porTiempo;
                    var sujeto = trabajador ?? Guid.Empty;
                    foreach (var participacion in participaciones)
                    {
                        var clave = (participacion.Id, sujeto, tipo);
                        if (!actuales.Remove(clave, out var actual))
                        {
                            actual = new EstadoCumplimientoInbound(contrato.Id, participacion.Id, participacion.EmpresaContratistaId, sujeto, tipo);
                            escritura.Agregar(actual);
                        }

                        Registrar(actual, resultado.Estado.ToString(), resultado.Causa?.ToString(),
                            resultado.Vencimiento, fecha, revelaSalud);
                    }
                }
            }
        }

        var fechaDeRetirada = evento.Tipo == ContratoAccesoFinalizado.TipoEstable
            ? DiaDeNegocio.De(evento.OcurridoEnUtc) : diaDelVeredicto ?? hoy;
        foreach (var retirado in actuales.Values)
            Registrar(retirado, null, null, null, fechaDeRetirada);

        void Registrar(EstadoCumplimientoInbound actual, string? estado, string? causa, DateOnly? vencimiento,
            DateOnly fecha, bool revelaSalud = false)
        {
            if (ultimasFechas.TryGetValue(actual.Id, out var ultima) && fecha < ultima)
                fecha = ultima;
            if (actual.Aplicar(estado, causa, vencimiento, fecha, revelaSalud) is { } cambio)
                escritura.Agregar(cambio);
        }
    }
}
