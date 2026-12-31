using CaeManager.Application.CapacidadesTenant;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.DerechosInteresado;
using CaeManager.Domain.Tenants;

namespace CaeManager.Application.DerechosInteresado;

public readonly record struct AvisosPlazoDerechos(int Vencidas, int VencenHoy, int Proximas)
{
    public const int DiasDeAntelacion = 7;
    public bool HayAvisos => Vencidas > 0 || VencenHoy > 0 || Proximas > 0;
}

public interface IAlertasPlazoDerechos
{
    Task<AvisosPlazoDerechos> LeerAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Aviso vivo de #2002. Se mantiene desde siete días antes del plazo efectivo, cambia el día
/// del vencimiento y se retira al cerrar la solicitud. Se revalida D-3 en cada lectura de la campana.
/// </summary>
public sealed class AlertasPlazoDerechos(
    IAutoridadCapacidadesTenant autoridad,
    ICurrentUserService usuario,
    ISolicitudDerechoInteresadoRepository solicitudes,
    TimeProvider reloj) : IAlertasPlazoDerechos
{
    public async Task<AvisosPlazoDerechos> LeerAsync(CancellationToken cancellationToken)
    {
        if (await usuario.ObtenerPapelActivoConCancelacionAsync(cancellationToken)
                is not (PapelActivo.TenantDeOrigen or PapelActivo.Outbound or PapelActivo.SinPapel)
            || !await autoridad.TieneCapacidadAsync(CapacidadTenant.DerechosDelInteresado, cancellationToken))
            return default;

        var hoy = DiaDeNegocio.Hoy(reloj);
        var plazos = await solicitudes.PlazosAbiertosHastaAsync(hoy.AddDays(AvisosPlazoDerechos.DiasDeAntelacion), cancellationToken);
        return new(plazos.Count(p => p < hoy), plazos.Count(p => p == hoy), plazos.Count(p => p > hoy));
    }
}
