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
    // Se evalúa cada hecho con todas sus olas aplicables. Así un resumen conserva la procedencia
    // por Centro de Trabajo hasta intersectarla con la Asignación de Cartera de cada Gestor CAE.
    public static IEnumerable<AvisoProgramableInbound> Evaluar(DateOnly hoy, DateOnly? ultimaPasada,
        Guid grupoId, IReadOnlyList<ReglaAvisoInbound> reglas, HechoParaAvisoInbound hecho, bool caducidadesActivas)
    {
        if (hecho.RevelaSalud || hecho.CentroId is null)
            yield break;

        var aplicables = reglas.Where(r => r.AplicaEl(hecho.CentroId, hecho.Desde)
            && (caducidadesActivas || r.Pauta.Disparador != DisparadorAvisoInbound.Vencimiento)).ToArray();
        foreach (var aviso in MotorAvisosInbound.Evaluar(hoy, grupoId, aplicables, [hecho],
            new HashSet<ClaveAvisoInbound>(), ultimaPasada))
        {
            var dia = aviso.Clave.DiaPrevisto;
            if (dia <= (ultimaPasada ?? hoy.AddDays(-1)))
                continue;
            // El umbral cero puede recuperarse al observar el paso a vencido o a tolerancia.
            if (dia >= hecho.Desde || (aviso.Clave.HechoId != null && dia == hecho.Vencimiento
                && hecho.Estado is EstadoParaAvisoInbound.Vencido or EstadoParaAvisoInbound.EnTolerancia))
                yield return aviso;
        }
    }
}
