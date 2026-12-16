using CaeManager.Domain.Inbound.EvidenciasInbound;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

/// <summary>
/// Observación de servidor tomada antes de decidir. El objeto incluye contrato, Tenant TEC, original, huella y fechas.
/// No se almacenan aquí nombres, motivos libres, identificadores personales ni el contenido del PDF.
/// </summary>
public sealed record ObservacionValidacionInbound(
    Guid TenantTceId, VeredictoInbound.Objeto Original, MetodoValidacionInbound Metodo,
    DateTime PropuestaEnUtc, PropuestaValidacionInbound Propuesta, bool OcultaAlGestorCae)
{
    public static ObservacionValidacionInbound Desde(ObservacionSombraInbound fila) =>
        new(fila.TenantId, new(fila.ContratoAccesoId, fila.TenantOrigenId, fila.DocumentoOrigenId,
            fila.HuellaOriginalSha256, fila.TipoDocumentoId, fila.FechaEmision, fila.FechaVencimiento),
            new(fila.VersionReglas, fila.Modelo, fila.VersionPrompt), fila.PropuestaEnUtc, fila.Propuesta, fila.OcultaAlGestorCae);
}

public sealed record ResultadoSombraInbound(
    Guid TipoDocumentoId, MetodoValidacionInbound Metodo, bool OcultaAlGestorCae,
    int Observaciones, int SinVeredictoDefinitivo, int NoComparables, int Abstenciones,
    int Coincidencias, int AprobacionesConfirmadas, int AprobacionesRechazadas, int AprobacionesIncompletas,
    int RechazosDeValidados, int IncompletosValidados)
{
    public int Comparables => Observaciones - SinVeredictoDefinitivo - NoComparables - Abstenciones;
    public int AprobacionesEvaluadas => AprobacionesConfirmadas + AprobacionesRechazadas + AprobacionesIncompletas;
    /// <summary>Un PDF presentado en varios contratos puede generar varias decisiones sobre el mismo contenido.</summary>
    public int OriginalesDistintosConAprobacionEvaluada { get; init; }
    public decimal? PrecisionAprobaciones => Proporcion(AprobacionesConfirmadas, AprobacionesEvaluadas);
    public decimal? Concordancia => Proporcion(Coincidencias, Comparables);
    public decimal? Cobertura => Proporcion(Comparables, Observaciones);
    private static decimal? Proporcion(int parte, int total) => total == 0 ? null : (decimal)parte / total;
}

/// <summary>
/// IN-51. Cálculo sin escrituras sobre la cartera previamente autorizada de un único Tenant TCE.
/// No habilita automatismos. Una decisión en ventana, descartada o deshecha nunca sirve de referencia.
/// </summary>
public static class MedicionSombraInbound
{
    public static IReadOnlyList<ResultadoSombraInbound> Calcular(
        Guid tenantTceId, IEnumerable<ObservacionValidacionInbound> observaciones, IEnumerable<VeredictoInbound> veredictos) =>
        Medir(tenantTceId, observaciones, veredictos, null, null, null);

    /// <summary>
    /// Agrupa por fecha de propuesta en [desde, hasta). Una decisión posterior al periodo puede resolverla
    /// hasta el corte. Deben incluirse las exposiciones previas al periodo para comprobar la revisión a ciegas.
    /// </summary>
    public static IReadOnlyList<ResultadoSombraInbound> CalcularPeriodo(
        Guid tenantTceId, IEnumerable<ObservacionValidacionInbound> observaciones, IEnumerable<VeredictoInbound> veredictos,
        DateTime desdeUtc, DateTime hastaExclusivoUtc, DateTime corteUtc)
    {
        if (desdeUtc.Kind != DateTimeKind.Utc || hastaExclusivoUtc.Kind != DateTimeKind.Utc || corteUtc.Kind != DateTimeKind.Utc
            || desdeUtc >= hastaExclusivoUtc || corteUtc < hastaExclusivoUtc)
            throw new ArgumentException("Indica un periodo UTC válido y un corte al finalizar el periodo o posterior.");
        return Medir(tenantTceId, observaciones, veredictos, desdeUtc, hastaExclusivoUtc, corteUtc);
    }

    private static IReadOnlyList<ResultadoSombraInbound> Medir(
        Guid tenantTceId, IEnumerable<ObservacionValidacionInbound> observaciones, IEnumerable<VeredictoInbound> veredictos,
        DateTime? desde, DateTime? hasta, DateTime? corte)
    {
        if (tenantTceId == Guid.Empty)
            throw new ArgumentException("Falta el Tenant TCE.", nameof(tenantTceId));

        var finales = veredictos
            .Where(v => v.TenantId == tenantTceId && v.Estado == EstadoVeredictoInbound.Materializado)
            .Where(v => corte is null || v.MaterializadoEnUtc <= corte)
            .DistinctBy(v => v.Id)
            .ToLookup(v => new VeredictoInbound.Objeto(v.ContratoAccesoId, v.TenantOrigenId, v.DocumentoOrigenId,
                v.HuellaOriginalSha256, v.TipoDocumentoId, v.FechaEmisionVista, v.FechaVencimientoVista));

        var propias = observaciones.Where(o => o.TenantTceId == tenantTceId).ToArray();
        // Si se mostró una propuesta antes de decidir sobre el mismo PDF, incluso en otro Centro
        // o con otro método, no podemos acreditar una revisión independiente.
        var visibles = propias.Where(o => !o.OcultaAlGestorCae && o.Propuesta != PropuestaValidacionInbound.Abstenerse)
            .GroupBy(o => (o.Original.TenantOrigenId, o.Original.HuellaOriginalSha256))
            .ToDictionary(g => g.Key, g => g.Min(o => o.PropuestaEnUtc));

        return propias
            .Where(o => corte is null || o.PropuestaEnUtc <= corte)
            .GroupBy(o => (o.Original, o.Metodo, o.OcultaAlGestorCae))
            .Select(caso => (Primera: caso.MinBy(o => o.PropuestaEnUtc)!, Intentos: caso))
            .Where(c => desde is null || c.Primera.PropuestaEnUtc >= desde && c.Primera.PropuestaEnUtc < hasta)
            .GroupBy(c => (c.Primera.Original.TipoDocumentoId, c.Primera.Metodo, c.Primera.OcultaAlGestorCae))
            .Select(grupo =>
            {
                int total = 0, sinFinal = 0, noComparables = 0, abstenciones = 0, aciertos = 0;
                int confirmadas = 0, rechazadas = 0, incompletas = 0, falsosRechazos = 0, falsosIncompletos = 0;
                var originales = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // Un reintento idéntico no multiplica la muestra. Si hay predicciones contradictorias
                // para el mismo caso, no se puede escoger retrospectivamente la que acertó.
                foreach (var (observacion, intentos) in grupo)
                {
                    total++;
                    var original = observacion.Original;
                    if (intentos.Any(o => o.Propuesta != observacion.Propuesta || !EsValida(o)))
                    {
                        noComparables++;
                        continue;
                    }

                    var decisiones = finales[original].Take(2).ToArray();
                    if (decisiones.Length == 0)
                    {
                        sinFinal++;
                        continue;
                    }
                    var decision = decisiones[0];
                    var expuesta = observacion.OcultaAlGestorCae
                        && visibles.TryGetValue((original.TenantOrigenId, original.HuellaOriginalSha256), out var visibleDesde)
                        && visibleDesde <= decision.RegistradoEnUtc;
                    if (expuesta || decisiones.Length != 1 || decision.RegistradoEnUtc <= observacion.PropuestaEnUtc
                        || decision.Via is not (ViaVeredictoInbound.Manual or ViaVeredictoInbound.Lote))
                    {
                        noComparables++;
                        continue;
                    }
                    if (observacion.Propuesta == PropuestaValidacionInbound.Abstenerse)
                    {
                        abstenciones++;
                        continue;
                    }

                    var real = decision.Tipo switch
                    {
                        TipoVeredictoInbound.Validado => PropuestaValidacionInbound.Validar,
                        TipoVeredictoInbound.Rechazado when decision.CausaRechazo == CausaRechazoEvidenciaInbound.Incompleto
                            => PropuestaValidacionInbound.Incompleto,
                        TipoVeredictoInbound.Rechazado => PropuestaValidacionInbound.Rechazar,
                        _ => throw new InvalidOperationException("Veredicto sin equivalencia en la medición."),
                    };
                    if (real == observacion.Propuesta)
                        aciertos++;
                    if (observacion.Propuesta == PropuestaValidacionInbound.Validar)
                        originales.Add(original.HuellaOriginalSha256!);
                    switch (observacion.Propuesta, real)
                    {
                        case (PropuestaValidacionInbound.Validar, PropuestaValidacionInbound.Validar): confirmadas++; break;
                        case (PropuestaValidacionInbound.Validar, PropuestaValidacionInbound.Rechazar): rechazadas++; break;
                        case (PropuestaValidacionInbound.Validar, PropuestaValidacionInbound.Incompleto): incompletas++; break;
                        case (PropuestaValidacionInbound.Rechazar, PropuestaValidacionInbound.Validar): falsosRechazos++; break;
                        case (PropuestaValidacionInbound.Incompleto, PropuestaValidacionInbound.Validar): falsosIncompletos++; break;
                    }
                }

                return new ResultadoSombraInbound(grupo.Key.TipoDocumentoId, grupo.Key.Metodo, grupo.Key.OcultaAlGestorCae,
                    total, sinFinal, noComparables, abstenciones, aciertos, confirmadas, rechazadas, incompletas,
                    falsosRechazos, falsosIncompletos)
                {
                    OriginalesDistintosConAprobacionEvaluada = originales.Count
                };
            }).ToArray();
    }

    private static bool EsValida(ObservacionValidacionInbound o) =>
        o.PropuestaEnUtc.Kind == DateTimeKind.Utc && o.PropuestaEnUtc != default
        && Enum.IsDefined(o.Propuesta) && EvidenciaInbound.EsHuellaSha256(o.Original.HuellaOriginalSha256)
        && o.Original.ContratoAccesoId != Guid.Empty && o.Original.TipoDocumentoId != Guid.Empty
        && o.Original.TenantOrigenId != Guid.Empty && o.Original.DocumentoOrigenId != Guid.Empty
        && !string.IsNullOrWhiteSpace(o.Metodo.VersionReglas)
        && ((o.Metodo.Modelo is null && o.Metodo.VersionPrompt is null)
            || (!string.IsNullOrWhiteSpace(o.Metodo.Modelo) && !string.IsNullOrWhiteSpace(o.Metodo.VersionPrompt)));
}
