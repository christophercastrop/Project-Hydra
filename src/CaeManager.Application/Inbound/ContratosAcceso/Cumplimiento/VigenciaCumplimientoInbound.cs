using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;

namespace CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;

internal static class VigenciaCumplimientoInbound
{
    /// <summary>
    /// ¿Cuenta el contrato en <paramref name="dia"/> para el cumplimiento? Con el mismo predicado que la aptitud
    /// (<c>ValoradorRequisitoInbound.ContratosQueCuentanAsync</c>): Activo y vigente ese día. Un Finalizado no cuenta
    /// en ningún día: el modelo no guarda desde cuándo está finalizado, así que tampoco se reconstruyen sus días
    /// anteriores a la finalización (falla cerrado; ver <see cref="FechaDeRetirada"/>).
    /// </summary>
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
    /// Desde qué día deja de contar una participación que hoy no cuenta. Un contrato que ya no está Activo deja de contar
    /// el día del hecho de su finalización (<paramref name="diaDeFinalizacion"/>, solo al procesar ese hecho), no al día
    /// siguiente de su cierre real: hasta finalizarlo seguía Activo y la aptitud lo contaba. Sin ese hecho se usa
    /// <paramref name="hoy"/>, el día en que se observa.
    /// </summary>
    public static DateOnly FechaDeRetirada(ContratoAcceso contrato, ParticipacionContratoAcceso participacion, DateOnly hoy,
        DateOnly? diaDeFinalizacion = null)
    {
        var fecha = participacion.FechaRetirada is { } retirada && retirada <= hoy ? retirada : hoy;
        if (contrato.Estado != EstadoContratoAcceso.Activo && diaDeFinalizacion is { } finalizado && finalizado < fecha)
            fecha = finalizado;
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
