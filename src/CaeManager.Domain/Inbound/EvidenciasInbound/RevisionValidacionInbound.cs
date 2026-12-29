namespace CaeManager.Domain.Inbound.EvidenciasInbound;

/// <summary>Solo se marcan incumplimientos. Valores independientes del idioma y del orden de pantalla.</summary>
[Flags]
public enum FallosValidacionInbound
{
    Ninguno = 0,
    Identidad = 1,
    TipoDocumento = 2,
    Emision = 4,
    Vencimiento = 8,
    FirmaOSello = 16,
    Integridad = 32,
    Legibilidad = 64,
    CriterioDelRequisito = 128
}

/// <summary>La confirmación solo corresponde a una aceptación con discrepancia de identidad.</summary>
public readonly record struct RevisionValidacionInbound(FallosValidacionInbound Fallos, bool IdentidadConfirmada)
{
    public bool DifiereIdentidad => (Fallos & FallosValidacionInbound.Identidad) != 0;

    public bool Admite(bool acepta) =>
        (int)Fallos is >= 0 and <= 255 && IdentidadConfirmada == (acepta && DifiereIdentidad);
}
