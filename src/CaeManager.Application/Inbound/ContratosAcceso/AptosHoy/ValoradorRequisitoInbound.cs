using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;

/// <summary>
/// Un nivel exigido de un requisito: el requisito de una capa, su nombre, su tolerancia efectiva (R-6), si lo vuelve de salud
/// cualquier tipo que lo cubre, los tipos que lo cubren (el suyo y sus equivalencias activas) y, de ellos, los equivalentes cuya
/// evidencia no tiene tolerancia (R-6 por el tipo que acredita).
/// </summary>
internal sealed record NivelRequisitoExigido(
    RequisitoPlantilla Requisito, string Nombre, int ToleranciaDias, bool RevelaSalud, IReadOnlySet<Guid> Tipos,
    IReadOnlySet<Guid> TiposSinTolerancia);

/// <summary>
/// Lo que se exige a un sujeto de un contrato por un tipo de documento, una sola vez aunque lo pidan varias capas («Cubre N
/// niveles», B-15a). Sin <see cref="Niveles"/> es un requisito con «No aplica» vigente en todos sus niveles: no se pide, no bloquea
/// y en el informe de cumplimiento cuenta como al día (DECISION_LOG 2026-11-26, «Como cumplido»).
/// </summary>
internal sealed record RequisitoExigido(string Nombre, Guid TipoDocumentoId, IReadOnlyList<NivelRequisitoExigido> Niveles)
{
    public bool NoAplica => Niveles.Count == 0;
}

/// <summary>El mejor resultado de un requisito para un sujeto. <see cref="ContratoAjenoId"/> lo rellena un «No apto» de otro contrato.</summary>
internal sealed record ResultadoRequisito(
    EstadoAptitudInbound Estado, CausaNoAptitudInbound? Causa, DateOnly? Vencimiento, Guid? ContratoAjenoId = null);

/// <summary>
/// El resultado de evaluar un requisito exigido a un sujeto (la Empresa contratista o un Trabajador). Con <see cref="NoAplica"/>,
/// el requisito tiene «No aplica» vigente en todos sus niveles y el resultado es Apto sin fecha: no bloquea la aptitud y el
/// informe lo cuenta al día.
/// </summary>
internal sealed record RequisitoValorado(
    string Nombre, SujetoDelRequisitoInbound Sujeto, ResultadoRequisito Resultado, bool RevelaSalud, bool HayRechazada,
    bool NoAplica = false);

/// <summary>
/// Lo que bloquea en un Centro para unos contratos: las capas que los alcanzan, sus «No aplica» y las equivalencias de esos
/// requisitos, con los tipos de documento ya leídos. <see cref="De"/> lo resuelve por contrato y sujeto con
/// <see cref="ResolucionRequisitosPorCapas"/>; no lee nada más.
/// </summary>
internal sealed class ExigenciasDelCentro(
    IReadOnlyList<RequisitoEnCapa> capas, IReadOnlyList<ExcepcionRequisito> excepciones,
    IReadOnlyList<EquivalenciaDocumental> equivalencias, IReadOnlyDictionary<Guid, TipoDocumento> tipos, DateOnly hoy)
{
    public static ExigenciasDelCentro Ninguna(DateOnly hoy) => new([], [], [], new Dictionary<Guid, TipoDocumento>(), hoy);

    /// <summary>
    /// Lo que se exige a un sujeto de un contrato: un requisito por tipo de documento, con un nivel por capa que lo pide, y también
    /// los que un «No aplica» vigente deja sin ningún nivel (<see cref="RequisitoExigido.NoAplica"/>). El modelo de contratación
    /// del Trabajador no se conoce en el Tenant TCE (vive en el Tenant TEC y la evidencia no lo trae): se pasa nulo y se pide
    /// todo, que falla cerrado. Ordenados por nombre y, a igualdad, por tipo.
    /// </summary>
    public IReadOnlyList<RequisitoExigido> De(ContratoAcceso contrato, EntidadRequisito entidad, Guid? sujetoId) =>
        ResolucionRequisitosPorCapas.ResolverConNoAplica(capas, contrato.Id, excepciones, equivalencias, entidad, sujetoId, null, hoy)
            .Select(r =>
            {
                tipos.TryGetValue(r.TipoDocumentoId, out var tipo);
                var nombre = tipo?.Nombre ?? "Requisito sin nombre";
                var niveles = r.Niveles
                    .Select(n => new NivelRequisitoExigido(
                        n.Requisito, nombre, tipo is null ? 0 : n.Requisito.ToleranciaEfectiva(tipo),
                        // Un tipo que no se encuentra se trata como si revelara salud: falla cerrado. Revela salud también si lo
                        // revela cualquier tipo que cubre el nivel.
                        n.TiposQueLoCubren.Any(id => !tipos.TryGetValue(id, out var cubre) || cubre.RevelaSalud),
                        n.TiposQueLoCubren,
                        // R-6 se decide por el tipo que acredita: la evidencia de un tipo equivalente que no admite tolerancia (o
                        // que no se encuentra) no la tiene, aunque la admita el tipo propio del requisito.
                        n.TiposQueLoCubren
                            .Where(id => id != r.TipoDocumentoId
                                         && (!tipos.TryGetValue(id, out var cubre) || !ReglaToleranciaRequisito.AdmiteTolerancia(cubre)))
                            .ToHashSet()))
                    .ToList();
                return new RequisitoExigido(nombre, r.TipoDocumentoId, niveles);
            })
            .OrderBy(x => x.Nombre, StringComparer.CurrentCultureIgnoreCase).ThenBy(x => x.TipoDocumentoId)
            .ToList();
}

/// <summary>
/// La única definición de «un requisito está al día» de Inbound: qué requisitos bloquean en un Centro, resueltos por capas
/// (B-15a: «Cubre N niveles», «No aplica» y equivalencias), y el valor de cada uno con las evidencias Aceptadas del sujeto. La
/// comparten <see cref="EvaluadorAptitudInbound"/> («Aptos hoy» y la portería) y el informe de cumplimiento, de modo que ninguno
/// tiene un segundo criterio. Se extrajo del Evaluador sin cambiar ninguna regla (IN-53a); después, IN-44 (parte 2c1) le añadió la
/// regla de qué contratos cuentan por participación, y B-15a la resolución por capas. El informe todavía no separa el recuento
/// por Tenant TEC (#116).
/// No autoriza nada: quien lo usa comprueba antes la capacidad y el alcance.
/// </summary>
internal static class ValoradorRequisitoInbound
{
    /// <summary>
    /// Los contratos de acceso que cuentan en el Centro hoy, del más reciente al más antiguo, con sus participaciones cargadas:
    /// Activos y vigentes, con alguna participación vigente y vinculada con su Tenant TEC (IN-44, parte 2c1; DECISION_LOG
    /// 2026-12-02, D1 y D3). El que no tiene ninguna (retiradas, anuladas, sin empezar o sin vincular) pasa a los que no
    /// cuentan: de él no sale ninguna fila ni ninguna acreditación positiva.
    /// </summary>
    public static async Task<List<ContratoAcceso>> ContratosQueCuentanAsync(
        IContratosAccesoQueryContext contratosContext, Guid centroId, DateOnly hoy, CancellationToken cancellationToken)
    {
        var activosYVigentes = await contratosContext.ContratosAcceso.AsNoTracking()
            .Include(c => c.Participaciones)
            .Where(c => c.CentroId == centroId && c.Estado == EstadoContratoAcceso.Activo)
            .Where(ContratoAcceso.EstaVigenteEn(hoy))
            .OrderByDescending(c => c.FechaInicio).ThenBy(c => c.Id)
            .ToListAsync(cancellationToken);
        return activosYVigentes
            .Where(c => c.Participaciones.Any(p => p.TenantContratistaId is not null && p.VigenteEn(hoy)))
            .ToList();
    }

    /// <summary>
    /// Los «No apto» Aceptados del Centro por Trabajador: los de los contratos que cuentan (<paramref name="evidencias"/>) y los de
    /// los que no (Suspendido, Finalizado, Cancelado, no vigentes), solo de los que <paramref name="visible"/> deja ver. Decisión
    /// del 2026-11-17 (P3, ronda 7), sin cambios: ver el handler de «Aptos hoy».
    /// </summary>
    public static async Task<ILookup<Guid, EvidenciaInbound>> NoAptosDelCentroAsync(
        IContratosAccesoQueryContext contratosContext, IEvidenciasInboundQueryContext evidenciasContext, Guid centroId,
        IReadOnlyList<ContratoAcceso> candidatos, IReadOnlyList<EvidenciaInbound> evidencias, Guid? trabajadorId,
        Func<ContratoAcceso, Task<bool>> visible, CancellationToken cancellationToken)
    {
        var candidatoIds = candidatos.Select(c => c.Id).ToList();
        var noCuentan = await contratosContext.ContratosAcceso.AsNoTracking()
            .Where(c => c.CentroId == centroId && !candidatoIds.Contains(c.Id))
            .ToListAsync(cancellationToken);
        var otrosIds = new List<Guid>();
        foreach (var contrato in noCuentan)
        {
            if (await visible(contrato))
                otrosIds.Add(contrato.Id);
        }

        var evidenciasDeOtros = otrosIds.Count == 0
            ? []
            : await evidenciasContext.EvidenciasInbound.AsNoTracking()
                .Where(e => otrosIds.Contains(e.ContratoAccesoId) && e.SoloConclusionAptitud && e.TrabajadorOrigenId != null
                    && (trabajadorId == null || e.TrabajadorOrigenId == trabajadorId))
                .ToListAsync(cancellationToken);
        return evidencias.Concat(evidenciasDeOtros)
            .Where(e => e.TrabajadorOrigenId is not null && EsNoApto(e) && EvidenciasInboundProyeccion.EstaAceptada(e))
            .ToLookup(e => e.TrabajadorOrigenId!.Value);
    }

    /// <summary>
    /// Lo que bloquea en el Centro para esos contratos (B-15a): las capas que hoy los alcanzan (la plantilla del Centro y las
    /// exigencias de su Cliente empresarial), los «No aplica» de esos contratos y las equivalencias activas de esos requisitos,
    /// con sus tipos de documento. Solo cuentan los niveles que bloquean: uno que no bloquea no cambia la aptitud aunque falte, y
    /// tampoco cuenta en el informe. Las capas de Actividad y de riesgos esperan al esquema que une el contrato con ellas (B-15b).
    /// </summary>
    public static async Task<ExigenciasDelCentro> ExigidosAsync(
        IPlantillasRequisitosQueryContext plantillasContext, ITiposDocumentoQueryContext tiposContext, Guid centroId,
        IReadOnlyList<ContratoAcceso> contratos, DateOnly hoy, CancellationToken cancellationToken)
    {
        var capas = await CapasQueBloqueanAsync(plantillasContext, centroId, contratos, cancellationToken);
        if (capas.Count == 0)
            return ExigenciasDelCentro.Ninguna(hoy);

        var contratoIds = contratos.Select(c => c.Id).ToList();
        var requisitoIds = capas.Select(c => c.Requisito.Id).ToList();
        var excepciones = await plantillasContext.ExcepcionesRequisito.AsNoTracking()
            .Where(e => contratoIds.Contains(e.ContratoAccesoId) && requisitoIds.Contains(e.RequisitoId))
            .ToListAsync(cancellationToken);
        var equivalencias = await plantillasContext.EquivalenciasDocumentales.AsNoTracking()
            .Where(e => e.Activa && requisitoIds.Contains(e.RequisitoId))
            .ToListAsync(cancellationToken);
        var tipoIds = capas.Select(c => c.Requisito.TipoDocumentoId).Concat(equivalencias.Select(e => e.TipoDocumentoId)).Distinct().ToList();
        var tipos = await tiposContext.TiposDocumento.AsNoTracking().Where(t => tipoIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, cancellationToken);
        return new ExigenciasDelCentro(capas, excepciones, equivalencias, tipos, hoy);
    }

    private static async Task<IReadOnlyList<RequisitoEnCapa>> CapasQueBloqueanAsync(
        IPlantillasRequisitosQueryContext plantillasContext, Guid centroId, IReadOnlyList<ContratoAcceso> contratos,
        CancellationToken cancellationToken)
    {
        var clientesEmpresariales = contratos.Select(c => c.ClienteEmpresarialId).Distinct().ToList();
        var plantillas = await plantillasContext.PlantillasRequisitos
            .Where(p => p.Activa
                && (p.Tipo == TipoPlantillaRequisitos.DeCentro && p.CentroId == centroId
                    || p.Tipo == TipoPlantillaRequisitos.ExigenciasClienteEmpresarial
                    && p.ClienteEmpresarialId != null && clientesEmpresariales.Contains(p.ClienteEmpresarialId.Value)))
            .Select(p => new { p.Id, p.Tipo })
            .ToListAsync(cancellationToken);
        if (plantillas.Count == 0)
            return [];

        var capaPorPlantilla = plantillas.ToDictionary(p => p.Id, p => p.Tipo);
        var plantillaIds = capaPorPlantilla.Keys.ToList();
        var requisitos = await plantillasContext.RequisitosPlantilla
            .Where(r => plantillaIds.Contains(r.PlantillaId) && r.Activo && r.BloqueaAcceso
                && r.Entidad != EntidadRequisito.VehiculoOMaquina)
            .ToListAsync(cancellationToken);
        return requisitos.Select(r => new RequisitoEnCapa(r, capaPorPlantilla[r.PlantillaId])).ToList();
    }

    /// <summary>
    /// Evalúa cada requisito exigido con todos sus niveles y se queda con el peor («Cubre N niveles»: un solo documento, cada
    /// nivel cumplido con su propia vigencia y tolerancia, DECISION_LOG 2026-11-14; manda el más exigente, Q13). Un nivel acepta
    /// las evidencias de su tipo y de sus equivalencias. Un requisito sin niveles («No aplica» en todos) sale Apto, sin fecha y
    /// marcado <see cref="RequisitoValorado.NoAplica"/>, también ante un «No apto» ajeno de su tipo (Q12).
    /// </summary>
    public static List<RequisitoValorado> Evaluar(
        IReadOnlyList<RequisitoExigido> exigidos, IReadOnlyList<EvidenciaInbound> delSujeto, DateOnly hoy, SujetoDelRequisitoInbound sujeto,
        IReadOnlySet<Guid>? ajenas = null) =>
        exigidos
            .Select(efectivo =>
            {
                if (efectivo.NoAplica)
                {
                    return new RequisitoValorado(
                        efectivo.Nombre, sujeto, new ResultadoRequisito(EstadoAptitudInbound.Apto, null, null), RevelaSalud: false,
                        HayRechazada: false, NoAplica: true);
                }

                // Revela salud si lo revela el tipo de cualquier nivel (propio o equivalente) o cualquier evidencia que llegó como
                // solo conclusión de aptitud: la marca dice de qué clase es el documento, no qué concluye, así que no delata nada.
                // Se decide para el requisito entero, antes de evaluar: un nivel que no es de salud no puede dejarlo en tolerancia
                // ni sacarle una fecha.
                var revelaSalud = efectivo.Niveles.Any(x =>
                    x.RevelaSalud || delSujeto.Any(e => e.SoloConclusionAptitud && x.Tipos.Contains(e.TipoDocumentoId)));
                var porNivel = efectivo.Niveles
                    .Select(x =>
                    {
                        var delTipo = delSujeto.Where(e => x.Tipos.Contains(e.TipoDocumentoId)).ToList();
                        // R-6: la tolerancia nunca se aplica a la aptitud médica, tampoco cuando lo dice la marca de la evidencia y
                        // no el tipo del Tenant TCE.
                        var exigido = revelaSalud ? x with { ToleranciaDias = 0 } : x;
                        var resultado = MejorDe(
                            exigido, delTipo.Where(EvidenciasInboundProyeccion.EstaAceptada).ToList(), ajenas ?? new HashSet<Guid>(), hoy);
                        return (Resultado: resultado, HayRechazada: delTipo.Any(EvidenciasInboundProyeccion.EstaRechazada));
                    })
                    .ToList();
                // El peor nivel; a igualdad, el que vence antes.
                var peor = porNivel
                    .OrderByDescending(n => Rango(n.Resultado))
                    .ThenBy(n => n.Resultado.Vencimiento ?? DateOnly.MaxValue)
                    .First().Resultado;
                // El estado procede de un «No apto» ajeno solo si todos los niveles que lo fijan lo deben a uno ajeno: si otro
                // nivel ya lo deja igual por lo propio, procede de lo propio (la misma regla que entre requisitos en la aptitud).
                if (peor.ContratoAjenoId is not null
                    && porNivel.Any(n => n.Resultado.Estado == peor.Estado && n.Resultado.ContratoAjenoId is null))
                    peor = peor with { ContratoAjenoId = null };
                return new RequisitoValorado(efectivo.Nombre, sujeto, peor, revelaSalud, !revelaSalud && porNivel.Any(n => n.HayRechazada));
            })
            .ToList();

    /// <summary>
    /// El mejor resultado de un requisito con las evidencias Aceptadas del sujeto, propias y «No apto» ajenos (<paramref name="ajenas"/>,
    /// los ids de estos últimos). Si los ajenos cambian el estado respecto de evaluar solo lo propio, el resultado lleva el contrato
    /// del «No apto» ajeno que lo provoca: el que bloquea y, si no hay, el de la emisión más reciente (el que fija el corte).
    /// </summary>
    private static ResultadoRequisito MejorDe(
        NivelRequisitoExigido exigido, IReadOnlyList<EvidenciaInbound> candidatas, IReadOnlySet<Guid> ajenas, DateOnly hoy)
    {
        var conAjenas = Calcular(exigido, candidatas, hoy);
        var delTipoAjenas = candidatas.Where(e => ajenas.Contains(e.Id)).ToList();
        if (delTipoAjenas.Count == 0)
            return conAjenas;

        var soloPropias = Calcular(exigido, candidatas.Where(e => !ajenas.Contains(e.Id)).ToList(), hoy);
        if (soloPropias.Estado == conAjenas.Estado)
            return conAjenas;

        // El que bloquea (vigente) y, si ninguno bloquea, el que fija el corte (el de emisión más reciente); a igualdad, el de menor Id.
        var bloqueantes = delTipoAjenas.Where(e => EsNoAptoVigente(exigido, e, hoy)).ToList();
        var entre = bloqueantes.Count > 0 ? bloqueantes : delTipoAjenas;
        var emisionMasReciente = entre.Max(e => e.FechaEmision);
        var provoca = entre.Where(e => e.FechaEmision == emisionMasReciente).OrderBy(e => e.Id).First();
        return conAjenas with { ContratoAjenoId = provoca.ContratoAccesoId };
    }

    private static ResultadoRequisito Calcular(NivelRequisitoExigido exigido, IReadOnlyList<EvidenciaInbound> lista, DateOnly hoy)
    {
        if (lista.Count == 0)
            return new ResultadoRequisito(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.SinDocumentoValidado, null);

        // Decisión del 2026-11-17 (P3, punto 2): un «No apto» transcrito, Aceptado y vigente bloquea siempre al Trabajador, aunque
        // haya otra evidencia mejor del mismo tipo (un apto anterior o posterior). Si ya caducó, deja de bloquear y compite como
        // cualquier otra evidencia (sin acreditar nada).
        if (lista.Any(e => EsNoAptoVigente(exigido, e, hoy)))
            return new ResultadoRequisito(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.NoAcreditado, null);

        // Lectura que falla cerrado de la misma regla (decisión del 2026-11-17, P3, revisión, punto 1): con un «No apto»
        // Aceptado, vigente o ya caducado, solo acredita un apto emitido después de él. Un apto anterior, o emitido el mismo día,
        // no revive cuando el «No apto» caduca. La vigencia del «No apto» no cambia (D4, sin tolerancia).
        var noAptos = lista.Where(EsNoApto).ToList();
        if (noAptos.Count > 0)
        {
            var corte = noAptos.Max(e => e.FechaEmision);
            lista = lista.Where(e => EsNoApto(e) || e.FechaEmision > corte).ToList();
        }

        var resultados = lista.Select(e => Valorar(exigido, e, hoy)).ToList();

        return resultados
            .OrderBy(r => Rango(r))
            .ThenByDescending(r => r.Vencimiento ?? DateOnly.MaxValue)
            .First();
    }

    private static int Rango(ResultadoRequisito r) => r.Estado switch
    {
        EstadoAptitudInbound.Apto => 0,
        EstadoAptitudInbound.EnTolerancia => 1,
        _ => r.Causa switch
        {
            CausaNoAptitudInbound.Vencido => 2,
            CausaNoAptitudInbound.SinFechaDeVencimiento => 3,
            _ => 4,
        },
    };

    private static ResultadoRequisito Valorar(NivelRequisitoExigido exigido, EvidenciaInbound evidencia, DateOnly hoy)
    {
        // Una conclusión «No apto» transcrita no acredita nada, aunque la evidencia esté Aceptada y en plazo: solo se sabe
        // que no acredita, no por qué.
        if (evidencia.SoloConclusionAptitud && evidencia.ConclusionAptitud == ConclusionAptitud.NoApto)
            return new ResultadoRequisito(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.NoAcreditado, null);

        var requisito = exigido.Requisito;
        var vencimiento = VencimientoDe(requisito, evidencia);
        if (vencimiento is not { } dia)
        {
            return requisito.ModoVigencia == ModoVigenciaRequisito.SinVencimiento
                ? new ResultadoRequisito(EstadoAptitudInbound.Apto, null, null)
                : new ResultadoRequisito(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.SinFechaDeVencimiento, null);
        }

        if (hoy.DayNumber <= dia.DayNumber)
            return new ResultadoRequisito(EstadoAptitudInbound.Apto, null, dia);
        var tolerancia = exigido.TiposSinTolerancia.Contains(evidencia.TipoDocumentoId) ? 0 : exigido.ToleranciaDias;
        if (hoy.DayNumber <= dia.DayNumber + tolerancia)
            return new ResultadoRequisito(EstadoAptitudInbound.EnTolerancia, null, dia);
        return new ResultadoRequisito(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.Vencido, dia);
    }

    /// <summary>
    /// El vencimiento de la evidencia para el requisito (D4, sin cambios): con «Fija N meses», la fecha más temprana entre la
    /// emisión más N meses y la del documento; con «Sin vencimiento» o «Lo pone el documento», la del documento si la trae.
    /// </summary>
    private static DateOnly? VencimientoDe(RequisitoPlantilla requisito, EvidenciaInbound evidencia) =>
        requisito.ModoVigencia switch
        {
            ModoVigenciaRequisito.Fija => MasTemprana(
                requisito.VigenciaMeses is { } meses ? evidencia.FechaEmision.AddMonths(meses) : null, evidencia.FechaVencimiento),
            _ => evidencia.FechaVencimiento,
        };

    /// <summary>
    /// Una conclusión «No apto» transcrita sigue vigente hasta su vencimiento, sin tolerancia (R-6). Sin fecha que la caduque
    /// (el requisito no la fija y el documento no la trae) se da por vigente: falla cerrado.
    /// </summary>
    private static bool EsNoAptoVigente(NivelRequisitoExigido exigido, EvidenciaInbound evidencia, DateOnly hoy) =>
        EsNoApto(evidencia)
        && (VencimientoDe(exigido.Requisito, evidencia) is not { } dia || hoy.DayNumber <= dia.DayNumber);

    public static bool EsNoApto(EvidenciaInbound evidencia) =>
        evidencia.SoloConclusionAptitud && evidencia.ConclusionAptitud == ConclusionAptitud.NoApto;

    private static DateOnly? MasTemprana(DateOnly? a, DateOnly? b) =>
        a is null ? b : b is null ? a : a < b ? a : b;
}
