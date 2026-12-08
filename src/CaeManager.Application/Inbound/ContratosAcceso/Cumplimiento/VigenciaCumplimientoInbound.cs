using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;

namespace CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;

internal static class VigenciaCumplimientoInbound
{
    public static bool ContratoEn(ContratoAcceso contrato, DateOnly dia) =>
        contrato.Estado is EstadoContratoAcceso.Activo or EstadoContratoAcceso.Finalizado
        && VentanaDelContratoIncluye(contrato, dia);

    public static bool VentanaDelContratoIncluye(ContratoAcceso contrato, DateOnly dia) =>
        !contrato.EstaEliminado
        && contrato.FechaInicio <= dia
        && (FinContratadoEn(contrato, dia) is not { } fin || dia <= fin)
        && (contrato.FechaCierreReal is not { } cierre || dia <= cierre);

    public static bool ParticipacionEn(ContratoAcceso contrato, ParticipacionContratoAcceso participacion, DateOnly dia) =>
        participacion.TenantContratistaId is { } tec && contrato.ParticipacionVigenteDe(tec, dia)?.Id == participacion.Id;

    public static DateOnly FechaDeRetirada(ContratoAcceso contrato, ParticipacionContratoAcceso participacion, DateOnly hoy)
    {
        var fecha = participacion.FechaRetirada is { } retirada && retirada <= hoy ? retirada : hoy;
        if (contrato.FechaCierreReal is { } cierre && cierre < fecha)
            fecha = cierre.AddDays(1);
        if (FinContratadoEn(contrato, hoy) is { } fin && fin < hoy)
        {
            var primerDiaFuera = fin.AddDays(1);
            foreach (var cambiosDelDia in contrato.HistorialVigencia.Where(c => DiaDeNegocio.De(c.RegistradoEnUtc) <= hoy)
                         .GroupBy(c => DiaDeNegocio.De(c.RegistradoEnUtc)).OrderByDescending(g => g.Key))
            {
                var diaDelCambio = cambiosDelDia.Key;
                if (diaDelCambio <= primerDiaFuera)
                    break;

                primerDiaFuera = diaDelCambio;
                var finAnterior = cambiosDelDia.MinBy(c => c.RegistradoEnUtc)!.FechaFinAnterior;
                if (finAnterior is null || finAnterior >= diaDelCambio.AddDays(-1))
                    break;
                primerDiaFuera = finAnterior.Value.AddDays(1);
            }
            if (primerDiaFuera < fecha)
                fecha = primerDiaFuera;
        }
        return fecha;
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
