namespace CaeManager.Domain.Inbound.ContratosAcceso;

/// <summary>Fechas inclusivas pactadas para esta Empresa contratista. Una renovación del general no las amplía.</summary>
public sealed record PeriodoEnGeneral(DateOnly Inicio, DateOnly Fin)
{
    public bool CabeEn(DateOnly desde, DateOnly? hasta) =>
        Inicio >= desde && Inicio <= Fin && (hasta is null || Fin <= hasta);
}
