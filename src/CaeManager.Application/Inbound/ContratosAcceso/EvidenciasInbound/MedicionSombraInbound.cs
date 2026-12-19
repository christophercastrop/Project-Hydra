using System.Globalization;
using System.Linq.Expressions;
using CaeManager.Domain.Inbound.EvidenciasInbound;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

/// <summary>Solo para el Actor Sistema en un Tenant TCE explícito. Nunca expone observaciones individuales.</summary>
public interface IInformeSombraInbound
{
    Task<IReadOnlyList<CoberturaCapturaSombraInbound>> MedirCapturaAsync(
        DateTime desdeUtc, DateTime hastaExclusivoUtc, DateTime corteUtc, CancellationToken ct);

    Task<IReadOnlyList<ResultadoSombraInbound>> MedirAsync(
        DateTime desdeUtc, DateTime hastaExclusivoUtc, DateTime corteUtc, CancellationToken ct);

    Task<IReadOnlyList<ComparacionSombraInbound>> CompararAsync(
        DateTime desdeUtc, DateTime separacionUtc, DateTime hastaExclusivoUtc, DateTime corteUtc, CancellationToken ct);

    Task<IReadOnlyList<ComparacionSombraInbound>> CompararConSeguimientoAsync(
        DateTime desdeUtc, DateTime separacionUtc, DateTime hastaExclusivoUtc, DateTime corteUtc, TimeSpan seguimiento, CancellationToken ct);

    Task<IReadOnlyList<ComparacionSombraInbound>> CompararLiquidacionesAsync(
        DateTime desdeUtc, DateTime separacionUtc, DateTime hastaExclusivoUtc, DateTime corteUtc,
        DateOnly primeraLiquidacion, TimeSpan seguimiento, CancellationToken ct);
}

/// <summary>
/// Por fecha de registro del veredicto humano, materializado al corte. Incluye tipos aún sin lector y separa el lote.
/// Cada veredicto cuenta una vez, aunque haya varios métodos o reintentos. La presencia de una propuesta oculta
/// no demuestra su acierto ni la independencia del veredicto. Esas comprobaciones corresponden al cotejo.
/// </summary>
public sealed record CoberturaCapturaSombraInbound(
    Guid TipoDocumentoId, ViaVeredictoInbound Via, int Veredictos, int SinHuella,
    int ConObservacionPrevia, int ConPropuestaPrevia, int ConPropuestaOcultaPrevia)
{
    public int ConHuella => Veredictos - SinHuella;
    public int SinObservacionPrevia => ConHuella - ConObservacionPrevia;
    public int SoloAbstenciones => ConObservacionPrevia - ConPropuestaPrevia;
    /// <summary>Decisiones con propuesta oculta y exposición directa o posible por el ZIP antes de decidir o al decidir.</summary>
    public int ConPropuestaOcultaYExposicion { get; init; }
    public int ConPropuestaOcultaSinExposicion => ConPropuestaOcultaPrevia - ConPropuestaOcultaYExposicion;
    public decimal? CoberturaSinExposicion => Veredictos == 0 ? null : (decimal)ConPropuestaOcultaSinExposicion / Veredictos;
    public decimal? CoberturaObservaciones => Veredictos == 0 ? null : (decimal)ConObservacionPrevia / Veredictos;
    public decimal? CoberturaPropuestasOcultas => Veredictos == 0 ? null : (decimal)ConPropuestaOcultaPrevia / Veredictos;
    public decimal? CoberturaObservacionesConHuella => ConHuella == 0 ? null : (decimal)ConObservacionPrevia / ConHuella;
    public decimal? CoberturaPropuestasOcultasConHuella => ConHuella == 0 ? null : (decimal)ConPropuestaOcultaPrevia / ConHuella;
}

/// <summary>Periodos contiguos de propuesta al mismo corte. La variación es una diferencia de proporciones.</summary>
public sealed record ComparacionSombraInbound(Guid TipoDocumentoId, MetodoValidacionInbound Metodo, bool OcultaAlGestorCae,
    ResultadoSombraInbound? Anterior, ResultadoSombraInbound? Actual, int OriginalesEvaluadosEnAmbosPeriodos)
{
    /// <summary>Solo RNT/RLC. El segundo mes es el siguiente. Cada resultado conserva su versión exacta con el mes exigido.</summary>
    public DateOnly? PrimeraLiquidacion { get; init; }
    public decimal? VariacionPrecisionAprobaciones => Actual?.PrecisionAprobaciones - Anterior?.PrecisionAprobaciones;
    public decimal? VariacionCoberturaRevision => Actual?.CoberturaRevisionAprobaciones - Anterior?.CoberturaRevisionAprobaciones;
    public int OriginalesNuevosConAprobacionEvaluada =>
        (Actual?.OriginalesDistintosConAprobacionEvaluada ?? 0) - OriginalesEvaluadosEnAmbosPeriodos;
}

/// <summary>
/// Observación de servidor tomada antes de decidir. El objeto incluye contrato, Tenant TEC, original, huella y fechas.
/// No se almacenan aquí nombres, motivos libres, identificadores personales ni el contenido del PDF.
/// </summary>
public sealed record ObservacionValidacionInbound(
    Guid TenantTceId, VeredictoInbound.Objeto Original, MetodoValidacionInbound Metodo,
    DateTime PropuestaEnUtc, PropuestaValidacionInbound Propuesta, bool OcultaAlGestorCae)
{
    public MotivoCotejoSombra? Motivo { get; init; }
    // El cierre de un sucesor puede exponer el PDF anterior, pero nunca decide sobre él.
    public DateTime? CierreReservaEnUtc { get; init; }

    public static ObservacionValidacionInbound Desde(ObservacionSombraInbound fila) =>
        new(fila.TenantId, new(fila.ContratoAccesoId, fila.TenantOrigenId, fila.DocumentoOrigenId,
            fila.HuellaOriginalSha256, fila.TipoDocumentoId, fila.FechaEmision, fila.FechaVencimiento),
            new(fila.VersionReglas, fila.Modelo, fila.VersionPrompt), fila.PropuestaEnUtc, fila.Propuesta, fila.OcultaAlGestorCae)
        { Motivo = fila.Motivo };
}

/// <summary>Una decisión por destino comparable, incluidas las abstenciones. No equivale al número de clics ni al tiempo ahorrado.</summary>
public sealed record RevisionHumanaSombra(int Decisiones, int Abstenciones, int ValidadosPorPersona,
    int AprobacionesConfirmadas, int AprobacionesRechazadas, int AprobacionesIncompletas)
{
    public int AprobacionesEvaluadas => AprobacionesConfirmadas + AprobacionesRechazadas + AprobacionesIncompletas;
    public decimal? PrecisionAprobaciones => AprobacionesEvaluadas == 0 ? null : (decimal)AprobacionesConfirmadas / AprobacionesEvaluadas;
    public decimal? FraccionValidacionesAnticipadas => ValidadosPorPersona == 0 ? null : (decimal)AprobacionesConfirmadas / ValidadosPorPersona;
}

/// <summary>Una sola causa por caso excluido. El orden de los controles evita atribuir una exposición a un veredicto ambiguo.</summary>
public enum MotivoExclusionSombra
{
    PropuestaInvalida,
    PropuestasContradictorias,
    VariosVeredictos,
    PropuestaTardia,
    ViaDesconocida,
    ExposicionPrevia,
    CriterioOficialAmbiguo
}

public sealed record ResultadoSombraInbound(
    Guid TipoDocumentoId, MetodoValidacionInbound Metodo, bool OcultaAlGestorCae,
    int Observaciones, int SinVeredictoDefinitivo, int NoComparables, int Abstenciones,
    int Coincidencias, int AprobacionesConfirmadas, int AprobacionesRechazadas, int AprobacionesIncompletas,
    int RechazosDeValidados, int IncompletosValidados)
{
    public int Comparables => Observaciones - SinVeredictoDefinitivo - NoComparables - Abstenciones;
    public IReadOnlyDictionary<MotivoExclusionSombra, int> NoComparablesPorMotivo { get; init; }
        = new Dictionary<MotivoExclusionSombra, int>();
    public IReadOnlyDictionary<ViaVeredictoInbound, RevisionHumanaSombra> RevisionPorVia { get; init; }
        = new Dictionary<ViaVeredictoInbound, RevisionHumanaSombra>();
    /// <summary>Tiempo desde la primera propuesta hasta el límite inclusivo para materializar el veredicto.</summary>
    public TimeSpan? Seguimiento { get; init; }
    /// <summary>Casos aún sin el tiempo completo, fuera de Observaciones incluso si ya tienen veredicto.</summary>
    public int SinSeguimientoCompleto { get; init; }
    /// <summary>Abstenciones al cotejar, incluso sin decisión posterior. No se suman a las categorías del veredicto humano.</summary>
    public IReadOnlyDictionary<MotivoCotejoSombra, int> AbstencionesPorMotivo { get; init; }
        = new Dictionary<MotivoCotejoSombra, int>();
    public int AbstencionesSinMotivoUnico { get; init; }
    public int AbstencionesAlCotejar => AbstencionesPorMotivo.Values.Sum() + AbstencionesSinMotivoUnico;
    public int AprobacionesEvaluadas => AprobacionesConfirmadas + AprobacionesRechazadas + AprobacionesIncompletas;
    /// <summary>Desde la primera propuesta hasta registrar el veredicto humano comparable. No mide tiempo de trabajo ni SLA.</summary>
    public TimeSpan? MedianaHastaVeredicto { get; init; }
    /// <summary>Percentil 90 por rango más próximo superior, sin la ventana posterior de Deshacer.</summary>
    public TimeSpan? Percentil90HastaVeredicto { get; init; }
    /// <summary>Propuestas de validar coherentes y aún sin veredicto materializado al corte.</summary>
    public int AprobacionesSinVeredictoDefinitivo { get; init; }
    /// <summary>Las propuestas contradictorias o inválidas no tienen un sentido único y quedan en NoComparables.</summary>
    public int AprobacionesNoComparables { get; init; }
    /// <summary>Solo casos coherentes. Las contradicciones con alguna propuesta de validar se informan aparte.</summary>
    public int AprobacionesPropuestas => AprobacionesEvaluadas + AprobacionesSinVeredictoDefinitivo + AprobacionesNoComparables;
    public int CasosConAprobacionContradictoria { get; init; }
    public decimal? CoberturaRevisionAprobaciones => Proporcion(AprobacionesEvaluadas, AprobacionesPropuestas);
    public int RechazosConfirmados { get; init; }
    public int RechazosMarcadosIncompletos { get; init; }
    public int IncompletosConfirmados { get; init; }
    public int IncompletosRechazados { get; init; }
    public int RechazosEvaluados => RechazosConfirmados + RechazosMarcadosIncompletos + RechazosDeValidados;
    public int IncompletosEvaluados => IncompletosConfirmados + IncompletosRechazados + IncompletosValidados;
    public decimal? PrecisionRechazos => Proporcion(RechazosConfirmados, RechazosEvaluados);
    public decimal? PrecisionIncompletos => Proporcion(IncompletosConfirmados, IncompletosEvaluados);
    /// <summary>Un PDF presentado en varios contratos puede generar varias decisiones sobre el mismo contenido.</summary>
    public int OriginalesDistintosConAprobacionEvaluada { get; init; }
    /// <summary>PDF con decisiones comparables de aprobación y sin ningún rechazo o incompleto entre ellas.</summary>
    public int OriginalesConAprobacionesConfirmadasSinDiscrepancias { get; init; }
    /// <summary>El mismo PDF recibió tanto confirmaciones como rechazos o incompletos ante propuestas de aprobación.</summary>
    public int OriginalesConDecisionesMixtas { get; init; }
    /// <summary>Solo sobre propuestas de aprobación evaluadas. Cada PDF pesa una vez, aunque figure en varios contratos.</summary>
    public decimal? ProporcionOriginalesSinDiscrepancias =>
        Proporcion(OriginalesConAprobacionesConfirmadasSinDiscrepancias, OriginalesDistintosConAprobacionEvaluada);
    public IReadOnlyDictionary<CausaRechazoEvidenciaInbound, int> CausasDeAprobacionesNoConfirmadas { get; init; }
        = new Dictionary<CausaRechazoEvidenciaInbound, int>();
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
    // Proyección de servidor. Excluye la identidad del Gestor CAE, el motivo libre y la referencia a la evidencia.
    public sealed record Decision(Guid Id, Guid TenantId, VeredictoInbound.Objeto Original, EstadoVeredictoInbound Estado,
        DateTime RegistradoEnUtc, DateTime? MaterializadoEnUtc, ViaVeredictoInbound Via, TipoVeredictoInbound Tipo,
        CausaRechazoEvidenciaInbound? CausaRechazo, DateTime? DescartadoEnUtc = null, string? CriterioOficial = null);

    public static Expression<Func<VeredictoInbound, Decision>> Proyectar { get; } = v =>
        new Decision(v.Id, v.TenantId, new VeredictoInbound.Objeto(v.ContratoAccesoId, v.TenantOrigenId, v.DocumentoOrigenId,
            v.HuellaOriginalSha256, v.TipoDocumentoId, v.FechaEmisionVista, v.FechaVencimientoVista),
            v.Estado, v.RegistradoEnUtc, v.MaterializadoEnUtc, v.Via, v.Tipo, v.CausaRechazo, v.DescartadoEnUtc, v.CriterioOficial);

    private static readonly Func<VeredictoInbound, Decision> DesdeVeredicto = Proyectar.Compile();

    public static IReadOnlyList<ResultadoSombraInbound> Calcular(
        Guid tenantTceId, IEnumerable<ObservacionValidacionInbound> observaciones, IEnumerable<VeredictoInbound> veredictos) =>
        Medir(tenantTceId, observaciones, veredictos.Select(DesdeVeredicto), null, null, null);

    /// <summary>
    /// Agrupa por fecha de propuesta en [desde, hasta). Una decisión posterior al periodo puede resolverla
    /// hasta el corte. Deben incluirse las exposiciones previas al periodo para comprobar la revisión a ciegas.
    /// </summary>
    public static IReadOnlyList<ResultadoSombraInbound> CalcularPeriodo(
        Guid tenantTceId, IEnumerable<ObservacionValidacionInbound> observaciones, IEnumerable<VeredictoInbound> veredictos,
        DateTime desdeUtc, DateTime hastaExclusivoUtc, DateTime corteUtc) =>
        CalcularProyecciones(tenantTceId, observaciones, veredictos.Select(DesdeVeredicto), desdeUtc, hastaExclusivoUtc, corteUtc);

    public static IReadOnlyList<ResultadoSombraInbound> CalcularProyecciones(
        Guid tenantTceId, IEnumerable<ObservacionValidacionInbound> observaciones, IEnumerable<Decision> veredictos,
        DateTime desdeUtc, DateTime hastaExclusivoUtc, DateTime corteUtc)
    {
        ExigirPeriodo(desdeUtc, hastaExclusivoUtc, corteUtc);
        return Medir(tenantTceId, observaciones, veredictos, desdeUtc, hastaExclusivoUtc, corteUtc);
    }

    public static void ExigirPeriodo(DateTime desdeUtc, DateTime hastaExclusivoUtc, DateTime corteUtc)
    {
        if (desdeUtc.Kind != DateTimeKind.Utc || hastaExclusivoUtc.Kind != DateTimeKind.Utc || corteUtc.Kind != DateTimeKind.Utc
            || desdeUtc >= hastaExclusivoUtc || corteUtc < hastaExclusivoUtc)
            throw new ArgumentException("Indica un periodo UTC válido y un corte al finalizar el periodo o posterior.");
    }

    public static IReadOnlyList<ComparacionSombraInbound> CompararProyecciones(
        Guid tenantTceId, IReadOnlyList<ObservacionValidacionInbound> observaciones, IReadOnlyList<Decision> veredictos,
        DateTime desdeUtc, DateTime separacionUtc, DateTime hastaExclusivoUtc, DateTime corteUtc, TimeSpan? seguimiento = null,
        DateOnly? primeraLiquidacion = null)
    {
        if (seguimiento <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(seguimiento));
        ExigirPeriodo(desdeUtc, separacionUtc, corteUtc);
        ExigirPeriodo(separacionUtc, hastaExclusivoUtc, corteUtc);
        var segundaLiquidacion = primeraLiquidacion is { } mes ? SiguienteLiquidacion(mes) : (DateOnly?)null;
        var anteriores = new Dictionary<Serie, HashSet<string>>();
        var comunes = new Dictionary<Serie, int>();
        // Primero medir con el método exacto y todas las exposiciones del PDF. El emparejamiento
        // mensual posterior nunca fusiona intentos ni elimina una exposición de otro mes.
        var antes = Indexar(desdeUtc, separacionUtc, primeraLiquidacion,
            (s, huellas) => anteriores.Add(s, huellas.ToHashSet(StringComparer.OrdinalIgnoreCase)));
        var ahora = Indexar(separacionUtc, hastaExclusivoUtc, segundaLiquidacion, (s, huellas) =>
            {
                if (anteriores.TryGetValue(s, out var previas))
                    comunes.Add(s, huellas.Count(previas.Contains));
            });
        return antes.Keys.Union(ahora.Keys).OrderBy(s => s.Tipo).ThenBy(s => s.Metodo.VersionReglas, StringComparer.Ordinal)
            .ThenBy(s => s.Metodo.Modelo, StringComparer.Ordinal).ThenBy(s => s.Metodo.VersionPrompt, StringComparer.Ordinal)
            .ThenBy(s => s.Oculta)
            .Select(s => new ComparacionSombraInbound(s.Tipo, s.Metodo, s.Oculta, antes.GetValueOrDefault(s),
                ahora.GetValueOrDefault(s), comunes.GetValueOrDefault(s))
            { PrimeraLiquidacion = primeraLiquidacion }).ToArray();

        Dictionary<Serie, ResultadoSombraInbound> Indexar(DateTime inicio, DateTime fin, DateOnly? liquidacion,
            Action<Serie, IEnumerable<string>> contar)
        {
            var indice = new Dictionary<Serie, ResultadoSombraInbound>();
            Medir(tenantTceId, observaciones, veredictos, inicio, fin, corteUtc, (resultado, huellas) =>
            {
                if (Serie.De(resultado).ParaComparacion(liquidacion) is not { } clave)
                    return;
                indice.Add(clave, resultado);
                contar(clave, huellas);
            }, seguimiento);
            return indice;
        }
    }

    public static DateOnly SiguienteLiquidacion(DateOnly mes) =>
        mes.Day == 1 && mes < new DateOnly(9999, 12, 1)
            ? mes.AddMonths(1) : throw new ArgumentOutOfRangeException(nameof(mes));

    private readonly record struct Serie(Guid Tipo, MetodoValidacionInbound Metodo, bool Oculta)
    {
        public static Serie De(ResultadoSombraInbound r) => new(r.TipoDocumentoId, r.Metodo, r.OcultaAlGestorCae);

        public Serie? ParaComparacion(DateOnly? liquidacion)
        {
            if (liquidacion is null)
                return this;
            // Solo el formato emitido por CotejoOficialSombraInbound. El perfil, la procedencia
            // del contraste y la huella de criterios (incluido el desfase) siguen en la clave.
            if (Metodo.Modelo is not null || Metodo.VersionPrompt is not null
                || Metodo.VersionReglas.Split('/') is not [var origen, var perfil, var mes, var huella]
                || origen is not ("experimental-sello-2" or "emisor-confirmado-2")
                || perfil is not ("Rnt" or "Rlc")
                || mes != liquidacion.Value.ToString("yyyy-MM", CultureInfo.InvariantCulture)
                || huella.Length != 64 || !huella.All(char.IsAsciiHexDigitUpper))
                return null;
            return this with { Metodo = new($"{origen}/{perfil}/mensual/{huella}") };
        }
    }

    private static IReadOnlyList<ResultadoSombraInbound> Medir(
        Guid tenantTceId, IEnumerable<ObservacionValidacionInbound> observaciones, IEnumerable<Decision> veredictos,
        DateTime? desde, DateTime? hasta, DateTime? corte, Action<ResultadoSombraInbound, IEnumerable<string>>? contarOriginales = null,
        TimeSpan? seguimiento = null)
    {
        if (tenantTceId == Guid.Empty)
            throw new ArgumentException("Falta el Tenant TCE.", nameof(tenantTceId));

        var cierres = veredictos.Where(v => v.TenantId == tenantTceId)
            .Where(v => v.Estado == EstadoVeredictoInbound.Materializado && (corte is null || v.MaterializadoEnUtc <= corte)
                || v.Estado == EstadoVeredictoInbound.Descartado && (corte is null || v.DescartadoEnUtc <= corte))
            .DistinctBy(v => v.Id).ToArray();
        var finales = cierres.Where(v => v.Estado == EstadoVeredictoInbound.Materializado)
            .ToLookup(v => v.Original);

        var propias = observaciones.Where(o => o.TenantTceId == tenantTceId).ToArray();
        // PropuestaEnUtc fecha el INSERT, no el COMMIT. Otra copia aparentemente pendiente
        // pudo ser invisible para el ZIP. Basta el primer cierre posible de cualquier copia
        // para dejar de acreditar la independencia de las decisiones posteriores.
        var porDocumento = cierres.Where(v => v.Via is ViaVeredictoInbound.Manual or ViaVeredictoInbound.Lote)
            .ToLookup(v => (v.Original.TenantOrigenId, v.Original.ContratoAccesoId, v.Original.DocumentoOrigenId));
        var exportables = propias.Where(o => o.OcultaAlGestorCae)
            .SelectMany(o => porDocumento[(o.Original.TenantOrigenId, o.Original.ContratoAccesoId, o.Original.DocumentoOrigenId)]
                .Where(v => v.RegistradoEnUtc > o.PropuestaEnUtc)
                .Select(v => v.MaterializadoEnUtc ?? v.DescartadoEnUtc)
                .Append(o.CierreReservaEnUtc)
                .Where(c => c > o.PropuestaEnUtc && (corte is null || c <= corte))
                .Select(c => new { o.Original, Cierre = c }))
            .GroupBy(o => (o.Original.TenantOrigenId, o.Original.HuellaOriginalSha256))
            .ToDictionary(g => g.Key, g => g.Min(o => o.Cierre));

        // Tampoco se atribuye una decisión tras mostrar el original bajo dos criterios distintos.
        var criterios = propias.Select(o => (o.Original, o.PropuestaEnUtc, Clave: CriterioOficial(o.Metodo)))
            .Where(o => o.Clave is not null).ToLookup(o => o.Original);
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
                int total = 0, sinFinal = 0, aciertos = 0;
                var exclusiones = new Dictionary<MotivoExclusionSombra, int>();
                void Excluir(MotivoExclusionSombra motivo) => exclusiones[motivo] = exclusiones.GetValueOrDefault(motivo) + 1;
                int falsosRechazos = 0, falsosIncompletos = 0;
                int pendientesDeValidar = 0, aprobacionesNoComparables = 0;
                int rechazosConfirmados = 0, rechazosIncompletos = 0, incompletosConfirmados = 0, incompletosRechazados = 0;
                var originales = new Dictionary<string, (bool Confirmada, bool Discrepancia)>(StringComparer.OrdinalIgnoreCase);
                var causas = new Dictionary<CausaRechazoEvidenciaInbound, int>();
                var demoras = new List<long>();
                var porVia = new Dictionary<ViaVeredictoInbound, RevisionHumanaSombra>();
                var motivos = new Dictionary<MotivoCotejoSombra, int>();
                var sinMotivoUnico = 0;

                // Un reintento idéntico no multiplica la muestra. Si hay predicciones contradictorias
                // para el mismo caso, no se puede escoger retrospectivamente la que acertó.
                int sinSeguimiento = 0, contradiccionesConAprobacion = 0;
                foreach (var (observacion, todosLosIntentos) in grupo)
                {
                    if (seguimiento is { } plazo && corte - observacion.PropuestaEnUtc < plazo)
                    {
                        sinSeguimiento++;
                        continue;
                    }
                    var limite = observacion.PropuestaEnUtc + seguimiento;
                    var intentos = todosLosIntentos.Where(o => limite is null || o.PropuestaEnUtc <= limite);
                    total++;
                    var original = observacion.Original;
                    var invalida = intentos.Any(o => !EsValida(o));
                    if (invalida || intentos.Any(o => o.Propuesta != observacion.Propuesta))
                    {
                        if (intentos.Any(o => o.Propuesta == PropuestaValidacionInbound.Validar)
                            && intentos.Any(o => o.Propuesta != PropuestaValidacionInbound.Validar))
                            contradiccionesConAprobacion++;
                        Excluir(invalida ? MotivoExclusionSombra.PropuestaInvalida : MotivoExclusionSombra.PropuestasContradictorias);
                        continue;
                    }

                    // El diagnóstico de la lectura no depende de la rapidez de la revisión humana.
                    // Los reintentos con distintos motivos representan un solo caso sin atribución inequívoca.
                    if (observacion.Propuesta == PropuestaValidacionInbound.Abstenerse)
                    {
                        if (observacion.Motivo is { } motivo && Enum.IsDefined(motivo)
                            && motivo != MotivoCotejoSombra.Coincidencia && intentos.All(o => o.Motivo == motivo))
                            motivos[motivo] = motivos.GetValueOrDefault(motivo) + 1;
                        else
                            sinMotivoUnico++;
                    }

                    var decisiones = finales[original]
                        .Where(v => limite is null || v.MaterializadoEnUtc <= limite).Take(2).ToArray();
                    if (decisiones.Length == 0)
                    {
                        sinFinal++;
                        if (observacion.Propuesta == PropuestaValidacionInbound.Validar)
                            pendientesDeValidar++;
                        continue;
                    }
                    var decision = decisiones[0];
                    var identidadPdf = (original.TenantOrigenId, original.HuellaOriginalSha256);
                    var expuesta = observacion.OcultaAlGestorCae
                        && (visibles.TryGetValue(identidadPdf, out var visibleDesde) && visibleDesde <= decision.RegistradoEnUtc
                            || exportables.TryGetValue(identidadPdf, out var exportableDesde) && exportableDesde <= decision.RegistradoEnUtc);
                    MotivoExclusionSombra? exclusion = decisiones.Length != 1 ? MotivoExclusionSombra.VariosVeredictos
                        : decision.RegistradoEnUtc <= observacion.PropuestaEnUtc ? MotivoExclusionSombra.PropuestaTardia
                        : decision.Via is not (ViaVeredictoInbound.Manual or ViaVeredictoInbound.Lote) ? MotivoExclusionSombra.ViaDesconocida
                        : expuesta ? MotivoExclusionSombra.ExposicionPrevia
                        : CriterioOficial(observacion.Metodo) is { } criterio && (decision.CriterioOficial != criterio || criterios[original]
                            .Where(o => o.PropuestaEnUtc < decision.RegistradoEnUtc)
                            .Any(o => o.Clave != criterio)) ? MotivoExclusionSombra.CriterioOficialAmbiguo
                        : null;
                    if (exclusion is { } causaExclusion)
                    {
                        Excluir(causaExclusion);
                        if (observacion.Propuesta == PropuestaValidacionInbound.Validar)
                            aprobacionesNoComparables++;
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
                    var via = porVia.GetValueOrDefault(decision.Via) ?? new RevisionHumanaSombra(0, 0, 0, 0, 0, 0);
                    var proponeValidar = observacion.Propuesta == PropuestaValidacionInbound.Validar;
                    var seAbstiene = observacion.Propuesta == PropuestaValidacionInbound.Abstenerse;
                    porVia[decision.Via] = new(via.Decisiones + 1, via.Abstenciones + (seAbstiene ? 1 : 0),
                        via.ValidadosPorPersona + (real == PropuestaValidacionInbound.Validar ? 1 : 0),
                        via.AprobacionesConfirmadas + (proponeValidar && real == PropuestaValidacionInbound.Validar ? 1 : 0),
                        via.AprobacionesRechazadas + (proponeValidar && real == PropuestaValidacionInbound.Rechazar ? 1 : 0),
                        via.AprobacionesIncompletas + (proponeValidar && real == PropuestaValidacionInbound.Incompleto ? 1 : 0));
                    if (seAbstiene)
                        continue;

                    demoras.Add((decision.RegistradoEnUtc - observacion.PropuestaEnUtc).Ticks);
                    if (real == observacion.Propuesta)
                        aciertos++;
                    if (observacion.Propuesta == PropuestaValidacionInbound.Validar)
                    {
                        var huella = original.HuellaOriginalSha256!;
                        var previo = originales.GetValueOrDefault(huella);
                        originales[huella] = (previo.Confirmada || real == PropuestaValidacionInbound.Validar,
                            previo.Discrepancia || real != PropuestaValidacionInbound.Validar);
                        if (decision.Tipo == TipoVeredictoInbound.Rechazado && decision.CausaRechazo is { } causa)
                            causas[causa] = causas.GetValueOrDefault(causa) + 1;
                    }
                    switch (observacion.Propuesta, real)
                    {
                        case (PropuestaValidacionInbound.Rechazar, PropuestaValidacionInbound.Validar): falsosRechazos++; break;
                        case (PropuestaValidacionInbound.Rechazar, PropuestaValidacionInbound.Rechazar): rechazosConfirmados++; break;
                        case (PropuestaValidacionInbound.Rechazar, PropuestaValidacionInbound.Incompleto): rechazosIncompletos++; break;
                        case (PropuestaValidacionInbound.Incompleto, PropuestaValidacionInbound.Validar): falsosIncompletos++; break;
                        case (PropuestaValidacionInbound.Incompleto, PropuestaValidacionInbound.Incompleto): incompletosConfirmados++; break;
                        case (PropuestaValidacionInbound.Incompleto, PropuestaValidacionInbound.Rechazar): incompletosRechazados++; break;
                    }
                }

                demoras.Sort();
                var n = demoras.Count;
                var resultado = new ResultadoSombraInbound(grupo.Key.TipoDocumentoId, grupo.Key.Metodo, grupo.Key.OcultaAlGestorCae,
                    total, sinFinal, exclusiones.Values.Sum(), porVia.Values.Sum(v => v.Abstenciones), aciertos,
                    porVia.Values.Sum(v => v.AprobacionesConfirmadas), porVia.Values.Sum(v => v.AprobacionesRechazadas),
                    porVia.Values.Sum(v => v.AprobacionesIncompletas),
                    falsosRechazos, falsosIncompletos)
                {
                    NoComparablesPorMotivo = exclusiones,
                    Seguimiento = seguimiento,
                    SinSeguimientoCompleto = sinSeguimiento,
                    RevisionPorVia = porVia.AsReadOnly(),
                    CasosConAprobacionContradictoria = contradiccionesConAprobacion,
                    AprobacionesSinVeredictoDefinitivo = pendientesDeValidar,
                    AbstencionesPorMotivo = motivos.AsReadOnly(),
                    AbstencionesSinMotivoUnico = sinMotivoUnico,
                    MedianaHastaVeredicto = n == 0 ? null : TimeSpan.FromTicks((demoras[(n - 1) / 2] + demoras[n / 2]) / 2),
                    Percentil90HastaVeredicto = n == 0 ? null : TimeSpan.FromTicks(demoras[n - 1 - n / 10]),
                    AprobacionesNoComparables = aprobacionesNoComparables,
                    RechazosConfirmados = rechazosConfirmados,
                    RechazosMarcadosIncompletos = rechazosIncompletos,
                    IncompletosConfirmados = incompletosConfirmados,
                    IncompletosRechazados = incompletosRechazados,
                    OriginalesDistintosConAprobacionEvaluada = originales.Count,
                    OriginalesConAprobacionesConfirmadasSinDiscrepancias = originales.Values.Count(o => !o.Discrepancia),
                    OriginalesConDecisionesMixtas = originales.Values.Count(o => o.Confirmada && o.Discrepancia),
                    CausasDeAprobacionesNoConfirmadas = causas.AsReadOnly()
                };
                contarOriginales?.Invoke(resultado, originales.Keys);
                return resultado;
            }).ToArray();
    }

    private static string? CriterioOficial(MetodoValidacionInbound metodo) =>
        metodo.VersionReglas?.Split('/') is ["experimental-sello-2" or "emisor-confirmado-2", var perfil, var mes, var huella]
            ? $"{perfil}/{mes}/{huella}" : null;

    private static bool EsValida(ObservacionValidacionInbound o) =>
        o.PropuestaEnUtc.Kind == DateTimeKind.Utc && o.PropuestaEnUtc != default
        && Enum.IsDefined(o.Propuesta) && EvidenciaInbound.EsHuellaSha256(o.Original.HuellaOriginalSha256)
        && o.Original.ContratoAccesoId != Guid.Empty && o.Original.TipoDocumentoId != Guid.Empty
        && o.Original.TenantOrigenId != Guid.Empty && o.Original.DocumentoOrigenId != Guid.Empty
        && !string.IsNullOrWhiteSpace(o.Metodo.VersionReglas)
        && ((o.Metodo.Modelo is null && o.Metodo.VersionPrompt is null)
            || (!string.IsNullOrWhiteSpace(o.Metodo.Modelo) && !string.IsNullOrWhiteSpace(o.Metodo.VersionPrompt)));
}
