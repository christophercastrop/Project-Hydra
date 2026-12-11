using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;

namespace CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;

internal static class VigenciaCumplimientoInbound
{
    // shortcut: un vencimiento por tiempo de los días anteriores a la finalización no se reconstruye ni adelanta la
    // retirada, así que la fila puede seguir Apto desde el día siguiente al vencimiento hasta la finalización. No es un caso
    // de despacho tardío: con la configuración por omisión (C-1 Apagada) no se emite ningún DocumentoCaducado, y si no llega
    // otro aviso del contrato mientras sigue Activo, el primero en procesarse es el hecho de la finalización. main retiraba
    // aún más tarde (el día de proceso). Mejorarlo reconstruyendo los vencimientos anteriores al día del hecho, que prueba
    // que el contrato contaba hasta entonces, o al menos acotando la retirada con el vencimiento + 1 de la última fila Apto.
    /// <summary>
    /// ¿Cuenta el contrato en <paramref name="dia"/> para el cumplimiento? Con el mismo predicado que la aptitud
    /// (<c>ValoradorRequisitoInbound.ContratosQueCuentanAsync</c>): Activo y vigente ese día. Un contrato que ya no está
    /// Activo no cuenta en ningún día: el modelo no guarda desde cuándo dejó de estarlo, así que no se reconstruyen sus días
    /// anteriores para acreditarlos. Un veredicto procesado después reconcilia lo grabado en ellos solo para degradar
    /// (<see cref="SuscriptorCumplimientoInbound"/>): lo grabado dice cuándo contaba, y la ventana del contrato
    /// (<see cref="VentanaDelContratoIncluye"/>) acota los días que se valoran.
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
    /// Desde qué día deja de contar una participación que hoy no cuenta; sin otro dato, <paramref name="hoy"/>, el día en
    /// que se observa. Un Finalizado venía de Activo y deja de contar el día del hecho de su finalización
    /// (<paramref name="diaDeFinalizacion"/>, solo al procesar ese hecho), no al día siguiente de su cierre real: hasta
    /// finalizarlo la aptitud lo contaba. Un Suspendido con cierre real (finalizado desde Suspendido) no contaba desde su
    /// suspensión, y como tarde desde el día siguiente al cierre real. Desde ese día la fila no cuenta: el suscriptor retira
    /// también lo grabado después sin conocer la retirada.
    /// </summary>
    public static DateOnly FechaDeRetirada(ContratoAcceso contrato, ParticipacionContratoAcceso participacion, DateOnly hoy,
        DateOnly? diaDeFinalizacion = null)
    {
        var fecha = participacion.FechaRetirada is { } retirada && retirada <= hoy ? retirada : hoy;
        if (contrato.Estado != EstadoContratoAcceso.Activo && diaDeFinalizacion is { } finalizado && finalizado < fecha)
            fecha = finalizado;
        // shortcut: el modelo no guarda cuándo se suspendió un contrato, así que la retirada de un Suspendido se acota con
        // su cierre real y no con la suspensión; mejorarlo cuando Suspender tenga comando y hecho fechados (B-18; hoy solo
        // lo llama InboundDemoSeeder).
        if (contrato.Estado == EstadoContratoAcceso.Suspendido && contrato.FechaCierreReal is { } cierre && cierre.AddDays(1) < fecha)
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
