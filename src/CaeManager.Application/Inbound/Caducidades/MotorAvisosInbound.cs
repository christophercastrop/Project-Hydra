using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Inbound.EvidenciasInbound;

namespace CaeManager.Application.Inbound.Caducidades;

/// <summary>
/// Estado actual de un requisito aplicable, ya valorado. Las fechas son días de Madrid.
/// HechoId debe ser determinista y estable mientras dure el hecho y cambiar con cada renovación,
/// documento nuevo o nuevo veredicto. Los estados de un mismo vencimiento conservan la clave.
/// </summary>
public sealed record HechoParaAvisoInbound(
    Guid HechoId, EstadoParaAvisoInbound Estado, DateOnly Desde, bool RevelaSalud,
    DateOnly? Vencimiento = null, DateOnly? ToleranciaHasta = null, EstadoVeredictoInbound? Veredicto = null,
    Guid? CentroId = null)
{
    // Solo para revalidar resúmenes. Desde sigue siendo la entrada en el estado actual.
    internal DateOnly? DiaValidacion { get; init; }
}

/// <summary>
/// La unicidad persistida incluirá el Tenant propietario (TCE) además de esta clave.
/// HechoId es determinista y cambia con cada renovación. En el resumen es nulo para todo el grupo.
/// </summary>
public readonly record struct ClaveAvisoInbound(Guid GrupoDestinoId, Guid ReglaId, Guid? HechoId, DateOnly DiaPrevisto);

public sealed record AvisoProgramableInbound(ClaveAvisoInbound Clave, DateOnly? ToleranciaHasta);

/// <summary>
/// Una evaluación por grupo de Gestores CAE del propio Tenant TCE, nunca de un Operador CAE externo.
/// Cada Centro seleccionado cuenta desde el día de creación de su vínculo, incluso al recuperar avisos atrasados.
/// Recupera solo la última ocurrencia debida. La clave conserva el día previsto aunque la pasada llegue tarde.
/// El umbral cero se recupera una sola vez si la regla ya estaba activa el día del vencimiento
/// y la última pasada fue anterior a ese día o no hubo pasada anterior.
/// Sin una pasada anterior, el resumen empieza el primer día de la semana configurado que se observe.
/// </summary>
public static class MotorAvisosInbound
{
    public static IReadOnlyList<AvisoProgramableInbound> Evaluar(
        DateOnly hoy, Guid grupoDestinoId, IEnumerable<ReglaAvisoInbound> reglas, IEnumerable<HechoParaAvisoInbound> hechos,
        IReadOnlySet<ClaveAvisoInbound> yaProgramados, DateOnly? ultimaPasada = null)
    {
        var activas = reglas.Where(r => r.Activa && r.ActivaDesde <= hoy).ToArray();
        var individuales = activas.Where(r => r.Pauta.Disparador != DisparadorAvisoInbound.ResumenPeriodico).ToArray();
        var horizonteResumen = OlasAvisoVencimientoInbound.Dias.Max();
        var resumenes = activas.Where(r => r.Pauta.DiaResumen.HasValue)
            .Select(r => (Regla: r, Previsto: DiaDelResumen(hoy, r.Pauta.DiaResumen!.Value, ultimaPasada)))
            .ToArray();
        var pendientes = new Dictionary<ClaveAvisoInbound, AvisoProgramableInbound>();
        foreach (var hecho in hechos)
        {
            if (hecho.RevelaSalud || hecho.Desde > hoy || !VigenteParaAvisos(hecho, hoy))
                continue;

            var dias = hecho.Vencimiento?.DayNumber - hoy.DayNumber;
            if (hecho.Estado != EstadoParaAvisoInbound.Vigente || dias <= horizonteResumen)
            {
                foreach (var (regla, previsto) in resumenes)
                {
                    if (previsto is not { } dia || !regla.AplicaEl(hecho.CentroId, dia))
                        continue;
                    var clave = new ClaveAvisoInbound(grupoDestinoId, regla.Id, null, dia);
                    if (!yaProgramados.Contains(clave))
                        pendientes.TryAdd(clave, new AvisoProgramableInbound(clave, null));
                }
            }

            // Solo la ola de serie más próxima con una ocurrencia válida corta las repeticiones de las anteriores.
            var ola = hecho.Estado == EstadoParaAvisoInbound.Vigente
                ? individuales.Where(r => r.DeSerie && OcurrenciaDeVencimiento(hoy, r.Pauta, dias) is { } previsto
                    && r.AplicaEl(hecho.CentroId, previsto))
                    .Min(r => (int?)r.Pauta.DiasUmbral)
                : null;

            foreach (var regla in individuales)
            {
                var pauta = regla.Pauta;
                DateOnly? previsto = pauta.Disparador switch
                {
                    DisparadorAvisoInbound.Vencimiento when pauta.DiasUmbral == 0
                        && hecho.Estado is (EstadoParaAvisoInbound.Vencido or EstadoParaAvisoInbound.EnTolerancia)
                        && (ultimaPasada is null || hecho.Vencimiento > ultimaPasada) => hecho.Vencimiento,
                    DisparadorAvisoInbound.Vencimiento when hecho.Estado == EstadoParaAvisoInbound.Vigente
                        && (!regla.DeSerie || pauta.DiasUmbral == ola) => OcurrenciaDeVencimiento(hoy, pauta, dias),
                    DisparadorAvisoInbound.EstadoDelRequerimiento when pauta.Estados.Contains(hecho.Estado) =>
                        UltimaOcurrencia(hoy, hoy.DayNumber - hecho.Desde.DayNumber, pauta.RepetirCadaDias),
                    DisparadorAvisoInbound.DocumentoNuevo when hecho.Estado == EstadoParaAvisoInbound.PendienteDeValidar =>
                        hecho.Desde,
                    _ => null,
                };
                if (previsto is not { } dia || !regla.AplicaEl(hecho.CentroId, dia))
                    continue;

                var clave = new ClaveAvisoInbound(grupoDestinoId, regla.Id, hecho.HechoId, dia);
                if (!yaProgramados.Contains(clave))
                    pendientes.TryAdd(clave, new AvisoProgramableInbound(clave,
                        hecho.Estado == EstadoParaAvisoInbound.EnTolerancia ? hecho.ToleranciaHasta : null));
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

    private static DateOnly? OcurrenciaDeVencimiento(DateOnly hoy, PautaAvisoInbound pauta, int? dias) =>
        pauta.Disparador == DisparadorAvisoInbound.Vencimiento && dias is { } faltan
        && (pauta.DiasUmbral == 0 ? faltan == 0 : faltan > 0 && faltan <= pauta.DiasUmbral)
            ? UltimaOcurrencia(hoy, pauta.DiasUmbral - faltan, pauta.RepetirCadaDias)
            : null;

    private static DateOnly UltimaOcurrencia(DateOnly hoy, int transcurridos, int intervalo) =>
        hoy.AddDays(-(intervalo == 0 ? transcurridos : transcurridos % intervalo));

    private static DateOnly? DiaDelResumen(DateOnly hoy, DayOfWeek dia, DateOnly? ultimaPasada)
    {
        var previsto = hoy.AddDays(-((7 + (int)hoy.DayOfWeek - (int)dia) % 7));
        return previsto == hoy || previsto > ultimaPasada ? previsto : null;
    }
}
