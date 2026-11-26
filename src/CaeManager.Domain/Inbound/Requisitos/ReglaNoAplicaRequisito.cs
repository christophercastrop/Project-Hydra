namespace CaeManager.Domain.Inbound.Requisitos;

/// <summary>
/// IN-50 (DECISION_LOG 2026-11-25, Q10, Q11 y Q12): las reglas de una excepción «No aplica» sobre un requisito, sin entidad ni
/// tabla todavía (B-16 las necesita). Una excepción «No aplica»:
/// <list type="bullet">
/// <item>lleva una descripción obligatoria (Q10); el adjunto es opcional y lo decide quien persiste;</item>
/// <item>vale solo desde que se marca: ni fecha pasada ni programada a futuro (Q11);</item>
/// <item>no puede haber dos activas sobre el mismo requisito y el mismo sujeto (Q12);</item>
/// <item>nunca recae en un requisito de nivel N1, es decir, de origen <see cref="OrigenRequisito.LegalN1"/> (plan B-16).</item>
/// </list>
/// </summary>
// shortcut: sin consumidor hasta que B-16 añada la entidad (necesita esquema); la guarda de duplicados exige además un índice único parcial
// shortcut: «nunca N1» cubre solo LegalN1; el front excluye además «Preventivo» (ModeloConfiguracionInbound.AdmiteNoAplica), que el dominio no
// distingue: B-16 no debe tomar AdmiteNoAplica como la guarda completa hasta decidir esa marca (DECISIÓN NECESARIA del inventario IN-50)
public static class ReglaNoAplicaRequisito
{
    public const int LongitudMaximaDescripcion = 2000;

    public static bool AdmiteNoAplica(OrigenRequisito origen) => origen != OrigenRequisito.LegalN1;

    /// <summary>La descripción recortada; vacía, de blancos o demasiado larga no vale.</summary>
    public static string ValidarDescripcion(string? descripcion)
    {
        var texto = descripcion?.Trim();
        if (string.IsNullOrEmpty(texto))
            throw new ArgumentException("Un «No aplica» lleva una descripción.", nameof(descripcion));
        if (texto.Length > LongitudMaximaDescripcion)
            throw new ArgumentException($"La descripción tiene como máximo {LongitudMaximaDescripcion} caracteres.", nameof(descripcion));
        return texto;
    }

    /// <summary>El «No aplica» vale solo desde hoy (Q11): cualquier otra fecha de inicio se rechaza.</summary>
    public static DateOnly ValidarDesde(DateOnly desde, DateOnly hoy)
    {
        if (desde != hoy)
            throw new ArgumentException("Un «No aplica» vale solo desde hoy: no se marca con fecha pasada ni futura.", nameof(desde));
        return desde;
    }

    /// <summary>
    /// Q12: ya hay un «No aplica» activo sobre ese requisito y ese sujeto. <paramref name="sujetoId"/> nulo es el de la Empresa
    /// contratista o todo el contrato de acceso; no choca con el de un Trabajador concreto. <paramref name="activos"/> son solo los
    /// no retirados: quien llama no pasa los retirados, o el requisito quedaría bloqueado para siempre.
    /// </summary>
    public static bool HayDuplicadoActivo(
        IEnumerable<(Guid RequisitoId, Guid? SujetoId)> activos, Guid requisitoId, Guid? sujetoId)
    {
        ArgumentNullException.ThrowIfNull(activos);
        return activos.Any(a => a.RequisitoId == requisitoId && a.SujetoId == sujetoId);
    }
}
