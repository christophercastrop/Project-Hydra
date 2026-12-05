using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;

namespace CaeManager.Application.Inbound.Caducidades;

/// <summary>Qué hecho de caducidad le corresponde a un requisito en un día (<see cref="ReglaCaducidadInbound.Clasificar"/>).</summary>
public enum TipoCaducidadInbound
{
    PorVencer = 1,
    Caducado = 2,
}

/// <param name="Ola">Solo con <see cref="TipoCaducidadInbound.PorVencer"/>.</param>
/// <param name="EnTolerancia">Solo con <see cref="TipoCaducidadInbound.Caducado"/>: vencido, pero el gate todavía lo deja pasar.</param>
public readonly record struct CaducidadInbound(TipoCaducidadInbound Tipo, OlaAvisoVencimientoInbound? Ola, bool EnTolerancia);

/// <summary>
/// La regla de fechas de las caducidades (IN-42), sobre el valor que ya calculó el valorador del requisito
/// (<see cref="ValoradorRequisitoInbound"/>, el mismo de «Aptos hoy», el informe de cumplimiento y el selector de reclamación):
/// aquí no se decide qué está vigente, solo qué hecho toca emitir hoy.
///
/// <list type="bullet">
/// <item><b>Por vencer.</b> Al día (<see cref="EstadoAptitudInbound.Apto"/>) y con el vencimiento a 30 días o menos (los plazos de
/// <see cref="OlaAvisoVencimientoInbound"/>, los del selector de reclamación): toca la ola más pequeña que cubre los días que
/// faltan (a 29 la de 30, a 6 la de 7). No exige el día exacto: si el servicio estuvo parado ese día, o el documento se validó
/// después de la pasada, el aviso sale igual en cuanto se ve, y la clave por ola hace que salga una sola vez. A más de 30 días no
/// toca nada; el día del vencimiento el documento aún es vigente y no tiene ola.</item>
/// <item><b>Caducado.</b> El vencimiento ya pasó: dentro de la tolerancia (<see cref="EstadoAptitudInbound.EnTolerancia"/>,
/// marcado) o fuera de ella (<see cref="CausaNoAptitudInbound.Vencido"/>). El día del vencimiento todavía vale; caduca al día
/// siguiente, como el valorador. Con tolerancia son dos hechos: al caducar, en tolerancia, y al acabar la tolerancia, fuera de
/// ella; sin tolerancia, solo el segundo.</item>
/// <item><b>Nada.</b> Un requisito con «No aplica» vigente (DECISION_LOG Q11: el «No aplica» vale desde que se marca y un requisito
/// marcado no caduca), sin fecha de vencimiento (sin documento validado, sin fecha, «No apto» transcrito o sin vencimiento por
/// regla) o cuyo estado lo fija el «No apto» de otro contrato.</item>
/// </list>
/// </summary>
public static class ReglaCaducidadInbound
{
    public static CaducidadInbound? Clasificar(
        EstadoAptitudInbound estado, CausaNoAptitudInbound? causa, DateOnly? vencimiento, bool noAplica, bool loFijaOtroContrato,
        DateOnly hoy)
    {
        if (noAplica || loFijaOtroContrato || vencimiento is not { } vence)
            return null;

        var dias = vence.DayNumber - hoy.DayNumber;
        return estado switch
        {
            EstadoAptitudInbound.Apto when OlasAvisoVencimientoInbound.LaMasPequenaQueCubre(dias) is { } ola =>
                new CaducidadInbound(TipoCaducidadInbound.PorVencer, ola, EnTolerancia: false),
            EstadoAptitudInbound.EnTolerancia when dias < 0 =>
                new CaducidadInbound(TipoCaducidadInbound.Caducado, null, EnTolerancia: true),
            EstadoAptitudInbound.NoApto when causa == CausaNoAptitudInbound.Vencido && dias < 0 =>
                new CaducidadInbound(TipoCaducidadInbound.Caducado, null, EnTolerancia: false),
            _ => null,
        };
    }
}

/// <summary>
/// Claves de idempotencia de los hechos de caducidad: deterministas, sin texto libre y con menos de los 200 caracteres que admite
/// la columna. Un por vencer lleva su ola; un caducado, su fase (en tolerancia o fuera de ella): son dos hechos distintos del
/// mismo documento.
/// </summary>
public static class ClavesDeCaducidadInbound
{
    public static string De(
        Guid contratoAccesoId, Guid? trabajadorOrigenId, Guid tipoDocumentoId, DateOnly vencimiento, CaducidadInbound caducidad)
    {
        var fase = caducidad.Tipo == TipoCaducidadInbound.PorVencer
            ? $"ola{(int)caducidad.Ola!.Value}"
            : caducidad.EnTolerancia ? "tolerancia" : "fuera";
        return $"{contratoAccesoId:N}:{(trabajadorOrigenId is { } t ? t.ToString("N") : "E")}:{tipoDocumentoId:N}:{vencimiento:yyyyMMdd}:{fase}";
    }
}
