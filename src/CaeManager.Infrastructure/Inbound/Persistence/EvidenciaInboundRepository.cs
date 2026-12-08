using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.BandejaSalida;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// Sin <c>Eliminar</c> físico: el rol de runtime no tiene DELETE sobre <c>EvidenciasInbound</c>, y la retención de la
/// copia (DI-11) no está decidida, así que ningún camino de la aplicación la borra.
/// </summary>
public class EvidenciaInboundRepository(CaeManagerDbContext dbContext, TimeProvider? reloj = null) : IEvidenciaInboundRepository
{
    public Task<EvidenciaInbound?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.EvidenciasInbound.FirstOrDefaultAsync(e => e.Id == id, cancellationToken);

    public Task AgregarAsync(EvidenciaInbound evidencia, CancellationToken cancellationToken)
    {
        dbContext.EvidenciasInbound.Add(evidencia);
        return RegistrarCambioDeVeredictoAsync(evidencia, cancellationToken);
    }

    public async Task RegistrarCambioDeVeredictoAsync(EvidenciaInbound evidencia, CancellationToken cancellationToken)
    {
        var bandeja = new BandejaSalidaEventos(dbContext, reloj ?? TimeProvider.System);
        var aceptada = evidencia.Estado == EstadoAcreditacion.Aceptada;
        var instante = aceptada ? evidencia.ValidadaEnUtc : evidencia.RechazadaEnUtc!.Value;
        var fecha = DiaDeNegocio.De(instante);
        Registrar(evidencia.ContratoAccesoId);

        // shortcut: los veredictos de Trabajador invalidan el Centro con la misma señal técnica, acotar por sujeto cuando el volumen lo requiera
        if (evidencia.TrabajadorOrigenId is not null)
        {
            var contratos = dbContext.ContratosAcceso.AsNoTracking();
            var centro = contratos.Where(c => c.Id == evidencia.ContratoAccesoId).Select(c => c.CentroId);
            var otrosContratos = await contratos.Where(c => c.Id != evidencia.ContratoAccesoId && centro.Contains(c.CentroId))
                .Select(c => c.Id).ToListAsync(cancellationToken);
            foreach (var contratoId in otrosContratos)
                Registrar(contratoId);
        }

        void Registrar(Guid contratoId) =>
            bandeja.Registrar(evidencia.SoloConclusionAptitud
                // Un veredicto de salud no tiene historial: el aviso no lleva más que la referencia al contrato.
                ? new RecalcularCumplimientoInbound(contratoId, $"veredicto:{Guid.NewGuid():N}", PorVeredicto: true)
                : new RecalcularCumplimientoInbound(contratoId, $"veredicto:{Guid.NewGuid():N}", PorVeredicto: true,
                    EvidenciaId: evidencia.Id, InstanteVeredictoUtc: instante, FechaEfectiva: fecha, Aceptada: aceptada));
    }
}
