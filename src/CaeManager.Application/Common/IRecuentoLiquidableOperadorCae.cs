namespace CaeManager.Application.Common;

/// <summary>
/// Puerto del Núcleo por el que Facturación recuenta las unidades que cobra un Operador CAE externo cuya Asignación de
/// Operación no cubrió el mes entero, sin depender de Outbound (D-F2). Lo implementa la medición del Cuadro de dirección, con las
/// mismas definiciones que la pantalla. Mide el Tenant beneficiario del ámbito y no autoriza: el Operador y sus tramos los decide quien llama.
/// </summary>
public interface IRecuentoLiquidableOperadorCae
{
    /// <summary>Lo contado dentro de <paramref name="tramos"/> (desde incluido, hasta excluido). Null, si esa unidad no se mide.</summary>
    Task<(int AltasCentros, int? ObrasNuevas, int? VisitasTrabajadorExtranjero)> ContarEnTramosAsync(
        IReadOnlyList<(DateTime DesdeUtc, DateTime HastaUtc)> tramos, DateTime corteUtc, CancellationToken cancellationToken);
}
