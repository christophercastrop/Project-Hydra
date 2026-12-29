using CaeManager.Domain.Inbound.EvidenciasInbound;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

internal static class CorreccionesDePrueba
{
    /// <summary>Ningún comando enlaza todavía una corrección: la columna se fija como la leería EF.</summary>
    public static void QueCorrigeA(this EvidenciaInbound evidencia, Guid corregidaId) =>
        typeof(EvidenciaInbound).GetProperty(nameof(EvidenciaInbound.CorrigeEvidenciaId))!.SetValue(evidencia, corregidaId);
}
