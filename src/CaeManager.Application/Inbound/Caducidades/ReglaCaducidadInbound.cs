using System.Security.Cryptography;
using System.Text;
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
/// <item><b>Por vencer.</b> Al día (<see cref="EstadoAptitudInbound.Apto"/>) y con el vencimiento exactamente dentro de 30, 15 o
/// 7 días: los plazos de <see cref="OlaAvisoVencimientoInbound"/>, los del selector de reclamación (a 29 o a 16 no se avisa; el día
/// del vencimiento el documento aún es vigente y no tiene ola).</item>
/// <item><b>Caducado.</b> El vencimiento ya pasó: fuera de tolerancia
/// (<see cref="CausaNoAptitudInbound.Vencido"/>) o dentro de ella (<see cref="EstadoAptitudInbound.EnTolerancia"/>, marcado). El
/// día del vencimiento todavía vale; caduca al día siguiente, como el valorador.</item>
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
            EstadoAptitudInbound.Apto when OlasAvisoVencimientoInbound.De(dias) is { } ola =>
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
/// Claves de idempotencia de los hechos de caducidad: determinista, sin texto libre y con menos de los 200 caracteres que admite
/// la columna. Cuando el tipo revela salud la fecha de vencimiento no puede quedar a la vista en la fila, así que se guarda la
/// huella SHA-256 de la clave en claro: sigue siendo determinista y única, y no delata la fecha.
/// </summary>
public static class ClavesDeCaducidadInbound
{
    public static string De(
        Guid contratoAccesoId, Guid? trabajadorOrigenId, Guid tipoDocumentoId, DateOnly vencimiento, OlaAvisoVencimientoInbound? ola,
        bool revelaSalud)
    {
        var enClaro =
            $"{contratoAccesoId:N}:{(trabajadorOrigenId is { } t ? t.ToString("N") : "E")}:{tipoDocumentoId:N}:{vencimiento:yyyyMMdd}" +
            (ola is { } o ? $":{(int)o}" : string.Empty);
        return revelaSalud ? "S:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(enClaro))) : enClaro;
    }
}
