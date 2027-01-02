using System.Text.Json;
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
        or RecalcularCumplimientoInbound.TipoVigencia or DocumentoCaducado.TipoEstable or DocumentoPorVencer.TipoEstable or ContratoAccesoFinalizado.TipoEstable;

    public async Task<DateTime> ProcesarAsync(EventoBandejaSalidaLeido evento, CancellationToken cancellationToken)
    {
        if (evento.VersionEsquema != 1)
            throw new InvalidOperationException("Versión de evento de cumplimiento Inbound desconocida.");

        await escritura.SerializarRecalculoAsync(evento.AgregadoId);
        var contrato = await contratos.ContratosAcceso.AsNoTracking().Include(c => c.Participaciones)
            .SingleOrDefaultAsync(c => c.Id == evento.AgregadoId, cancellationToken);
        var vigencias = lectura.VigenciasCumplimientoInbound.AsNoTracking()
            .Where(v => v.ContratoAccesoId == evento.AgregadoId).OrderByDescending(v => v.Revision);
        var ultima = await vigencias.FirstOrDefaultAsync(cancellationToken);
        var soloVigencia = evento.Tipo == RecalcularCumplimientoInbound.TipoVigencia && !RecalculaPorVinculo(evento.Payload);
        var estados = lectura.EstadosCumplimientoInbound.Where(e => e.ContratoAccesoId == evento.AgregadoId);

        // Se leen todas las entradas antes del instante que compartimos con la marca de despacho.
        Func<DateOnly, ExigenciasDelCentro>? exigenciasEn = null;
        ILookup<Guid, IEvidenciaValorable>? conclusionesDelCentro = null;
        List<EvidenciaValorable> delContrato = [];
        if (!soloVigencia && contrato is { Estado: EstadoContratoAcceso.Activo })
        {
            delContrato = await EvidenciaValorable.LeerAsync(evidencias.EvidenciasInbound.AsNoTracking()
                .Where(e => e.ContratoAccesoId == contrato.Id), evidencias.PendientesDeIdentidad, cancellationToken);
            exigenciasEn = await ValoradorRequisitoInbound.PrepararExigenciasAsync(
                contratos, plantillas, tipos, contrato.CentroId, [contrato], null, false, cancellationToken,
                sujetos: delContrato.Where(e => e.TrabajadorOrigenId.HasValue).Select(e => (contrato.Id, e.TrabajadorOrigenId!.Value)));
            conclusionesDelCentro = await ValoradorRequisitoInbound.ConclusionesDelCentroAsync(
                contratos, evidencias, contrato.CentroId, [contrato], delContrato, null, _ => Task.FromResult(true), cancellationToken);
        }

        var procesadoEnUtc = reloj.GetUtcNow().UtcDateTime;
        var hoy = DiaDeNegocio.De(procesadoEnUtc);
        if (contrato is not null)
        {
            var anterior = ultima?.FechaEfecto == hoy && ultima.FechaFin != contrato.FechaFin
                ? await vigencias.FirstOrDefaultAsync(v => v.FechaEfecto < hoy, cancellationToken) : null;
            if (VigenciaCumplimientoInbound.Observar(contrato, hoy, ultima, anterior) is { } nueva)
            {
                escritura.Agregar(nueva);
                if (ultima is not null && nueva.InicioCobertura > ultima.InicioCobertura)
                {
                    // La ranura anterior puede haber valorado la nueva cobertura antes de despachar la renovación.
                    // Conservamos esa revisión para que un cierre posterior registre su baja. La salud no tiene historial que lo pruebe:
                    // se vacía hasta el siguiente recálculo, sin acreditar nada entre tanto.
                    var cambios = lectura.CambiosCumplimientoInbound.Where(c => c.FechaEfecto >= nueva.InicioCobertura);
                    var anteriores = from e in estados.AsTracking()
                                     join c in cambios on new { EstadoCumplimientoId = e.Id, e.Revision }
                                         equals new { c.EstadoCumplimientoId, c.Revision } into revisiones
                                     from c in revisiones.DefaultIfEmpty()
                                     where e.Estado != null && c == null
                                     select e;
                    foreach (var estado in await anteriores.ToListAsync(cancellationToken))
                        estado.InterrumpirCobertura();
                }
            }
        }
        if (soloVigencia)
            return procesadoEnUtc;

        var actuales = await estados.AsTracking()
            .ToDictionaryAsync(e => (e.ParticipacionId, e.TrabajadorOrigenId, e.TipoDocumentoId), cancellationToken);
        // shortcut: revalora el contrato del hecho, acotar por sujeto y equivalencias cuando el volumen lo requiera
        if (contrato is not null && contrato.VigenteEn(hoy) && exigenciasEn is not null && conclusionesDelCentro is not null)
        {
            var exigencias = exigenciasEn(hoy);
            var participaciones = contrato.Participaciones.Where(p => p.TenantContratistaId is { } tec
                && contrato.ParticipacionVigenteDe(tec, hoy)?.Id == p.Id).ToList();
            // Una evidencia solo acredita a su Tenant TEC, también en la primera Participación sin corte.
            var porTenantTec = delContrato.ToLookup(e => e.TenantOrigenId);
            foreach (var participacion in participaciones)
            {
                var origen = participacion.TenantContratistaId!.Value;
                var porTrabajador = porTenantTec[origen].ToLookup(e => e.TrabajadorOrigenId);
                Valorar(participacion, null, porTrabajador[null].ToList(), [], []);
                foreach (var trabajador in porTrabajador.Where(g => g.Key.HasValue))
                {
                    // El «No apto» del Centro puede bloquear a un Trabajador ya identificado,
                    // pero por sí solo no lo incorpora a la Participación de otra Empresa.
                    var conclusiones = conclusionesDelCentro[trabajador.Key!.Value].ToList();
                    var ajenas = conclusiones.Where(ValoradorRequisitoInbound.EsNoApto)
                        .Where(e => e.ContratoAccesoId != contrato.Id || e.TenantOrigenId != origen).ToList();
                    Valorar(participacion, trabajador.Key, trabajador.Concat(ajenas).ToList(), ajenas, conclusiones);
                }
            }

            void Valorar(ParticipacionContratoAcceso participacion, Guid? trabajador,
                IReadOnlyList<IEvidenciaValorable> delSujeto, IReadOnlyList<IEvidenciaValorable> ajenas,
                IReadOnlyList<IEvidenciaValorable> conclusiones)
            {
                var exigidos = exigencias.De(contrato, trabajador.HasValue ? EntidadRequisito.Trabajador : EntidadRequisito.Empresa, trabajador);
                var valorados = ValoradorRequisitoInbound.Evaluar(exigidos, delSujeto, hoy,
                    trabajador.HasValue ? SujetoDelRequisitoInbound.Trabajador : SujetoDelRequisitoInbound.EmpresaContratista,
                    ajenas.Select(e => e.Id).ToHashSet(), participacion, conclusiones: conclusiones);
                for (var i = 0; i < exigidos.Count; i++)
                {
                    var exigido = exigidos[i];
                    var tipo = exigido.TipoDocumentoId;
                    var valorado = valorados[i];
                    // Cuando «No aplica» elimina todos los niveles, se conserva la protección del tipo y de la evidencia.
                    var revelaSalud = valorado.RevelaSalud || exigencias.Tipo(tipo)?.RevelaSalud != false
                        || delSujeto.Any(e => e.TipoDocumentoId == tipo && e.SoloConclusionAptitud);
                    var resultado = valorado.Resultado;
                    var sujeto = trabajador ?? Guid.Empty;
                    var clave = (participacion.Id, sujeto, tipo);
                    if (!actuales.Remove(clave, out var actual))
                    {
                        actual = new EstadoCumplimientoInbound(contrato.Id, participacion.Id, participacion.EmpresaContratistaId, sujeto, tipo);
                        escritura.Agregar(actual);
                    }

                    if (actual.Aplicar(resultado.Estado.ToString(), resultado.Causa?.ToString(),
                            resultado.Vencimiento, hoy, revelaSalud) is { } cambio)
                        escritura.Agregar(cambio);
                }
            }
        }

        foreach (var retirado in actuales.Values)
        {
            if (retirado.Aplicar(null, null, null, hoy) is { } baja)
                escritura.Agregar(baja);
        }

        return procesadoEnUtc;
    }

    private static bool RecalculaPorVinculo(string payload)
    {
        using var datos = JsonDocument.Parse(payload);
        return datos.RootElement.TryGetProperty("RecalcularPorVinculo", out var recalcular) && recalcular.GetBoolean();
    }
}
