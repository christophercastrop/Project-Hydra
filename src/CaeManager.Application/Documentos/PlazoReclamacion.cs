using CaeManager.Domain.Documentos;

namespace CaeManager.Application.Documentos;

/// <summary>Plazo común a las fichas por Centro de Trabajo, la vista previa y el envío de reclamaciones.</summary>
internal static class PlazoReclamacion
{
    internal const int Meses = 3;

    internal static DateOnly Limite(DateOnly hoy) => hoy.AddMonths(Meses);

    internal static bool EsReclamable(DateOnly? fechaVencimiento, DateOnly hoy) =>
        fechaVencimiento is { } fecha && fecha <= Limite(hoy);

    /// <summary>En las fichas solo se destaca el vencimiento que el Centro adelanta dentro del plazo.</summary>
    internal static DateOnly? AdelantoEnCentro(
        EstadoVigenciaDocumento estado, DateOnly? propia, DateOnly emision, bool renuncia, bool archivado,
        CondicionesDeAccesoDelCentro condiciones, DateOnly hoy)
    {
        if (renuncia || archivado || condiciones.PeriodicidadEspecialMeses is null)
            return null;

        var fecha = ReglaBloqueoDeAcceso.VencimientoEfectivo(
            new DocumentoParaAcceso(VigenciaDocumento.Rehidratar(estado, propia), emision), condiciones.PeriodicidadEspecialMeses);
        return fecha != propia && EsReclamable(fecha, hoy) ? fecha : null;
    }
}
