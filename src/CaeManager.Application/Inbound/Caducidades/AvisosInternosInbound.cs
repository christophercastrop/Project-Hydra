using CaeManager.Domain.Inbound.Configuracion;

namespace CaeManager.Application.Inbound.Caducidades;

/// <summary>Una aceptación por entrega. Un canal cerrado o un fallo dejan pendiente el intento.</summary>
public interface ICanalAvisosInternosInbound
{
    Task<bool> EntregarAsync(Guid entregaId, Guid usuarioId, CanalAvisoInbound canal, string? correo,
        CancellationToken cancellationToken);
}

public static class AvisosInternosInbound
{
    public static HechoParaAvisoInbound? HechoVigente(DateOnly hoy, ClaveAvisoInbound clave, DateOnly? toleranciaHasta,
        IReadOnlyList<ReglaAvisoInbound> reglas, IEnumerable<HechoParaAvisoInbound> hechos, bool caducidadesActivas) =>
        hechos.FirstOrDefault(h => (clave.HechoId is null || clave.HechoId == h.HechoId)
            && Evaluar(hoy, clave.DiaPrevisto, clave.GrupoDestinoId, reglas, h, caducidadesActivas)
                .Any(a => a.Clave == clave && a.ToleranciaHasta == toleranciaHasta));

    // El mismo documento puede haber entrado en tolerancia o vencido desde el resumen.
    // Se conserva su estado actual y se exige que ya estuviera validado el día previsto.
    private static HechoParaAvisoInbound ParaRevalidar(ClaveAvisoInbound clave, HechoParaAvisoInbound hecho) =>
        clave.HechoId is null && hecho.DiaValidacion is { } validacion
            && hecho.Estado is EstadoParaAvisoInbound.EnTolerancia or EstadoParaAvisoInbound.Vencido
            ? hecho with { Desde = validacion }
            : hecho;

    // Se evalúa cada hecho con todas sus olas aplicables. Así un resumen conserva la procedencia
    // por Centro de Trabajo hasta intersectarla con la Asignación de Cartera de cada Gestor CAE.
    public static IEnumerable<AvisoProgramableInbound> Evaluar(DateOnly hoy, DateOnly? ultimaPasada,
        Guid grupoId, IReadOnlyList<ReglaAvisoInbound> reglas, HechoParaAvisoInbound hecho, bool caducidadesActivas)
    {
        if (hecho.RevelaSalud || hecho.CentroId is null)
            yield break;

        // El motor recibe un límite exclusivo y comprueba la vigencia en el día previsto.
        var desde = ultimaPasada ?? hoy;
        var aplicables = reglas.Where(r => r.AplicaEl(hecho.CentroId, hoy)
            && (caducidadesActivas || r.Pauta.Disparador != DisparadorAvisoInbound.Vencimiento)).ToArray();
        foreach (var aviso in MotorAvisosInbound.Evaluar(hoy, grupoId, aplicables, [hecho],
            new HashSet<ClaveAvisoInbound>(), desde == DateOnly.MinValue ? null : desde.AddDays(-1)))
        {
            var dia = aviso.Clave.DiaPrevisto;
            if (dia < desde)
                continue;
            // El umbral cero conserva la ocurrencia del día en que aún estaba vigente.
            if (dia == hecho.Vencimiento && aplicables.Any(r => r.Id == aviso.Clave.ReglaId
                && r.Pauta.Disparador == DisparadorAvisoInbound.Vencimiento && r.Pauta.DiasUmbral == 0))
                yield return aviso with { ToleranciaHasta = null };
            // Una validación posterior al día previsto de una ola no la dispara retroactivamente.
            else if (dia >= ParaRevalidar(aviso.Clave, hecho).Desde)
                yield return aviso;
        }
    }
}
