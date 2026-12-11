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
    /// (<see cref="SuscriptorCumplimientoInbound"/>): lo grabado dice cuándo contaba, y
    /// <see cref="ContabaSegunSeConocia"/> acota los días que se valoran.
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
    /// ¿Contaba la fila de <paramref name="participacion"/> en <paramref name="dia"/> tal como se conocía ese día? Es lo que
    /// la consulta a fecha muestra y lo que la reconciliación del historial valora (#393, opción A1 de la revisión): una
    /// retirada de participación o un cierre real registrados después con una fecha anterior no borran lo que se grabó antes
    /// de conocerlos, como ya pasaba con el fin pactado (<see cref="FinContratadoEn"/>). La retirada cuenta desde
    /// <see cref="DiaEnQueSeConoceLaRetirada"/>; el cierre real no se mira, porque el contrato no guarda cuándo se finalizó:
    /// el suscriptor graba la retirada el día del hecho de la finalización (o el día en que la observa), y lo grabado dice
    /// hasta cuándo contaba. El fin pactado y el alta, que se conocen de antemano, sí acotan.
    /// </summary>
    public static bool ContabaSegunSeConocia(ContratoAcceso contrato, ParticipacionContratoAcceso participacion, DateOnly dia) =>
        !contrato.EstaEliminado
        && contrato.FechaInicio <= dia
        && (FinContratadoEn(contrato, dia) is not { } fin || dia <= fin)
        && participacion.TenantContratistaId is not null
        && !participacion.EstaEliminado
        && participacion.FechaAlta <= dia
        && (participacion.Estado == EstadoParticipacionContrato.Activa
            || participacion.Estado == EstadoParticipacionContrato.Retirada
                && (dia < participacion.FechaRetirada || dia < DiaEnQueSeConoceLaRetirada(participacion)));

    /// <summary>
    /// El día de negocio en que se registró la retirada de <paramref name="participacion"/>. Sin marca de registro (datos
    /// anteriores a ella), el día de la propia retirada.
    /// </summary>
    public static DateOnly? DiaEnQueSeConoceLaRetirada(ParticipacionContratoAcceso participacion) =>
        participacion.RetiradaEnUtc is { } registrada ? DiaDeNegocio.De(registrada) : participacion.FechaRetirada;

    /// <summary>
    /// Desde qué día deja de contar una participación que hoy no cuenta; sin otro dato, <paramref name="hoy"/>, el día en
    /// que se observa. Una retirada vale desde su fecha, pero nunca antes del día en que se registró (A1, #393): lo grabado
    /// antes de conocerla se conserva. Un Finalizado venía de Activo y deja de contar el día del hecho de su finalización
    /// (<paramref name="diaDeFinalizacion"/>, solo al procesar ese hecho), no al día siguiente de su cierre real: hasta
    /// finalizarlo la aptitud lo contaba. El fin pactado se mira como se conocía cada día. Desde ese día la fila no cuenta:
    /// el suscriptor retira también lo grabado después sin conocer la retirada.
    /// </summary>
    public static DateOnly FechaDeRetirada(ContratoAcceso contrato, ParticipacionContratoAcceso participacion, DateOnly hoy,
        DateOnly? diaDeFinalizacion = null)
    {
        var fecha = hoy;
        if (participacion.FechaRetirada is { } retirada && retirada <= hoy)
        {
            var conocida = DiaEnQueSeConoceLaRetirada(participacion) is { } registro && registro > retirada ? registro : retirada;
            fecha = conocida < hoy ? conocida : hoy;
        }
        if (contrato.Estado != EstadoContratoAcceso.Activo && diaDeFinalizacion is { } finalizado && finalizado < fecha)
            fecha = finalizado;
        // shortcut: el modelo no guarda cuándo se suspendió ni cuándo se finalizó un contrato, así que la retirada de un
        // Suspendido (o de un Finalizado cuyo hecho no es el aviso en curso) se fecha el día en que se observa, como en main;
        // no se adelanta al día siguiente del cierre real, que puede ser anterior a lo grabado mientras el contrato contaba
        // (A1, #393). Mejorarlo cuando Suspender tenga comando y hecho fechados (B-18; hoy solo lo llama InboundDemoSeeder).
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
