namespace CaeManager.Application.Common;

public sealed record NombresParaPlantilla(string? RepresentanteLegal, string? ResponsablePrl)
{
    public override string ToString() => nameof(NombresParaPlantilla);
}

/// <summary>Solo resuelve nombres unívocos de la Empresa propia del Tenant activo para rellenar una plantilla.</summary>
public interface INombresDeEmpresaPropia
{
    Task<NombresParaPlantilla> ObtenerAsync(Guid empresaId, bool representanteLegal, bool responsablePrl, CancellationToken ct);
}
