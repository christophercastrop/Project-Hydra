using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;

namespace CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;

internal static class VigenciaCumplimientoInbound
{
    /// <summary>Para una observación cuenta el contrato activo y vigente el día de proceso.</summary>
    public static bool ContratoEn(ContratoAcceso contrato, DateOnly dia) =>
        contrato.Estado == EstadoContratoAcceso.Activo && VentanaDelContratoIncluye(contrato, dia);

    public static bool VentanaDelContratoIncluye(ContratoAcceso contrato, DateOnly dia) =>
        !contrato.EstaEliminado
        && contrato.FechaInicio <= dia
        && (FinContratadoEn(contrato, dia) is not { } fin || dia <= fin)
        && (contrato.FechaCierreReal is not { } cierre || dia <= cierre);

    public static bool ParticipacionEn(ContratoAcceso contrato, ParticipacionContratoAcceso participacion, DateOnly dia) =>
        participacion.TenantContratistaId is { } tec && contrato.ParticipacionVigenteDe(tec, dia)?.Id == participacion.Id;

    /// <summary>
    /// El alta y el fin pactado conocido ese día acotan la consulta a fecha. Una retirada o un cierre
    /// se reflejan mediante la baja del historial en el día en que se procesan. Aplicar aquí la fecha
    /// de retirada actual ocultaría observaciones de días ya cerrados.
    /// </summary>
    public static bool ContabaSegunSeConocia(ContratoAcceso contrato, ParticipacionContratoAcceso participacion, DateOnly dia) =>
        !contrato.EstaEliminado
        && contrato.FechaInicio <= dia
        && (FinContratadoEn(contrato, dia) is not { } fin || dia <= fin)
        && participacion.TenantContratistaId is not null
        && !participacion.EstaEliminado
        && participacion.FechaAlta <= dia
        && participacion.Estado is EstadoParticipacionContrato.Activa or EstadoParticipacionContrato.Retirada;

    // El registro de una ampliación puede preceder a su confirmación. Pasado el fin anterior,
    // solo una observación del nuevo tramo acredita el cumplimiento, incluso si no hubo baja.
    public static DateOnly? InicioDelTramoAmpliado(ContratoAcceso contrato, DateOnly dia)
    {
        DateOnly? inicio = null;
        foreach (var cambio in contrato.HistorialVigencia)
        {
            if (cambio.FechaFinAnterior is not { } fin || fin >= dia || cambio.FechaFinNueva <= fin)
                continue;

            var registro = DiaDeNegocio.De(cambio.RegistradoEnUtc);
            if (registro > dia)
                continue;

            var desde = registro > fin ? registro : fin.AddDays(1);
            if (inicio is null || inicio < desde)
                inicio = desde;
        }
        return inicio;
    }

    // El primer cambio posterior al cierre del día conserva el fin que se conocía entonces.
    private static DateOnly? FinContratadoEn(ContratoAcceso contrato, DateOnly dia)
    {
        var cambioPosterior = contrato.HistorialVigencia
            .Where(c => DiaDeNegocio.De(c.RegistradoEnUtc) > dia)
            .MinBy(c => c.RegistradoEnUtc);
        return cambioPosterior is null ? contrato.FechaFin : cambioPosterior.FechaFinAnterior;
    }
}
