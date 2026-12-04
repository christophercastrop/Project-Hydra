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
/// Un requisito que bloquea, con su nombre, su tolerancia efectiva (R-6), si su tipo revela salud y el Cliente empresarial de
/// la plantilla de exigencias de la que viene (nulo si viene de la plantilla del Centro): con él,
/// <see cref="ValoradorRequisitoInbound.DelContrato"/> decide a qué contratos alcanza.
/// </summary>
internal sealed record RequisitoExigido(
    RequisitoPlantilla Requisito, string Nombre, int ToleranciaDias, bool RevelaSalud, Guid? ClienteEmpresarialId);

/// <summary>El mejor resultado de un requisito para un sujeto. <see cref="ContratoAjenoId"/> lo rellena un «No apto» de otro contrato.</summary>
internal sealed record ResultadoRequisito(
    EstadoAptitudInbound Estado, CausaNoAptitudInbound? Causa, DateOnly? Vencimiento, Guid? ContratoAjenoId = null);

/// <summary>El resultado de evaluar un requisito exigido a un sujeto (la Empresa contratista o un Trabajador).</summary>
internal sealed record RequisitoValorado(
    string Nombre, SujetoDelRequisitoInbound Sujeto, ResultadoRequisito Resultado, bool RevelaSalud, bool HayRechazada);

/// <summary>
/// La única definición de «un requisito está al día» de Inbound: qué requisitos bloquean en un Centro, y el valor de cada uno con
/// las evidencias Aceptadas del sujeto. La comparten <see cref="EvaluadorAptitudInbound"/> («Aptos hoy» y la portería) y el informe
/// de cumplimiento, de modo que ninguno tiene un segundo criterio. Se extrajo del Evaluador sin cambiar ninguna regla (IN-53a);
/// después, IN-44 (parte 2c1) le añadió la regla de qué contratos cuentan por participación, y CA-1 la de que las exigencias de
/// un Cliente empresarial solo alcanzan a sus contratos de acceso (<see cref="DelContrato"/>). El informe todavía no separa el
/// recuento por Tenant TEC (#116).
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
    /// Los requisitos que bloquean en el Centro para esos contratos, con su tipo, tolerancia efectiva y marca de salud: los de la
    /// plantilla del Centro y los de las exigencias de todos los Clientes empresariales de esos contratos, en una sola consulta.
    /// No se aplican tal cual a un contrato: cada uno pasa antes por <see cref="DelContrato"/>.
    /// </summary>
    public static async Task<List<RequisitoExigido>> ExigidosAsync(
        IPlantillasRequisitosQueryContext plantillasContext, ITiposDocumentoQueryContext tiposContext, Guid centroId,
        IReadOnlyList<ContratoAcceso> contratos, CancellationToken cancellationToken)
    {
        var requisitos = await RequisitosQueBloqueanAsync(plantillasContext, centroId, contratos, cancellationToken);
        var tipoIds = requisitos.Select(r => r.Requisito.TipoDocumentoId).Distinct().ToList();
        var tipos = tipoIds.Count == 0
            ? new Dictionary<Guid, TipoDocumento>()
            : await tiposContext.TiposDocumento.AsNoTracking().Where(t => tipoIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, cancellationToken);

        return requisitos
            .Select(x =>
            {
                var r = x.Requisito;
                tipos.TryGetValue(r.TipoDocumentoId, out var tipo);
                // Un tipo que no se encuentra se trata como si revelara salud: falla cerrado.
                return new RequisitoExigido(
                    r, tipo?.Nombre ?? "Requisito sin nombre", tipo is null ? 0 : r.ToleranciaEfectiva(tipo), tipo?.RevelaSalud ?? true,
                    x.ClienteEmpresarialId);
            })
            .OrderBy(x => x.Nombre, StringComparer.CurrentCultureIgnoreCase).ThenBy(x => x.Requisito.Id)
            .ToList();
    }

    /// <summary>
    /// Los requisitos de <see cref="ExigidosAsync"/> que alcanzan a un contrato de acceso (CA-1): los de la plantilla del Centro y
    /// solo las exigencias del Cliente empresarial de ese contrato. Las de otro Cliente empresarial con contrato en el mismo
    /// Centro no lo alcanzan. La aplican igual «Aptos hoy», la portería y el informe de cumplimiento, para que no diverjan.
    /// </summary>
    public static List<RequisitoExigido> DelContrato(IReadOnlyList<RequisitoExigido> exigidos, ContratoAcceso contrato) =>
        exigidos.Where(x => x.ClienteEmpresarialId is null || x.ClienteEmpresarialId == contrato.ClienteEmpresarialId).ToList();

    /// <summary>
    /// Cada requisito que bloquea lleva el Cliente empresarial de la plantilla de exigencias de la que viene, o nulo si viene de
    /// la plantilla del Centro.
    /// </summary>
    private static async Task<IReadOnlyList<(RequisitoPlantilla Requisito, Guid? ClienteEmpresarialId)>> RequisitosQueBloqueanAsync(
        IPlantillasRequisitosQueryContext plantillasContext, Guid centroId, IReadOnlyList<ContratoAcceso> contratos,
        CancellationToken cancellationToken)
    {
        var clientesEmpresariales = contratos.Select(c => c.ClienteEmpresarialId).Distinct().ToList();
        var plantillas = await plantillasContext.PlantillasRequisitos
            .Where(p => p.Activa
                && (p.Tipo == TipoPlantillaRequisitos.DeCentro && p.CentroId == centroId
                    || p.Tipo == TipoPlantillaRequisitos.ExigenciasClienteEmpresarial
                    && p.ClienteEmpresarialId != null && clientesEmpresariales.Contains(p.ClienteEmpresarialId.Value)))
            .Select(p => new { p.Id, p.Tipo, p.ClienteEmpresarialId })
            .ToListAsync(cancellationToken);
        if (plantillas.Count == 0)
            return [];

        var clientePorPlantilla = plantillas.ToDictionary(
            p => p.Id, p => p.Tipo == TipoPlantillaRequisitos.ExigenciasClienteEmpresarial ? p.ClienteEmpresarialId : null);
        var plantillaIds = clientePorPlantilla.Keys.ToList();
        var requisitos = await plantillasContext.RequisitosPlantilla
            .Where(r => plantillaIds.Contains(r.PlantillaId) && r.Activo && r.BloqueaAcceso
                && r.Entidad != EntidadRequisito.VehiculoOMaquina)
            .ToListAsync(cancellationToken);
        return requisitos.Select(r => (r, clientePorPlantilla[r.PlantillaId])).ToList();
    }

    public static List<RequisitoValorado> Evaluar(
        IReadOnlyList<RequisitoExigido> exigidos, IReadOnlyList<EvidenciaInbound> delSujeto, DateOnly hoy, SujetoDelRequisitoInbound sujeto,
        IReadOnlySet<Guid>? ajenas = null) =>
        exigidos
            .Select(x =>
            {
                var delTipo = delSujeto.Where(e => e.TipoDocumentoId == x.Requisito.TipoDocumentoId).ToList();
                // Revela salud el tipo del Tenant TCE o cualquier evidencia que llegó como solo conclusión de aptitud: la marca
                // dice de qué clase es el documento, no qué concluye, así que no delata nada.
                var revelaSalud = x.RevelaSalud || delTipo.Any(e => e.SoloConclusionAptitud);
                // R-6: la tolerancia nunca se aplica a la aptitud médica, tampoco cuando lo dice la marca de la evidencia y no
                // el tipo del Tenant TCE.
                var exigido = revelaSalud ? x with { ToleranciaDias = 0 } : x;
                return new RequisitoValorado(
                    x.Nombre, sujeto,
                    MejorDe(exigido, delTipo.Where(EvidenciasInboundProyeccion.EstaAceptada).ToList(), ajenas ?? new HashSet<Guid>(), hoy),
                    revelaSalud,
                    !revelaSalud && delTipo.Any(EvidenciasInboundProyeccion.EstaRechazada));
            })
            .ToList();

    /// <summary>
    /// El mejor resultado de un requisito con las evidencias Aceptadas del sujeto, propias y «No apto» ajenos (<paramref name="ajenas"/>,
    /// los ids de estos últimos). Si los ajenos cambian el estado respecto de evaluar solo lo propio, el resultado lleva el contrato
    /// del «No apto» ajeno que lo provoca: el que bloquea y, si no hay, el de la emisión más reciente (el que fija el corte).
    /// </summary>
    private static ResultadoRequisito MejorDe(
        RequisitoExigido exigido, IReadOnlyList<EvidenciaInbound> candidatas, IReadOnlySet<Guid> ajenas, DateOnly hoy)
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

    private static ResultadoRequisito Calcular(RequisitoExigido exigido, IReadOnlyList<EvidenciaInbound> lista, DateOnly hoy)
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

    private static ResultadoRequisito Valorar(RequisitoExigido exigido, EvidenciaInbound evidencia, DateOnly hoy)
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
        if (hoy.DayNumber <= dia.DayNumber + exigido.ToleranciaDias)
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
    private static bool EsNoAptoVigente(RequisitoExigido exigido, EvidenciaInbound evidencia, DateOnly hoy) =>
        EsNoApto(evidencia)
        && (VencimientoDe(exigido.Requisito, evidencia) is not { } dia || hoy.DayNumber <= dia.DayNumber);

    public static bool EsNoApto(EvidenciaInbound evidencia) =>
        evidencia.SoloConclusionAptitud && evidencia.ConclusionAptitud == ConclusionAptitud.NoApto;

    private static DateOnly? MasTemprana(DateOnly? a, DateOnly? b) =>
        a is null ? b : b is null ? a : a < b ? a : b;
}
