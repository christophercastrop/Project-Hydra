using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Inbound.EvidenciasInbound;

namespace CaeManager.Application.Inbound.Caducidades;

/// <summary>
/// Estado actual de un requisito aplicable, ya valorado. El identificador opaco es estable mientras dure el hecho
/// y cambia con cada renovación, entrada en estado, documento nuevo o nuevo veredicto. Las fechas son días de Madrid.
/// </summary>
public sealed record HechoParaAvisoInbound(
    Guid HechoId, EstadoParaAvisoInbound Estado, DateOnly Desde, bool RevelaSalud,
    DateOnly? Vencimiento = null, DateOnly? ToleranciaHasta = null, EstadoVeredictoInbound? Veredicto = null);

/// <summary>El resumen es único para el grupo y el día previsto, sin un hecho individual.</summary>
public readonly record struct ClaveAvisoInbound(Guid ReglaId, Guid? HechoId, DateOnly DiaPrevisto);

public sealed record AvisoProgramableInbound(ClaveAvisoInbound Clave, DateOnly? ToleranciaHasta);

/// <summary>
/// Una evaluación por grupo de destino del mismo Tenant TCE, con sus reglas aplicables y sus claves ya programadas.
/// Recupera solo la última ocurrencia debida. La clave conserva el día previsto aunque la pasada llegue tarde.
/// Sin una pasada anterior, el resumen empieza el primer día de la semana configurado que se observe.
/// </summary>
public static class MotorAvisosInbound
{
    public static IReadOnlyList<AvisoProgramableInbound> Evaluar(
        DateOnly hoy, IEnumerable<ReglaAvisoInbound> reglas, IEnumerable<HechoParaAvisoInbound> hechos,
        IReadOnlySet<ClaveAvisoInbound> yaProgramados, DateOnly? ultimaPasada = null)
    {
        var activas = reglas.Where(r => r.Activa).ToArray();
        var individuales = activas.Where(r => r.Pauta.Disparador != DisparadorAvisoInbound.ResumenPeriodico).ToArray();
        var horizonteResumen = OlasAvisoVencimientoInbound.Dias.Max();
        var hayResumen = false;
        var pendientes = new Dictionary<ClaveAvisoInbound, AvisoProgramableInbound>();
        foreach (var hecho in hechos)
        {
            if (hecho.RevelaSalud || hecho.Desde > hoy || !VigenteParaAvisos(hecho, hoy))
                continue;

            var dias = hecho.Vencimiento?.DayNumber - hoy.DayNumber;
            hayResumen |= hecho.Estado != EstadoParaAvisoInbound.Vigente || dias <= horizonteResumen;

            // Como en IN-42, de las olas de serie vencidas solo interesa la más próxima. Las propias son independientes.
            var ola = hecho.Estado == EstadoParaAvisoInbound.Vigente
                ? individuales.Where(r => r.DeSerie && Cubre(r.Pauta, dias)).Min(r => (int?)r.Pauta.DiasUmbral)
                : null;

            foreach (var regla in individuales)
            {
                var pauta = regla.Pauta;
                DateOnly? previsto = pauta.Disparador switch
                {
                    DisparadorAvisoInbound.Vencimiento when hecho.Estado == EstadoParaAvisoInbound.Vigente && dias is { } faltan
                        && Cubre(pauta, faltan) && (!regla.DeSerie || pauta.DiasUmbral == ola) =>
                        UltimaOcurrencia(hoy, pauta.DiasUmbral - faltan, pauta.RepetirCadaDias),
                    DisparadorAvisoInbound.EstadoDelRequerimiento when pauta.Estados.Contains(hecho.Estado) =>
                        UltimaOcurrencia(hoy, hoy.DayNumber - hecho.Desde.DayNumber, pauta.RepetirCadaDias),
                    DisparadorAvisoInbound.DocumentoNuevo when hecho.Estado == EstadoParaAvisoInbound.PendienteDeValidar =>
                        hecho.Desde,
                    _ => null,
                };
                if (previsto is not { } dia)
                    continue;

                var clave = new ClaveAvisoInbound(regla.Id, hecho.HechoId, dia);
                if (!yaProgramados.Contains(clave))
                    pendientes.TryAdd(clave, new AvisoProgramableInbound(clave,
                        hecho.Estado == EstadoParaAvisoInbound.EnTolerancia ? hecho.ToleranciaHasta : null));
            }
        }

        if (hayResumen)
        {
            foreach (var regla in activas)
            {
                if (regla.Pauta.DiaResumen is not { } dia || DiaDelResumen(hoy, dia, ultimaPasada) is not { } previsto)
                    continue;

                var clave = new ClaveAvisoInbound(regla.Id, null, previsto);
                if (!yaProgramados.Contains(clave))
                    pendientes.TryAdd(clave, new AvisoProgramableInbound(clave, null));
            }
        }
        return pendientes.Values.ToArray();
    }

    private static bool VigenteParaAvisos(HechoParaAvisoInbound hecho, DateOnly hoy) => hecho.Estado switch
    {
        EstadoParaAvisoInbound.Rechazado or EstadoParaAvisoInbound.Incompleto =>
            hecho.Veredicto == EstadoVeredictoInbound.Materializado,
        EstadoParaAvisoInbound.EnTolerancia => hecho.Vencimiento < hoy && hoy <= hecho.ToleranciaHasta,
        EstadoParaAvisoInbound.Vencido => hecho.Vencimiento < hoy,
        EstadoParaAvisoInbound.Vigente => hecho.Vencimiento >= hoy,
        EstadoParaAvisoInbound.PendienteDeSubir or EstadoParaAvisoInbound.PendienteDeValidar => true,
        _ => false,
    };

    private static bool Cubre(PautaAvisoInbound pauta, int? dias) =>
        pauta.Disparador == DisparadorAvisoInbound.Vencimiento
        && (pauta.DiasUmbral == 0 ? dias == 0 : dias > 0 && dias <= pauta.DiasUmbral);

    private static DateOnly UltimaOcurrencia(DateOnly hoy, int transcurridos, int intervalo) =>
        hoy.AddDays(-(intervalo == 0 ? transcurridos : transcurridos % intervalo));

    private static DateOnly? DiaDelResumen(DateOnly hoy, DayOfWeek dia, DateOnly? ultimaPasada)
    {
        var previsto = hoy.AddDays(-((7 + (int)hoy.DayOfWeek - (int)dia) % 7));
        return previsto == hoy || previsto > ultimaPasada ? previsto : null;
    }
}
