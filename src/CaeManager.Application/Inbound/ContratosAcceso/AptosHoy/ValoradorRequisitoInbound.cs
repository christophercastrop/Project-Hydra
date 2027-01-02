using System.Linq.Expressions;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.PerfilesTrabajador;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;

/// <summary>
/// Un nivel exigido de un requisito con los valores de ese contrato (B-15b): sus vigencias (una, salvo en un N1 que un «Modificar»
/// endurece), su nombre, su tolerancia efectiva (R-6 sobre el tipo de hoy), si lo vuelve de salud cualquier tipo que lo cubre, los
/// tipos que lo acreditan (el suyo y las equivalencias activas sin tipos archivados) y los equivalentes sin tolerancia (R-6).
/// Si se archiva cualquiera de los dos tipos, la equivalencia activa solo cuenta para un «No apto» vigente.
/// </summary>
internal sealed record NivelRequisitoExigido(
    IReadOnlyList<VigenciaNivel> Vigencias, string Nombre, int ToleranciaDias, bool RevelaSalud, IReadOnlySet<Guid> Tipos,
    IReadOnlySet<Guid> TiposSinTolerancia, IReadOnlySet<Guid>? TiposSoloBloqueo = null)
{
    internal Guid? RequisitoId { get; init; }
    internal CoberturasRevalidacionInbound? Revalidaciones { get; init; }

    /// <summary>El corte de <see cref="NivelExigido.AceptadaDesdeUtc"/>. Obligatorio: quien construye el nivel lo decide.</summary>
    internal required DateTime? AceptadaDesdeUtc { get; init; }
    internal ILookup<Guid, ValidacionMaterializadaInbound>? ValidacionesMaterializadas { get; init; }

    /// <summary>
    /// Si se aceptó cuando el nivel no pedía todavía su documento específico (CA-16). Un «No apto» no se descarta: solo bloquea.
    /// Una exigencia concurrente puede hacerse visible después de materializar el veredicto. Para la aceptación inicial cuenta
    /// cuándo se decidió. Una nueva validación de la evidencia tras un rechazo tiene su propia fecha.
    /// </summary>
    internal bool AceptadaAntesDePedirla(IEvidenciaValorable evidencia)
    {
        if (AceptadaDesdeUtc is not { } desde || ValoradorRequisitoInbound.EsNoApto(evidencia))
            return false;

        return evidencia.ValidadaEnUtc < desde
            || ValidacionesMaterializadas?[evidencia.Id].Any(v =>
                v.MaterializadoEnUtc == evidencia.ValidadaEnUtc && v.RegistradoEnUtc < desde) == true;
    }

    internal RestriccionCobertura Restriccion(IEvidenciaValorable evidencia, Guid? participacionId) =>
        RequisitoId is { } id && Revalidaciones is not null
            ? Revalidaciones.Restriccion(id, evidencia, participacionId) : RestriccionCobertura.Ninguna;
}

/// <summary>
/// Lo que se exige a un sujeto de un contrato por un tipo de documento, una sola vez aunque lo pidan varias capas («Cubre N
/// niveles», B-15a). Sin <see cref="Niveles"/> es un requisito con «No aplica» vigente en todos sus niveles: no se pide, no bloquea
/// y en el informe de cumplimiento cuenta como al día (DECISION_LOG 2026-11-26, «Como cumplido»).
/// </summary>
internal sealed record RequisitoExigido(
    string Nombre, Guid TipoDocumentoId, IReadOnlyList<NivelRequisitoExigido> Niveles, bool SoloBloqueoRevelaSalud = false)
{
    public bool NoAplica => Niveles.Count == 0;

    /// <summary>
    /// Si lo que se pide es el certificado de aptitud: lo dice la marca <see cref="TipoDocumento.SoloConclusionAptitud"/> del tipo
    /// propio del requisito, no un nombre libre, un equivalente ni una evidencia. Por eso no depende de la causa.
    /// </summary>
    internal bool EsReconocimientoMedico { get; init; }

    // En una serie de días, hasta la desaparición de un bloqueo podría revelar una fecha de salud.
    public bool ReservadoEnPrevision(IReadOnlyList<IEvidenciaValorable> delSujeto) =>
        SoloBloqueoRevelaSalud || Niveles.Any(n => n.RevelaSalud || delSujeto.Any(e => e.SoloConclusionAptitud
            && (n.Tipos.Contains(e.TipoDocumentoId) || n.TiposSoloBloqueo?.Contains(e.TipoDocumentoId) == true)));
}

/// <summary>El mejor resultado de un requisito para un sujeto. <see cref="ContratoAjenoId"/> lo rellena un «No apto» de otro contrato.</summary>
internal sealed record ResultadoRequisito(
    EstadoAptitudInbound Estado, CausaNoAptitudInbound? Causa, DateOnly? Vencimiento, Guid? ContratoAjenoId = null)
{
    /// <summary>Lo fija un «No apto» Aceptado y vigente: es de la persona y no lo levanta otro contrato en regla.</summary>
    internal bool PorNoAptoVigente { get; init; }
}

/// <summary>
/// El resultado de evaluar un requisito exigido a un sujeto (la Empresa contratista o un Trabajador). Con <see cref="NoAplica"/>,
/// el requisito tiene «No aplica» vigente en todos sus niveles y el resultado es Apto sin fecha: no bloquea la aptitud y el
/// informe lo cuenta al día.
/// </summary>
internal sealed record RequisitoValorado(
    string Nombre, SujetoDelRequisitoInbound Sujeto, ResultadoRequisito Resultado, bool RevelaSalud, bool HayRechazada,
    bool NoAplica = false, TratamientoRequisitosReingreso? Tratamiento = null)
{
    internal IReadOnlyList<IReadOnlySet<Guid>> TiposPorNivelBloqueado { get; init; } = [];
    internal bool HayRevalidacionPendiente { get; init; }
    internal bool PorNoAptoVigente { get; init; }

    /// <inheritdoc cref="RequisitoExigido.EsReconocimientoMedico"/>
    internal bool EsReconocimientoMedico { get; init; }

    public CausaNoAptitudInbound? CausaParaMostrar =>
        !RevelaSalud && !HayRevalidacionPendiente && Resultado.Causa == CausaNoAptitudInbound.SinDocumentoValidado
            && Tratamiento is TratamientoRequisitosReingreso.Rechazar or TratamientoRequisitosReingreso.Limpiar
            ? HayRechazada || Tratamiento == TratamientoRequisitosReingreso.Rechazar
                ? CausaNoAptitudInbound.Rechazado
                : CausaNoAptitudInbound.PendienteDeSubir
            : Resultado.Causa;
}

/// <summary>
/// Lo que se exige en un Centro a unos contratos: las capas que alcanzan a cada uno, sus «No aplica», sus ajustes y las
/// equivalencias de esos requisitos, con los tipos de documento ya leídos. <see cref="De"/> lo resuelve por contrato y sujeto con
/// <see cref="ResolucionRequisitosPorCapas"/>; no lee nada más.
/// </summary>
internal sealed class ExigenciasDelCentro(
    IReadOnlyDictionary<Guid, IReadOnlyList<RequisitoEnCapa>> capasPorContrato,
    ILookup<Guid, ExcepcionRequisito> excepcionesPorContrato, ILookup<Guid, EquivalenciaDocumental> equivalenciasPorRequisito,
    ILookup<Guid, AjusteRequisitoContrato> ajustesPorContrato,
    IReadOnlyDictionary<Guid, TipoDocumento> tipos, DateOnly hoy,
    IReadOnlyDictionary<Guid, IReadOnlySet<Guid>>? soloBloqueoPorRequisito = null,
    CoberturasRevalidacionInbound? revalidaciones = null)
{
    /// <summary>El Cliente empresarial de cada contrato leído, también de los que solo aportan un «No apto».</summary>
    internal IReadOnlyDictionary<Guid, Guid> ClientePorContrato { get; init; } = new Dictionary<Guid, Guid>();
    internal IReadOnlyDictionary<(Guid Contrato, Guid Trabajador), IReadOnlyList<RequisitoEnCapa>> Individuales { get; init; }
        = new Dictionary<(Guid, Guid), IReadOnlyList<RequisitoEnCapa>>();
    internal ILookup<Guid, ValidacionMaterializadaInbound>? ValidacionesMaterializadas { get; init; }

    /// <summary>De los contratos con fin, contratado o real, su último día.</summary>
    internal IReadOnlyDictionary<Guid, DateOnly?> UltimoDiaPorContrato { get; init; } = new Dictionary<Guid, DateOnly?>();

    /// <summary>
    /// Por contrato, los requisitos que lo han alcanzado alguna vez, también los retirados y los de Actividades cerradas. Solo se
    /// lee si hay algún «No apto», para saber qué vigencia tenía cuando ya nadie lo pide.
    /// </summary>
    internal IReadOnlyDictionary<Guid, IReadOnlyList<CapaDeSiempre>> CapasDeSiempre { get; init; } =
        new Dictionary<Guid, IReadOnlyList<CapaDeSiempre>>();

    /// <summary>Por requisito de <see cref="CapasDeSiempre"/>, las equivalencias de los tipos con «No apto», activas y retiradas.</summary>
    internal ILookup<Guid, EquivalenciaDocumental> EquivalenciasDeSiempre { get; init; } =
        Enumerable.Empty<EquivalenciaDocumental>().ToLookup(e => e.RequisitoId);

    // La simulación conserva las demás capas, los ajustes y los bloqueos personales, incluidos los de otro contrato.
    internal ExigenciasDelCentro ConAltaParaPrevia(IReadOnlySet<Guid> afectados,
        IReadOnlySet<(Guid Contrato, Guid Trabajador)> porPerfil, RequisitoEnCapa alta, TipoDocumento tipo)
    {
        var capas = capasPorContrato.ToDictionary(p => p.Key, p => p.Value);
        foreach (var id in afectados)
            capas[id] = [.. (capas.GetValueOrDefault(id) ?? []), alta];
        var personales = Individuales.ToDictionary(p => p.Key, p => p.Value);
        foreach (var par in porPerfil)
            personales[par] = [.. (personales.GetValueOrDefault(par) ?? []), alta];
        var catalogo = tipos.ToDictionary(p => p.Key, p => p.Value);
        catalogo.Add(tipo.Id, tipo);
        return new ExigenciasDelCentro(capas, excepcionesPorContrato, equivalenciasPorRequisito,
            ajustesPorContrato, catalogo, hoy, soloBloqueoPorRequisito, revalidaciones)
        {
            Individuales = personales,
            ValidacionesMaterializadas = this.ValidacionesMaterializadas,
            ClientePorContrato = this.ClientePorContrato,
            UltimoDiaPorContrato = this.UltimoDiaPorContrato,
            CapasDeSiempre = this.CapasDeSiempre,
            EquivalenciasDeSiempre = this.EquivalenciasDeSiempre
        };
    }

    public static ExigenciasDelCentro Ninguna(DateOnly hoy) =>
        new(new Dictionary<Guid, IReadOnlyList<RequisitoEnCapa>>(),
            Enumerable.Empty<ExcepcionRequisito>().ToLookup(e => e.ContratoAccesoId),
            Enumerable.Empty<EquivalenciaDocumental>().ToLookup(e => e.RequisitoId),
            Enumerable.Empty<AjusteRequisitoContrato>().ToLookup(a => a.ContratoAccesoId),
            new Dictionary<Guid, TipoDocumento>(), hoy);

    // También se protege un tipo ausente del catálogo, tanto si acredita como si solo bloquea.
    private bool RevelaSalud(Guid id) => Tipo(id)?.RevelaSalud != false;

    internal bool ReservadoEnPrevia(NivelExigido nivel, IEnumerable<IEvidenciaValorable> evidencias) =>
        ReservadoPorTipo(nivel, evidencias.Where(e => e.SoloConclusionAptitud).Select(e => e.TipoDocumentoId));

    internal bool ReservadoPorTipo(NivelExigido nivel, IEnumerable<Guid> tiposConConclusion)
    {
        var bloqueo = nivel.Requisito is null ? null : soloBloqueoPorRequisito?.GetValueOrDefault(nivel.Requisito.Id);
        return nivel.TiposQueLoCubren.Any(RevelaSalud) || bloqueo?.Any(RevelaSalud) == true
            || tiposConConclusion.Any(id => nivel.TiposQueLoCubren.Contains(id) || bloqueo?.Contains(id) == true);
    }

    /// <summary>
    /// Lo que se exige a un sujeto de un contrato: un requisito por tipo de documento, con un nivel por capa que lo pide (con el
    /// país de la Empresa contratista y los ajustes de ese contrato, B-15b), y también los que un «No aplica» vigente deja sin
    /// ningún nivel (<see cref="RequisitoExigido.NoAplica"/>). Solo cuentan los niveles que bloquean con los valores del contrato
    /// (un «Modificar» puede hacer que uno bloquee o deje de bloquear): uno que no bloquea no cambia la aptitud aunque falte, y
    /// tampoco cuenta en el informe; un requisito sin niveles sale como «No aplica» solo si el «No aplica» quitó un nivel que
    /// bloquearía. El modelo de contratación del Trabajador no se conoce en el Tenant TCE (vive en el Tenant TEC y la evidencia no
    /// lo trae): se pasa nulo y se pide todo, que falla cerrado. Ordenados por nombre y, a igualdad, por tipo.
    /// </summary>
    public IReadOnlyList<RequisitoExigido> De(ContratoAcceso contrato, EntidadRequisito entidad, Guid? sujetoId,
        bool paraPago = false) =>
        Resolver(contrato.Id, contrato.PaisEmpresaContratista, entidad, sujetoId)
            .Select(r => (Efectivo: r, Bloqueantes: r.Niveles.Where(n => paraPago ? n.BloqueaPago : n.BloqueaAcceso).ToList()))
            // Sin niveles que bloqueen, sale como «No aplica» si el «No aplica» quitó uno que bloquearía, aunque quede otro que no
            // bloquea: cuenta al día, como cuando solo se leían los que bloquean (B-15a).
            .Where(r => r.Bloqueantes.Count > 0 || (!paraPago && r.Efectivo.NoAplicaQuitaUnBloqueo))
            .Select(x =>
            {
                var r = x.Efectivo;
                tipos.TryGetValue(r.TipoDocumentoId, out var tipo);
                var nombre = tipo?.Nombre ?? "Requisito sin nombre";
                var niveles = x.Bloqueantes
                    .Select(n => new NivelRequisitoExigido(
                        n.Vigencias, nombre,
                        // R-6 sobre el tipo de hoy, como RequisitoPlantilla.ToleranciaEfectiva, con la tolerancia del contrato.
                        tipo is not null && ReglaToleranciaRequisito.AdmiteTolerancia(tipo) ? n.ToleranciaDias : 0,
                        n.TiposQueLoCubren.Any(RevelaSalud),
                        n.TiposQueLoCubren,
                        // R-6 se decide por el tipo que acredita: la evidencia de un tipo equivalente que no admite tolerancia (o
                        // que no se encuentra) no la tiene, aunque la admita el tipo propio del requisito.
                        n.TiposQueLoCubren
                            .Where(id =>
                                id != r.TipoDocumentoId
                                && (!tipos.TryGetValue(id, out var cubre) || !ReglaToleranciaRequisito.AdmiteTolerancia(cubre)))
                            .ToHashSet(),
                        n.Requisito is null ? null : soloBloqueoPorRequisito?.GetValueOrDefault(n.Requisito.Id))
                    {
                        RequisitoId = n.Requisito?.Id,
                        Revalidaciones = revalidaciones,
                        ValidacionesMaterializadas = this.ValidacionesMaterializadas,
                        AceptadaDesdeUtc = n.AceptadaDesdeUtc
                    })
                    .ToList();
                return new RequisitoExigido(nombre, r.TipoDocumentoId, niveles,
                    niveles.Any(n => n.TiposSoloBloqueo?.Any(RevelaSalud) == true))
                {
                    EsReconocimientoMedico = tipo is { RevelaSalud: true, SoloConclusionAptitud: true }
                };
            })
            .OrderBy(x => x.Nombre, StringComparer.CurrentCultureIgnoreCase).ThenBy(x => x.TipoDocumentoId)
            .ToList();

    /// <summary>
    /// Todo lo que se pide a un sujeto del contrato, con todos sus niveles y su efecto (acceso, pago o solo aviso), sin recortar a
    /// lo que bloquea el acceso, como sí hace <see cref="De"/> (IN-08, «qué se le pedirá»). Es la misma resolución que la aptitud:
    /// las dos pasan por <see cref="Resolver"/>, con las mismas capas, país, «No aplica», equivalencias y ajustes. Un requisito con
    /// «No aplica» en todos sus niveles no se pide y no sale.
    /// </summary>
    public IReadOnlyList<RequisitoEfectivo> Pedidos(
        Guid contratoId, string? paisEmpresaContratista, EntidadRequisito entidad, Guid? sujetoId) =>
        Resolver(contratoId, paisEmpresaContratista, entidad, sujetoId).Where(r => r.Niveles.Count > 0).ToList();

    /// <summary>El tipo de documento de un requisito ya leído, o nulo si no se encuentra.</summary>
    public TipoDocumento? Tipo(Guid tipoDocumentoId) => tipos.GetValueOrDefault(tipoDocumentoId);

    internal CoberturasRevalidacionInbound? RevalidacionesDelPermiso => revalidaciones;

    internal bool EsDeActividad(Guid contratoId, Guid requisitoId, Guid actividadId) =>
        capasPorContrato.TryGetValue(contratoId, out var capas)
        && capas.Any(c => c.Capa == TipoPlantillaRequisitos.PorActividad && c.ActividadId == actividadId
            && c.Requisito.Id == requisitoId);

    /// <summary>
    /// Si un «No apto» Aceptado del Trabajador le impide entrar por <paramref name="contrato"/> aunque ese contrato no exija el
    /// certificado, o lo pida sin bloquear: es de la persona, no del contrato que lo pidió (decisión del 2026-11-17, P3, punto 2).
    /// Si el contrato lo exige, ya lo valora <see cref="ValoradorRequisitoInbound.Evaluar"/>. No bloquea el de otro Cliente
    /// empresarial (decisión del 2026-12-05) ni el que solo contaba por una equivalencia ya retirada (decisión del 2026-12-13). El
    /// «No aplica» lo mira quien llama (<see cref="ExentoDe"/>). Su vigencia es la que le fija el contrato, si lo pide; si no, la que
    /// le fijaba el contrato donde se presentó el último día en que lo pidió, que es hoy si aún lo pide: retirar un requisito o cerrar
    /// el contrato no alarga ni acorta un «No apto». Si nadie lo pidió nunca, la fecha del documento, y sin fecha se da por vigente. Nunca con tolerancia.
    /// Si no consta que un requisito llegara a pedirse, bloquea lo que bloquearía contándolo o sin contarlo: por él no caduca antes, ni
    /// deja de contar lo que ya contaba. Basta un «Apto» que lo levante contándolo.
    /// Un «Apto» posterior de <paramref name="conclusiones"/> lo levanta (<see cref="ValoradorRequisitoInbound.EstaRelevado"/>).
    /// </summary>
    internal bool BloqueaSinExigirlo(
        ContratoAcceso contrato, Guid trabajadorId, IEvidenciaValorable noApto, IReadOnlyCollection<IEvidenciaValorable> conclusiones)
    {
        if (ClientePorContrato.TryGetValue(noApto.ContratoAccesoId, out var cliente) && cliente != contrato.ClienteEmpresarialId)
            return false;
        var niveles = Resolver(contrato.Id, contrato.PaisEmpresaContratista, EntidadRequisito.Trabajador, trabajadorId)
            .SelectMany(r => r.Niveles)
            .Where(n => n.TiposQueLoCubren.Contains(noApto.TipoDocumentoId)
                || n.Requisito is { } requisito && SoloBloquea(requisito.Id, noApto.TipoDocumentoId)).ToList();
        if (niveles.Any(n => n.BloqueaAcceso))
            return false;
        IReadOnlyList<VigenciaNivel> vigencias = niveles.SelectMany(n => n.Vigencias).ToList();
        if (vigencias.Count == 0)
        {
            var siSePidio = UltimaVezPedido(contrato.Id, noApto, contandoLosSinFecha: true);
            var siNoSePidio = UltimaVezPedido(contrato.Id, noApto, contandoLosSinFecha: false);
            return Sigue(siSePidio) && !EstaLevantado(siSePidio)
                || Sigue(siNoSePidio) && !EstaLevantado(siNoSePidio) && !EstaLevantado(siSePidio);
        }
        return Sigue(vigencias) && !EstaLevantado(vigencias);

        bool Sigue(IReadOnlyList<VigenciaNivel>? conQueSeMide) =>
            conQueSeMide is not null && ValoradorRequisitoInbound.EsNoAptoVigente(conQueSeMide, noApto, hoy);

        bool EstaLevantado(IReadOnlyList<VigenciaNivel>? conQueSeMide) =>
            conQueSeMide is not null && ValoradorRequisitoInbound.EstaRelevado(conQueSeMide, noApto, conclusiones, hoy);
    }

    /// <summary>
    /// Con qué vigencias se mide un «No apto» que nadie exige hoy: las del contrato donde se presentó o, si no lo pidió, las de
    /// <paramref name="contratoId"/>. Vacía, cuenta la fecha del documento. Nulo, no cuenta: solo valía por una equivalencia retirada.
    /// </summary>
    private IReadOnlyList<VigenciaNivel>? UltimaVezPedido(Guid contratoId, IEvidenciaValorable noApto, bool contandoLosSinFecha)
    {
        var delOrigen = UltimaVezPedido(noApto.ContratoAccesoId, noApto.TipoDocumentoId, contandoLosSinFecha);
        if (delOrigen.Vigencias.Count > 0)
            return delOrigen.Vigencias;
        var propio = UltimaVezPedido(contratoId, noApto.TipoDocumentoId, contandoLosSinFecha);
        return propio.Vigencias.Count == 0 && (delOrigen.PorEquivalenciaRetirada || propio.PorEquivalenciaRetirada)
            ? null
            : propio.Vigencias;
    }

    /// <summary>
    /// Si el Trabajador tiene hoy un «No aplica» en el contrato sobre el certificado del «No apto» (Q12). El de un requisito que solo
    /// lo aceptaba como equivalente no exime si el contrato donde se presentó lo pedía por sí mismo.
    /// </summary>
    internal bool ExentoDe(ContratoAcceso contrato, Guid trabajadorId, IEvidenciaValorable noApto)
    {
        var tipoDocumentoId = noApto.TipoDocumentoId;
        var limite = LimiteDe(noApto.ContratoAccesoId);
        var comoEquivalente = !(CapasDeSiempre.GetValueOrDefault(noApto.ContratoAccesoId) ?? [])
                .Any(c => c.Desde <= hoy && c.SePidio(limite) != false && c.Capa.Requisito.TipoDocumentoId == tipoDocumentoId)
            && !ajustesPorContrato[noApto.ContratoAccesoId].Any(a => EsInclusionDe(a, tipoDocumentoId));
        return Resolver(contrato.Id, contrato.PaisEmpresaContratista, EntidadRequisito.Trabajador, trabajadorId)
            .SelectMany(r => r.NivelesNoAplica).Select(n => n.Requisito)
            .Any(r => r.TipoDocumentoId == tipoDocumentoId || comoEquivalente && (SoloBloquea(r.Id, tipoDocumentoId)
                || equivalenciasPorRequisito[r.Id].Any(e => e.TipoDocumentoId == tipoDocumentoId)));
    }

    private bool SoloBloquea(Guid requisitoId, Guid tipoDocumentoId) =>
        soloBloqueoPorRequisito?.GetValueOrDefault(requisitoId)?.Contains(tipoDocumentoId) == true;

    /// <summary>
    /// Las vigencias que el contrato fijaba a ese tipo el último día en que lo pidió, con sus ajustes de ese día. Sin ninguna, si lo
    /// aceptaba por una equivalencia que se retiró. De un requisito retirado no se guarda cuándo, y en la duda
    /// bloquea lo que más dure: solo cede ante uno activo que se pida hoy, y de sus ajustes cuentan también los que ya acabaron.
    /// Uno añadido cuando el contrato ya no podía pedirlo no cuenta (<see cref="CapaDeSiempre.SePidio"/>). Si no se sabe cuándo se
    /// añadió él, o la equivalencia por la que cuenta, no desplaza a los demás: se suma a ellos y bloquea lo que más dure. Sin
    /// <paramref name="contandoLosSinFecha"/>, los requisitos de los que no se sabe se descartan, como si no existieran.
    /// </summary>
    private (IReadOnlyList<VigenciaNivel> Vigencias, bool PorEquivalenciaRetirada) UltimaVezPedido(
        Guid contratoId, Guid tipoDocumentoId, bool contandoLosSinFecha)
    {
        var ajustes = ajustesPorContrato[contratoId].ToList();
        var limite = LimiteDe(contratoId);
        var deTrabajador = (CapasDeSiempre.GetValueOrDefault(contratoId) ?? [])
            .Where(c => c.Capa.Requisito.Entidad == EntidadRequisito.Trabajador && c.Desde <= limite
                && (c.SePidio(limite) ?? contandoLosSinFecha))
            .ToList();
        var pedidos = deTrabajador
            .Where(c => Cubria(c) != false)
            .Select(c => (Dia: c.Ultimo(limite), c.Capa.Retirado,
                EnDuda: c.SePidio(limite) is null || Cubria(c) is null,
                Vigencias: Fijadas(c.Capa, c.Ultimo(limite))))
            .Concat(ajustes.Where(a => EsInclusionDe(a, tipoDocumentoId) && a.VigenteDesde <= limite)
                .Select(a => (Dia: a.VigenteHasta < limite ? a.VigenteHasta.Value : limite, Retirado: false, EnDuda: false,
                    Vigencias: (IReadOnlyList<VigenciaNivel>)
                    [new VigenciaNivel(a.ModoVigencia ?? ModoVigenciaRequisito.LaPoneElDocumento, a.VigenciaMeses)])))
            .ToList();
        var ultimo = pedidos.Where(p => !p.Retirado && !p.EnDuda).Select(p => p.Dia).DefaultIfEmpty().Max();
        return (pedidos.Where(p => p.Retirado ? ultimo < hoy : p.EnDuda ? p.Dia >= ultimo : p.Dia == ultimo)
                .SelectMany(p => p.Vigencias).Distinct().ToList(),
            deTrabajador.Any(c => EquivalenciasDeSiempre[c.Capa.Requisito.Id].Any(e => !e.Activa && e.TipoDocumentoId == tipoDocumentoId)));

        // Si ese tipo lo cubría el último día. Una equivalencia añadida después no cuenta; si antes hubo otra igual ya retirada,
        // no se sabe si seguía entonces.
        bool? Cubria(CapaDeSiempre c)
        {
            if (c.Capa.Requisito.TipoDocumentoId == tipoDocumentoId)
                return true;
            var suyas = EquivalenciasDeSiempre[c.Capa.Requisito.Id].Where(e => e.TipoDocumentoId == tipoDocumentoId).ToList();
            if (!suyas.Any(e => e.Activa))
                return false;
            return suyas.Any(e => e.Activa && DiaDeNegocio.De(e.CreadoEnUtc) <= c.Ultimo(limite)) ? true
                : suyas.Any(e => !e.Activa) ? null : false;
        }

        IReadOnlyList<VigenciaNivel> Fijadas(RequisitoEnCapa capa, DateOnly dia)
        {
            var eseDia = ResolucionRequisitosPorCapas.VigenciasEn(capa, contratoId, ajustes, dia);
            return !capa.Retirado ? eseDia : [.. eseDia, .. ajustes
                .Where(a => a.RequisitoId == capa.Requisito.Id && a.Clase == ClaseAjusteRequisito.Modificar && a.AnuladoEnUtc is null
                    && a.VigenteHasta < dia && a.ModoVigencia is not null)
                .Select(a => new VigenciaNivel(a.ModoVigencia!.Value, a.VigenciaMeses))];
        }
    }

    /// <summary>El último día en que el contrato pudo pedir algo: hoy, o su último día si ya acabó.</summary>
    private DateOnly LimiteDe(Guid contratoId) =>
        UltimoDiaPorContrato.GetValueOrDefault(contratoId) is { } fin && fin < hoy ? fin : hoy;

    private bool EsInclusionDe(AjusteRequisitoContrato ajuste, Guid tipoDocumentoId) =>
        ajuste.Clase == ClaseAjusteRequisito.Incluir && ajuste.TipoDocumentoId == tipoDocumentoId && ajuste.AnuladoEnUtc is null
        && ajuste.VigenteDesde <= hoy;

    internal IReadOnlyList<RequisitoEfectivo> Resolver(
        Guid contratoId, string? paisEmpresaContratista, EntidadRequisito entidad, Guid? sujetoId)
    {
        var capas = capasPorContrato.GetValueOrDefault(contratoId) ?? [];
        if (entidad == EntidadRequisito.Trabajador && sujetoId is { } persona
            && Individuales.TryGetValue((contratoId, persona), out var propias))
        {
            var seleccion = capas.Concat(propias).DistinctBy(c => c.Requisito.Id).ToList();
            return ResolucionRequisitosPorCapas.ResolverAsignacion(seleccion, contratoId, paisEmpresaContratista, persona,
                excepcionesPorContrato[contratoId], seleccion.SelectMany(c => equivalenciasPorRequisito[c.Requisito.Id]),
                ajustesPorContrato[contratoId], hoy);
        }
        return ResolverCapas(capas, contratoId, paisEmpresaContratista, entidad, sujetoId);
    }

    // IN-08. Solo se simulan perfiles sin identidad para un alta hipotética.
    internal IReadOnlyList<RequisitoEfectivo> PedidosEnHipotesis(
        IReadOnlyList<RequisitoEnCapa> capas, EntidadRequisito entidad, string? pais) =>
        ResolverCapas(capas, Guid.Empty, pais, entidad, null).Where(r => r.Niveles.Count > 0).ToList();

    private IReadOnlyList<RequisitoEfectivo> ResolverCapas(
        IReadOnlyList<RequisitoEnCapa> capas, Guid contratoId, string? paisEmpresaContratista, EntidadRequisito entidad, Guid? sujetoId)
    {
        var equivalencias = equivalenciasPorRequisito.Count == 0
            ? []
            : capas.Where(c => c.Requisito.Entidad == entidad).Select(c => c.Requisito.Id).Distinct()
                .SelectMany(id => equivalenciasPorRequisito[id]);
        return ResolucionRequisitosPorCapas.ResolverConNoAplica(
            capas, contratoId, paisEmpresaContratista, excepcionesPorContrato[contratoId], equivalencias,
            ajustesPorContrato[contratoId], entidad, sujetoId, null, hoy);
    }
}

/// <summary>Un requisito que alcanza o alcanzó a un contrato, y los días en que lo hizo por su Actividad; sin fin, sigue.</summary>
internal sealed record CapaDeSiempre(RequisitoEnCapa Capa, DateOnly Desde, DateOnly? Hasta)
{
    internal DateOnly Ultimo(DateOnly limite) => Hasta < limite ? Hasta.Value : limite;

    /// <summary>
    /// Si el requisito ya estaba en la plantilla el último día en que esta capa alcanzó al contrato: añadido después, nunca se le
    /// pidió. Nulo si no se sabe (<see cref="RequisitoPlantilla.AnadidoEnUtc"/>).
    /// </summary>
    internal bool? SePidio(DateOnly limite) =>
        Capa.Requisito.AnadidoEnUtc is { } anadido ? DiaDeNegocio.De(anadido) <= Ultimo(limite)
            : DiaDeNegocio.De(Capa.Requisito.CreadoEnUtc) <= Ultimo(limite) ? true : null;
}

/// <summary>Las evidencias que cuentan y las asignaciones individuales confirmadas y vigentes en los contratos que cuentan.</summary>
internal sealed record ConfirmadosDeAptitud(
    IReadOnlyList<IEvidenciaValorable> Evidencias, ILookup<(Guid TenantTec, Guid Contrato), Guid> Asignados);

/// <summary>
/// La única definición de «un requisito está al día» de Inbound: qué requisitos bloquean en un Centro, resueltos por capas
/// (B-15a: «Cubre N niveles», «No aplica» y equivalencias), y el valor de cada uno con las evidencias Aceptadas del sujeto. La
/// comparten <see cref="EvaluadorAptitudInbound"/> («Aptos hoy» y la portería) y el informe de cumplimiento, de modo que ninguno
/// tiene un segundo criterio. Se extrajo del Evaluador sin cambiar ninguna regla (IN-53a); después, IN-44 (parte 2c1) le añadió la
/// regla de qué contratos cuentan por participación, B-15a la resolución por capas y B-15b la resolución completa (Actividades y
/// riesgos Validados del contrato, país de la Empresa contratista y ajustes «Modificar» e «Incluir»). El informe cuenta por participación
/// vigente y Tenant TEC, como la aptitud.
/// El simulador «qué se le pedirá» (IN-08, <see cref="QueSeLePedira.ObtenerQueSeLePediraInboundQuery"/>) lee de aquí la misma
/// resolución (<see cref="ExigenciasDelCentro.Pedidos"/>), también para un contrato que todavía no existe
/// (<see cref="ExigidosDeUnContratoHipoteticoAsync"/>), sin recortar a lo que bloquea el acceso.
/// No autoriza nada: quien lo usa comprueba antes la capacidad y el alcance.
/// </summary>
internal static class ValoradorRequisitoInbound
{
    /// <summary>
    /// Lo confirmado que necesita la aptitud (<see cref="EvaluadorAptitudInbound.EvaluarDia"/>): las evidencias de Empresa y las de
    /// Trabajadores con asignación confirmada y vigente, y todas esas asignaciones en los <paramref name="contratos"/> que cuentan,
    /// tenga o no el Trabajador evidencias en cada uno: basta con que esté en regla en uno de ellos (decisión del 2026-12-26), pero un
    /// «No apto» vigente bloquea en todos, pidan o no ese requisito (decisión del 2026-11-17, P3, punto 2). Solo se piden las de los Tenant TEC con alguna evidencia de Trabajador en el Centro: sin
    /// ella nadie tiene identidad acreditada allí y no hay fila que dar.
    /// La lista original conserva los «No apto» del Centro, que también cuentan desde otros contratos.
    /// La lectura requiere usuario firmado y agrupa los filtros de Tenant TEC y Centro en una consulta.
    /// </summary>
    internal static async Task<ConfirmadosDeAptitud> ConfirmadosDeAptitudAsync(
        IContratosAccesoQueryContext contratosContext, IReadOnlyList<ContratoAcceso> contratos,
        IReadOnlyList<IEvidenciaValorable> evidencias, Guid? trabajadorId, DateOnly hoy, CancellationToken cancellationToken,
        ISet<(Guid TenantTec, Guid Trabajador, Guid Contrato)> reemisiones, bool soloSusTrabajadores = false)
    {
        var centros = contratos.ToDictionary(c => c.Id, c => c.CentroId);
        var porCentro = contratos.ToLookup(c => c.CentroId);
        var deTrabajador = evidencias.Where(e => e.TrabajadorOrigenId is not null).ToList();
        var universo = deTrabajador
            .Select(e => (e.TenantOrigenId, Centro: centros[e.ContratoAccesoId], Trabajador: soloSusTrabajadores ? e.TrabajadorOrigenId : null))
            .Distinct()
            .SelectMany(s => porCentro[s.Centro].Where(c => c.ParticipacionVigenteDe(s.TenantOrigenId, hoy) is not null)
                .Select(c => (s.TenantOrigenId, c.Id, s.Trabajador)));
        var asignaciones = await AsignacionesDelLoteAsync(
            contratosContext, universo, trabajadorId, id => centros[id], cancellationToken, reemisiones);
        return new ConfirmadosDeAptitud(
            evidencias.Where(e => e.TrabajadorOrigenId is not { } trabajador
                || asignaciones.Contains((e.TenantOrigenId, trabajador, e.ContratoAccesoId, centros[e.ContratoAccesoId]))).ToList(),
            asignaciones.ToLookup(a => (a.TenantTec, a.Contrato), a => a.Trabajador));
    }

    /// <summary>
    /// Conserva las evidencias de Empresa y solo las de Trabajadores con asignación confirmada y vigente.
    /// La lectura requiere usuario firmado y agrupa los filtros de los Tenants TEC en una consulta.
    /// </summary>
    internal static async Task<IReadOnlyList<IEvidenciaValorable>> FiltrarConfirmadosDelLoteAsync(
        IContratosAccesoQueryContext contratosContext, IReadOnlyList<IEvidenciaValorable> evidencias,
        Guid? trabajadorId, Func<Guid, Guid> centroDelContrato, CancellationToken cancellationToken, bool soloSusTrabajadores = false)
    {
        var universo = evidencias.Where(e => e.TrabajadorOrigenId is not null)
            .Select(e => (e.TenantOrigenId, e.ContratoAccesoId, soloSusTrabajadores ? e.TrabajadorOrigenId : null));
        var asignacionesConfirmadas = await AsignacionesDelLoteAsync(
            contratosContext, universo, trabajadorId, centroDelContrato, cancellationToken);
        return evidencias.Where(e => e.TrabajadorOrigenId is not { } trabajador
            || asignacionesConfirmadas.Contains((e.TenantOrigenId, trabajador, e.ContratoAccesoId, centroDelContrato(e.ContratoAccesoId)))).ToList();
    }

    /// <param name="universo">
    /// Con <c>TrabajadorId</c>, una lectura en la que solo hay uno se pide solo para él: quien lo indica no usa las asignaciones ni
    /// las reemisiones de los demás. Sin él, se leen todas las de esos contratos.
    /// </param>
    internal static async Task<HashSet<(Guid TenantTec, Guid Trabajador, Guid Contrato, Guid Centro)>> AsignacionesDelLoteAsync(
        IContratosAccesoQueryContext contratosContext,
        IEnumerable<(Guid TenantOrigenId, Guid ContratoAccesoId, Guid? TrabajadorId)> universo,
        Guid? trabajadorId, Func<Guid, Guid> centroDelContrato, CancellationToken cancellationToken,
        ISet<(Guid TenantTec, Guid Trabajador, Guid Contrato)>? reemisiones = null)
    {
        var asignacionesConfirmadas = new HashSet<(Guid TenantTec, Guid Trabajador, Guid Contrato, Guid Centro)>();
        var filtros = new List<FiltroAsignacionesConfirmadas>();
        foreach (var lote in universo.GroupBy(e => (e.TenantOrigenId,
            Centro: reemisiones is null ? (Guid?)null : centroDelContrato(e.ContratoAccesoId))))
        {
            // Conservamos el filtro de Centro siempre que sea único para este Tenant TEC.
            var contratos = lote.Select(e => e.ContratoAccesoId).ToHashSet();
            var centros = contratos.Select(centroDelContrato).Distinct().Take(2).ToList();
            var trabajadores = lote.Select(e => e.TrabajadorId).Distinct().Take(2).ToList();
            filtros.Add(new FiltroAsignacionesConfirmadas(
                lote.Key.TenantOrigenId, lote.Key.Centro ?? (centros.Count == 1 ? centros[0] : null),
                trabajadorId ?? (trabajadores.Count == 1 ? trabajadores[0] : null), contratos.ToArray()));
        }

        var visibles = filtros.SelectMany(f => f.ContratosVisibles.Select(id => (f.TenantTecId, id))).ToHashSet();
        var asignaciones = await contratosContext.ListarConfirmadasPorLoteAsync(
            filtros, cancellationToken, cotejarIdentidad: reemisiones is not null);
        foreach (var asignacion in asignaciones)
        {
            if (asignacion.TenantTecDelLote is not { } tec || !visibles.Contains((tec, asignacion.ContratoAccesoId))
                || centroDelContrato(asignacion.ContratoAccesoId) != asignacion.CentroId)
                continue;

            asignacionesConfirmadas.Add((tec, asignacion.TrabajadorId, asignacion.ContratoAccesoId, asignacion.CentroId));
            if (asignacion.RequiereReemision)
                reemisiones?.Add((tec, asignacion.TrabajadorId, asignacion.ContratoAccesoId));
        }

        return asignacionesConfirmadas;
    }

    /// <summary>
    /// Los contratos de acceso que cuentan en el Centro hoy, del más reciente al más antiguo, con sus participaciones cargadas:
    /// Activos y vigentes, con alguna participación vigente y vinculada con su Tenant TEC (IN-44, parte 2c1; DECISION_LOG
    /// 2026-12-02, D1 y D3). El que no tiene ninguna (retiradas, anuladas, sin empezar o sin vincular) pasa a los que no
    /// cuentan: de él no sale ninguna fila ni ninguna acreditación positiva.
    /// </summary>
    public static Task<List<ContratoAcceso>> ContratosQueCuentanAsync(
        IContratosAccesoQueryContext contratosContext, Guid centroId, DateOnly hoy, CancellationToken cancellationToken) =>
        ContratosDelLoteQueCuentanAsync(contratosContext.ContratosAcceso.Where(c => c.CentroId == centroId), hoy, cancellationToken);

    internal static async Task<List<ContratoAcceso>> ContratosDelLoteQueCuentanAsync(
        IQueryable<ContratoAcceso> contratos, DateOnly hoy, CancellationToken cancellationToken, Action<ContratoAcceso>? revisarVinculos = null)
    {
        var activosYVigentes = await contratos.AsNoTracking()
            .Include(c => c.Participaciones)
            .Where(c => c.Estado == EstadoContratoAcceso.Activo)
            .Where(ContratoAcceso.EstaVigenteEn(hoy))
            .OrderByDescending(c => c.FechaInicio).ThenBy(c => c.Id)
            .ToListAsync(cancellationToken);
        if (revisarVinculos is not null)
            activosYVigentes.ForEach(revisarVinculos);
        return activosYVigentes
            .Where(c => c.Participaciones.Any(p => p.TenantContratistaId is not null && p.VigenteEn(hoy)))
            .ToList();
    }

    /// <summary>
    /// Las conclusiones médicas del Centro por Trabajador (<see cref="ConclusionesAceptadasAsync"/>): las de los contratos que cuentan
    /// (<paramref name="evidencias"/>) y las de los que no (Suspendido, Finalizado, Cancelado, no vigentes), solo de los que
    /// <paramref name="visible"/> deja ver. Decisión del 2026-11-17 (P3, ronda 7), sin cambios: ver el handler de «Aptos hoy».
    /// </summary>
    public static async Task<ILookup<Guid, IEvidenciaValorable>> ConclusionesDelCentroAsync(
        IContratosAccesoQueryContext contratosContext, IEvidenciasInboundQueryContext evidenciasContext, Guid centroId,
        IReadOnlyList<ContratoAcceso> candidatos, IReadOnlyList<IEvidenciaValorable> evidencias, Guid? trabajadorId,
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

        var conclusiones = await ConclusionesAceptadasAsync(
            contratosContext, evidenciasContext, otrosIds, evidencias, trabajadorId, cancellationToken);
        return conclusiones.ToLookup(e => e.TrabajadorOrigenId!.Value);
    }

    /// <summary>
    /// Los «No apto» Aceptados y, de los Trabajadores que tienen alguno, también sus «Apto» y «Apto con restricciones» Aceptados, que
    /// solo sirven para levantarlo (<see cref="EstaRelevado"/>): no acreditan nada en otro contrato. Un «Apto» que dejó de valer en su
    /// contrato por el corte de una reincorporación o está pendiente de revisión de identidad no se trae.
    /// Los «No apto» siguen bloqueando durante esa revisión.
    /// </summary>
    internal static async Task<IReadOnlyList<IEvidenciaValorable>> ConclusionesAceptadasAsync(
        IContratosAccesoQueryContext contratosContext, IEvidenciasInboundQueryContext evidenciasContext, List<Guid> otrosIds,
        IReadOnlyList<IEvidenciaValorable> evidencias, Guid? trabajadorId, CancellationToken cancellationToken)
    {
        var evidenciasDeOtros = otrosIds.Count == 0
            ? []
            : await EvidenciaValorable.LeerAsync(evidenciasContext.EvidenciasInbound.AsNoTracking()
                .Where(e => otrosIds.Contains(e.ContratoAccesoId) && e.SoloConclusionAptitud && e.TrabajadorOrigenId != null
                    && (trabajadorId == null || e.TrabajadorOrigenId == trabajadorId)),
                evidenciasContext.PendientesDeIdentidad, cancellationToken);
        var aceptadas = evidencias.Concat(evidenciasDeOtros)
            .Where(e => e.TrabajadorOrigenId is not null && e.SoloConclusionAptitud && EvidenciasInboundProyeccion.EstaAceptada(e))
            .ToLookup(EsNoApto);
        var conNoApto = aceptadas[true].Select(e => e.TrabajadorOrigenId).ToHashSet();
        var aptos = aceptadas[false].Where(e => conNoApto.Contains(e.TrabajadorOrigenId)
            && e is not EvidenciaValorable { EnRevisionDeIdentidad: true }).ToList();
        if (aptos.Count == 0)
            return aceptadas[true].ToList();

        var ids = aptos.Select(e => e.ContratoAccesoId).Distinct().ToList();
        // Como en el dominio, una Participación anulada no deja corte.
        var participaciones = (await contratosContext.ContratosAcceso.AsNoTracking().Include(c => c.Participaciones)
                .Where(c => ids.Contains(c.Id)).ToListAsync(cancellationToken))
            .SelectMany(c => c.Participaciones.Where(p => p.Estado != EstadoParticipacionContrato.Anulada)
                .Select(p => (Contrato: c.Id, Participacion: p)))
            .ToLookup(p => (p.Contrato, p.Participacion.TenantContratistaId), p => p.Participacion);
        return [.. aceptadas[true], .. aptos.Where(e =>
            participaciones[(e.ContratoAccesoId, e.TenantOrigenId)] is var suyas && suyas.Any() && suyas.All(p => p.AdmiteSubida(e.SubidoEnUtc)))];
    }

    /// <summary>
    /// Lo que se exige a esos contratos (B-15): las capas que alcanzan a cada uno (la plantilla de su Centro, las
    /// exigencias de su Cliente empresarial, las de sus Actividades y las de sus riesgos Validados, B-15b), los «No aplica» y los
    /// ajustes de esos contratos y las equivalencias activas de sus requisitos, con sus tipos de documento.
    /// Si uno de los dos tipos está archivado, la equivalencia conserva el bloqueo por «No apto» vigente, pero no acredita.
    /// Se leen también los requisitos que no bloquean porque un ajuste «Modificar» puede hacer que bloqueen en un contrato.
    /// <see cref="ExigenciasDelCentro.De"/> se queda con los niveles que bloquean con los valores del contrato.
    /// Todo se valora en <paramref name="hoy"/>, la fecha de
    /// valoración: las Actividades que cuentan en el contrato ese día (<see cref="ActividadCuentaEn"/>, B15b-5) y los ajustes y
    /// «No aplica» vigentes ese día (<see cref="ResolucionRequisitosPorCapas"/>).
    /// </summary>
    /// <param name="centroId">El Centro consultado o, en un lote de varios Centros, nulo para usar el de cada contrato.</param>
    /// <param name="ignorarInicioDelContrato">
    /// Falso en la aptitud, la portería, el informe de cumplimiento, la reclamación de requisitos (IN-52a) y las caducidades
    /// (IN-42), estas tres por <c>ValoracionCumplimientoInbound</c>: no cuenta una Actividad que aún no vale en
    /// el día valorado (<paramref name="hoy"/>; anulada, cerrada antes, con primer día posterior o de un contrato que aún no ha
    /// empezado), igual que un ajuste que aún no ha empezado; con un día futuro cuentan las Actividades vigentes ese día. Cierto
    /// solo en el simulador «qué se le pedirá» (IN-08): las Actividades de un contrato que aún no ha empezado se valoran en su
    /// inicio (<see cref="ActividadCuentaEn"/>).
    /// </param>
    public static async Task<ExigenciasDelCentro> ExigidosAsync(
        IContratosAccesoQueryContext contratosContext, IPlantillasRequisitosQueryContext plantillasContext,
        ITiposDocumentoQueryContext tiposContext, Guid? centroId, IReadOnlyList<ContratoAcceso> contratos, DateOnly hoy,
        bool ignorarInicioDelContrato, CancellationToken cancellationToken, IReadOnlyCollection<IEvidenciaValorable>? noAptos = null,
        IReadOnlyCollection<IEvidenciaValorable>? evidenciasDelLote = null,
        IEnumerable<(Guid Contrato, Guid Trabajador)>? sujetos = null)
    {
        if (contratos.Count == 0)
            return ExigenciasDelCentro.Ninguna(hoy);

        var exigenciasEn = await PrepararExigenciasAsync(contratosContext, plantillasContext, tiposContext,
            centroId, contratos, hoy, ignorarInicioDelContrato, cancellationToken, noAptos: noAptos, evidenciasDelLote: evidenciasDelLote, sujetos: sujetos);
        return exigenciasEn(hoy);
    }

    /// <summary>
    /// Lo que se exigiría en un Centro a un contrato de acceso hipotético (IN-08), el que aún no existe: las mismas capas, «No aplica»,
    /// equivalencias y ajustes que <see cref="ExigidosAsync"/>, con las Actividades y los riesgos que da <paramref name="contrato"/> en
    /// vez de leerlos de un contrato guardado. Un contrato que no existe no tiene «No aplica» ni ajustes propios.
    /// </summary>
    public static async Task<(ExigenciasDelCentro Exigencias, Func<ContratoParaCapas, IReadOnlyList<RequisitoEnCapa>> Capas)>
        ExigidosDeUnContratoHipoteticoAsync(
        IPlantillasRequisitosQueryContext plantillasContext, ITiposDocumentoQueryContext tiposContext, Guid centroId,
        ContratoParaCapas contrato, DateOnly hoy, CancellationToken cancellationToken,
        IReadOnlyList<ContratoParaCapas> variantes)
    {
        // Las variantes solo amplían la lectura de plantillas y tipos. Cada hipótesis se resuelve por separado.
        ContratoParaCapas[] lote = [contrato, .. variantes];
        if (lote.Any(c => c.Id != Guid.Empty || c.ClienteEmpresarialId != contrato.ClienteEmpresarialId))
            throw new ArgumentException("Todas las hipótesis deben pertenecer al mismo Cliente empresarial.");
        var requisitosDe = await CapasDeAsync(plantillasContext, _ => centroId, lote, cancellationToken);
        var capas = new Dictionary<Guid, IReadOnlyList<RequisitoEnCapa>>
        {
            [Guid.Empty] = lote.SelectMany(requisitosDe).DistinctBy(c => c.Requisito.Id).ToList()
        };
        var exigenciasEn = await LeerExigenciasAsync(plantillasContext, tiposContext, capas, [Guid.Empty], cancellationToken,
            capasEn: _ => new Dictionary<Guid, IReadOnlyList<RequisitoEnCapa>> { [Guid.Empty] = requisitosDe(contrato) },
            soloDefinicion: true);
        return (exigenciasEn(hoy), requisitosDe);
    }

    /// <summary>
    /// Del contrato que se resuelve (guardado o hipotético), el resto de lo que decide qué se exige: los «No aplica», las
    /// equivalencias y los ajustes de esos requisitos, con sus tipos de documento.
    /// </summary>
    private static async Task<Func<DateOnly, ExigenciasDelCentro>> LeerExigenciasAsync(
        IPlantillasRequisitosQueryContext plantillasContext, ITiposDocumentoQueryContext tiposContext,
        IReadOnlyDictionary<Guid, IReadOnlyList<RequisitoEnCapa>> capasPorContrato, List<Guid> contratoIds,
        CancellationToken cancellationToken,
        Func<DateOnly, IReadOnlyDictionary<Guid, IReadOnlyList<RequisitoEnCapa>>>? capasEn = null,
        bool soloDefinicion = false, IReadOnlyDictionary<Guid, Guid>? clientePorContrato = null, List<Guid>? tiposNoAptos = null,
        IReadOnlyDictionary<Guid, IReadOnlyList<CapaDeSiempre>>? capasDeSiempre = null,
        IReadOnlyDictionary<Guid, DateOnly?>? ultimoDiaPorContrato = null,
        IReadOnlyCollection<IEvidenciaValorable>? evidenciasDelLote = null,
        Dictionary<(Guid Contrato, Guid Trabajador), IReadOnlyList<RequisitoEnCapa>>? individuales = null)
    {
        individuales ??= [];
        // Solo la carga de metadatos usa la unión. Resolver conserva separadas las capas por Trabajador.
        var universo = capasPorContrato.Concat(individuales.Select(x =>
            KeyValuePair.Create(x.Key.Contrato, x.Value))).ToList();
        var requisitoIds = universo.SelectMany(c => c.Value).Select(c => c.Requisito.Id).Distinct().ToList();
        var excepciones = requisitoIds.Count == 0
            ? []
            : await plantillasContext.ExcepcionesRequisito.AsNoTracking()
                .Where(e => contratoIds.Contains(e.ContratoAccesoId) && requisitoIds.Contains(e.RequisitoId))
                .ToListAsync(cancellationToken);
        var equivalencias = requisitoIds.Count == 0
            ? []
            : await plantillasContext.EquivalenciasDocumentales.AsNoTracking()
                .Where(e => e.Activa && requisitoIds.Contains(e.RequisitoId))
                .ToListAsync(cancellationToken);
        var ajustes = await plantillasContext.AjustesRequisitoContrato.AsNoTracking()
            .Where(a => contratoIds.Contains(a.ContratoAccesoId))
            .ToListAsync(cancellationToken);
        var tipoIds = universo.SelectMany(c => c.Value).Select(c => c.Requisito.TipoDocumentoId)
            .Concat(equivalencias.Select(e => e.TipoDocumentoId))
            .Concat(ajustes.Where(a => a.TipoDocumentoId is not null).Select(a => a.TipoDocumentoId!.Value))
            .Concat(tiposNoAptos ?? [])
            .Distinct().ToList();
        var idsDeSiempre = (capasDeSiempre?.Values ?? []).SelectMany(c => c).Select(c => c.Capa.Requisito.Id).Distinct().ToList();
        var equivalenciasDeSiempre = tiposNoAptos is not { Count: > 0 } || idsDeSiempre.Count == 0
            ? []
            : await plantillasContext.EquivalenciasDocumentales.AsNoTracking()
                .Where(e => idsDeSiempre.Contains(e.RequisitoId) && tiposNoAptos.Contains(e.TipoDocumentoId))
                .ToListAsync(cancellationToken);
        var tipos = tipoIds.Count == 0
            ? new Dictionary<Guid, TipoDocumento>()
            : await tiposContext.TiposDocumento.AsNoTracking().Where(t => tipoIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, cancellationToken);

        // Solo las equivalencias que acreditan llegan a la resolución por capas y a la reclamación. Las demás conservan
        // el bloqueo en el nivel al que apuntan, sin retirar la equivalencia ni recalcular días cerrados.
        Dictionary<Guid, IReadOnlySet<Guid>>? soloBloqueoPorRequisito = null;
        if (equivalencias.Count > 0)
        {
            bool Archivado(Guid id) => tipos.TryGetValue(id, out var tipo) && tipo.Archivado;

            var requisitosConTipoArchivado = universo.SelectMany(c => c.Value)
                .Where(c => Archivado(c.Requisito.TipoDocumentoId))
                .Select(c => c.Requisito.Id).ToHashSet();
            var porArchivado = equivalencias.ToLookup(e =>
                Archivado(e.TipoDocumentoId) || requisitosConTipoArchivado.Contains(e.RequisitoId));
            equivalencias = porArchivado[false].ToList();
            soloBloqueoPorRequisito = porArchivado[true].GroupBy(e => e.RequisitoId)
                .ToDictionary(g => g.Key, IReadOnlySet<Guid> (g) => g.Select(e => e.TipoDocumentoId).ToHashSet());
        }

        var excepcionesPorContrato = excepciones.ToLookup(e => e.ContratoAccesoId);
        var equivalenciasPorRequisito = equivalencias.ToLookup(e => e.RequisitoId);
        var ajustesPorContrato = ajustes.ToLookup(a => a.ContratoAccesoId);
        var revisiones = soloDefinicion ? null : await CoberturasRevalidacionInbound.LeerAsync(plantillasContext,
            universo.SelectMany(c => c.Value).Select(c => c.Requisito), contratoIds, cancellationToken);
        // Una sola lectura por lote, también para los tipos equivalentes. Las capas candidatas incluyen las de la previsión.
        // Los avisos de Empresa no valoran evidencias de Trabajador. Un corte de otra entidad
        // no requiere fechas de decisión, tampoco si hay equivalencias de tipo en ese nivel.
        // Sin lote explícito se mantienen todos los cortes.
        var entidadesDelLote = evidenciasDelLote?.Select(e => e.TrabajadorOrigenId.HasValue
            ? EntidadRequisito.Trabajador : EntidadRequisito.Empresa).ToHashSet();
        var conCorte = universo.Where(c => c.Value.Any(n => n.PideEspecificoDesdeUtc.HasValue
                && (entidadesDelLote is null || entidadesDelLote.Contains(n.Requisito.Entidad)))).Select(c => c.Key)
            .Concat(ajustes.Where(a => a.Clase == ClaseAjusteRequisito.Incluir
                && a.AmbitoDocumento is not (null or AmbitoDocumentoRequisito.GeneralTec)).Select(a => a.ContratoAccesoId))
            .Distinct().ToArray();
        // La FK no es única por evidencia. Cada validación se reconoce por la hora en que se materializó.
        var validaciones = soloDefinicion || conCorte.Length == 0 || evidenciasDelLote is { Count: 0 } ? null
            : (await plantillasContext.ValidacionesMaterializadas(conCorte, evidenciasDelLote?.Select(e => e.Id).ToArray())
                .ToListAsync(cancellationToken)).ToLookup(v => v.EvidenciaId);
        return dia => new ExigenciasDelCentro(capasEn?.Invoke(dia) ?? capasPorContrato, excepcionesPorContrato,
            equivalenciasPorRequisito, ajustesPorContrato, tipos, dia, soloBloqueoPorRequisito, revisiones)
        {
            Individuales = individuales,
            ValidacionesMaterializadas = validaciones,
            ClientePorContrato = clientePorContrato ?? new Dictionary<Guid, Guid>(),
            UltimoDiaPorContrato = ultimoDiaPorContrato ?? new Dictionary<Guid, DateOnly?>(),
            CapasDeSiempre = capasDeSiempre ?? new Dictionary<Guid, IReadOnlyList<CapaDeSiempre>>(),
            EquivalenciasDeSiempre = equivalenciasDeSiempre.ToLookup(e => e.RequisitoId)
        };
    }

    /// <summary>
    /// Los requisitos de las capas que alcanzan a cada contrato del Centro: la del Centro, las exigencias de su Cliente empresarial,
    /// las de sus Actividades (Q-5) y las de sus riesgos Validados (CA-4: uno propuesto o descartado no suma). Cada contrato recibe
    /// solo las suyas: las exigencias de otro Cliente empresarial, o las Actividades de otro contrato del mismo Centro, no le
    /// alcanzan (CA-1). Un «No apto» ajeno del mismo Cliente empresarial pesa también en el contrato que no pide ese tipo
    /// (<see cref="ExigenciasDelCentro.BloqueaSinExigirlo"/>). En el nivel que lo pide, un «No apto» vigente bloquea mientras la equivalencia siga activa,
    /// aunque se archive cualquiera de los dos tipos. Lo de otro Cliente empresarial no tiene hoy efecto observable: dos Clientes
    /// empresariales con contratos en el mismo Centro es un caso irrepresentable, porque la FK (TenantId, CentroId,
    /// ClienteEmpresarialId) contra (TenantId, Id, ClienteId) de Centro lo impide y la titularidad del Centro es inmutable
    /// (cambiar de titular es un Centro nuevo). El filtro se mantiene, con sus tests, por si ese invariante cambia algún día.
    /// Los requisitos de vehículo o máquina no entran. De las Actividades del contrato solo alcanzan las que cuentan en él en
    /// <paramref name="fecha"/> (<see cref="ActividadCuentaEn"/>, B15b-5): una anulada, una cerrada antes de esa fecha, una que
    /// empieza después no suman requisitos, ni una de un contrato que aún no ha empezado salvo con
    /// <paramref name="ignorarInicioDelContrato"/> (IN-08).
    /// Si aún no se conoce el día de proceso, se cargan todas las capas candidatas y se aplica la misma
    /// regla de vigencia en memoria después de leer el reloj, sin volver a consultar la configuración.
    /// </summary>
    /// <param name="noAptos">
    /// Los «No apto» del Centro, solo en la aptitud: bloquean aunque el contrato valorado no pida el certificado. Se lee también lo que
    /// pedían los contratos donde se presentaron, hoy o antes, por la vigencia que les fijaban; eso no los hace contar.
    /// </param>
    internal static async Task<Func<DateOnly, ExigenciasDelCentro>> PrepararExigenciasAsync(
        IContratosAccesoQueryContext contratosContext, IPlantillasRequisitosQueryContext plantillasContext,
        ITiposDocumentoQueryContext tiposContext, Guid? centroId, IReadOnlyList<ContratoAcceso> contratos,
        DateOnly? fecha, bool ignorarInicioDelContrato, CancellationToken cancellationToken, bool soloDefinicion = false,
        RequisitoPlantilla? propuestaGeneral = null, IReadOnlyCollection<IEvidenciaValorable>? noAptos = null,
        IReadOnlyCollection<IEvidenciaValorable>? evidenciasDelLote = null,
        IEnumerable<(Guid Contrato, Guid Trabajador)>? sujetos = null)
    {
        if (propuestaGeneral is not null && !soloDefinicion)
            throw new ArgumentException("La propuesta solo sirve para la previa de edición.", nameof(propuestaGeneral));
        var faltan = (noAptos ?? []).Select(e => e.ContratoAccesoId).Except(contratos.Select(c => c.Id)).ToList();
        if (faltan.Count > 0)
            contratos = [.. contratos, .. await contratosContext.ContratosAcceso.AsNoTracking().Where(c => faltan.Contains(c.Id)).ToListAsync(cancellationToken)];
        var contratoIds = contratos.Select(c => c.Id).ToList();
        var (actividades, riesgos) = await ActividadesYRiesgosAsync(contratosContext, contratoIds, cancellationToken);

        ContratoParaCapas ParaCapas(ContratoAcceso contrato, DateOnly? dia) => ParaCapasDe(contrato,
            actividades[contrato.Id].Where(a => dia is null || ActividadCuentaEn(a, contrato, dia.Value, ignorarInicioDelContrato)),
            actividades[contrato.Id], riesgos[contrato.Id]);

        var candidatos = contratos.Select(c => ParaCapas(c, fecha)).ToList();
        var centros = contratos.ToDictionary(c => c.Id, c => centroId ?? c.CentroId);
        var requisitosDe = await CapasDeAsync(plantillasContext, c => centros[c.Id], candidatos, cancellationToken, propuestaGeneral);
        var capas = candidatos.ToDictionary(c => c.Id, requisitosDe);
        IReadOnlyDictionary<Guid, IReadOnlyList<RequisitoEnCapa>> CapasEn(DateOnly dia) =>
            contratos.ToDictionary(c => c.Id, c => requisitosDe(ParaCapas(c, dia)));

        Dictionary<Guid, IReadOnlyList<CapaDeSiempre>>? capasDeSiempre = null;
        if (noAptos is { Count: > 0 })
        {
            // Un riesgo Validado ya no se descarta. Las Actividades anuladas se quitan abajo: no llegaron a contar ningún día.
            var deSiempre = contratos.Select(c => new ContratoParaCapas(c.Id, c.ClienteEmpresarialId, actividades[c.Id]
                .Select(a => a.ActividadId).ToList(),
                riesgos[c.Id].Select(r => r.RiesgoId).ToList(), c.OrdenAltaRequisitos)).ToList();
            var requisitosDeSiempre = await CapasDeAsync(plantillasContext, c => centros[c.Id], deSiempre, cancellationToken, conRetirados: true);
            capasDeSiempre = contratos.Zip(deSiempre).ToDictionary(x => x.First.Id,
                IReadOnlyList<CapaDeSiempre> (x) => requisitosDeSiempre(x.Second).SelectMany(capa => capa.ActividadId is { } actividadId
                    ? actividades[x.First.Id].Where(a => a.ActividadId == actividadId && !a.EstaAnulada)
                        .Select(a => new CapaDeSiempre(capa, a.PrimerDiaEfectivo(x.First), a.VigenteHasta))
                    : [new CapaDeSiempre(capa, x.First.FechaInicio, null)]).ToList());
        }

        var individuales = await PerfilesDelLote.CapasAsync(plantillasContext, contratos,
            sujetos ?? (evidenciasDelLote ?? []).Where(e => e.TrabajadorOrigenId.HasValue)
                .Select(e => (e.ContratoAccesoId, e.TrabajadorOrigenId!.Value)), propuestaGeneral, cancellationToken);
        return await LeerExigenciasAsync(plantillasContext, tiposContext, capas, contratoIds, cancellationToken,
            fecha is null ? CapasEn : null, soloDefinicion, contratos.ToDictionary(c => c.Id, c => c.ClienteEmpresarialId),
            noAptos?.Select(e => e.TipoDocumentoId).Distinct().ToList(), capasDeSiempre,
            contratos.ToDictionary(c => c.Id, c => c.FechaCierreReal < c.FechaFin || c.FechaFin is null ? c.FechaCierreReal : c.FechaFin),
            evidenciasDelLote, individuales);
    }

    internal static async Task<HashSet<Guid>> ContratosDeLaPreviaAsync(IContratosAccesoQueryContext contexto,
        List<ContratoAcceso> contratos, PlantillaRequisitos plantilla, DateOnly dia, CancellationToken ct)
    {
        if (contratos.Count == 0) return [];
        var (actividades, riesgos) = await ActividadesYRiesgosAsync(contexto, contratos.Select(c => c.Id).ToList(), ct);
        return contratos.Where(c => (plantilla.CentroId is null || plantilla.CentroId == c.CentroId)
                && PlantillasQueAlcanzanContrato.Alcanza(plantilla.Tipo, plantilla.ClienteEmpresarialId,
                    plantilla.ActividadId, plantilla.RiesgoId, c.ClienteEmpresarialId,
                    actividades[c.Id].Where(a => ActividadCuentaEn(a, c, dia, false)).Select(a => a.ActividadId).ToArray(),
                    riesgos[c.Id].Select(r => r.RiesgoId).ToArray()))
            .Select(c => c.Id).ToHashSet();
    }

    private static async Task<(ILookup<Guid, ActividadContrato> Actividades, ILookup<Guid, RiesgoContrato> RiesgosValidados)>
        ActividadesYRiesgosAsync(IContratosAccesoQueryContext contratosContext, List<Guid> contratoIds, CancellationToken cancellationToken) =>
        ((await contratosContext.ActividadesContrato.AsNoTracking()
                .Where(a => contratoIds.Contains(a.ContratoAccesoId))
                .ToListAsync(cancellationToken))
            .ToLookup(a => a.ContratoAccesoId),
        (await contratosContext.RiesgosContrato.AsNoTracking()
                .Where(r => contratoIds.Contains(r.ContratoAccesoId) && r.Validado)
                .ToListAsync(cancellationToken))
            .ToLookup(r => r.ContratoAccesoId));

    /// <summary>
    /// El contrato con las Actividades que cuentan en él y sus riesgos Validados, y desde cuándo le alcanza cada uno. Si la misma
    /// Actividad está dos veces (una acaba y otra empieza después), manda la última.
    /// </summary>
    private static ContratoParaCapas ParaCapasDe(ContratoAcceso contrato, IEnumerable<ActividadContrato> cuentan,
        IEnumerable<ActividadContrato> todas, IEnumerable<RiesgoContrato> riesgosValidados)
    {
        var porActividad = cuentan.GroupBy(a => a.ActividadId)
            .ToDictionary(g => g.Key, g => ActividadContrato.AnadidaDesdeUtc(g.MaxBy(a => a.VigenteDesde ?? DateOnly.MinValue)!, todas));
        var porRiesgo = riesgosValidados.GroupBy(r => r.RiesgoId)
            .ToDictionary(g => g.Key, g => g.Min(r => r.ValidadoEnUtc ?? r.CreadoEnUtc));
        return new(contrato.Id, contrato.ClienteEmpresarialId, porActividad.Keys, porRiesgo.Keys, contrato.OrdenAltaRequisitos)
        {
            ActividadDesdeUtc = porActividad,
            RiesgoDesdeUtc = porRiesgo
        };
    }

    /// <summary>
    /// Si entre <paramref name="desdeUtc"/> y <paramref name="hastaUtc"/> el contrato empezó a pedir un documento específico que
    /// cubre este tipo, en un «Incluir» (<see cref="ResolucionRequisitosPorCapas.EmpezoAPedirseEspecifico"/>) o en una de sus
    /// plantillas (<see cref="RequisitoEnCapa.PideEspecificoDesdeUtc"/>), también si su Actividad empieza otro día. Lo decidido en el
    /// primer instante no se decidió con esa exigencia. Sin mirar el sujeto ni los «No aplica»: el coste es decidir otra vez.
    /// </summary>
    internal static async Task<bool> EmpezoAPedirseEspecificoAsync(
        IContratosAccesoQueryContext contratosContext, IPlantillasRequisitosQueryContext plantillasContext, Guid contratoAccesoId,
        Guid tipoDocumentoId, DateTime desdeUtc, DateTime hastaUtc, CancellationToken cancellationToken)
    {
        var ajustes = await plantillasContext.AjustesRequisitoContrato.AsNoTracking()
            .Where(a => a.ContratoAccesoId == contratoAccesoId && a.TipoDocumentoId == tipoDocumentoId)
            .ToListAsync(cancellationToken);
        if (ResolucionRequisitosPorCapas.EmpezoAPedirseEspecifico(ajustes, tipoDocumentoId, desdeUtc, hastaUtc))
            return true;

        var contrato = await contratosContext.ContratosAcceso.AsNoTracking()
            .SingleOrDefaultAsync(c => c.Id == contratoAccesoId, cancellationToken);
        if (contrato is null)
            return false;
        var (actividades, riesgos) = await ActividadesYRiesgosAsync(contratosContext, [contratoAccesoId], cancellationToken);
        var dia = DiaDeNegocio.De(hastaUtc);
        var delContrato = actividades[contratoAccesoId].ToList();
        var alcance = ParaCapasDe(contrato, delContrato.Where(a => !a.EstaAnulada && (a.VigenteHasta is null || a.VigenteHasta >= dia)),
            delContrato, riesgos[contratoAccesoId]);
        var capasDe = await CapasDeAsync(plantillasContext, _ => contrato.CentroId, [alcance], cancellationToken);
        var nuevos = capasDe(alcance)
            .Where(c => c.PideEspecificoDesdeUtc is { } corte && corte > desdeUtc && corte <= hastaUtc)
            .Select(c => c.Requisito).ToList();
        if (nuevos.Count == 0 || nuevos.Any(r => r.TipoDocumentoId == tipoDocumentoId))
            return nuevos.Count > 0;
        var requisitoIds = nuevos.Select(r => r.Id).ToList();
        return await plantillasContext.EquivalenciasDocumentales.AsNoTracking().AnyAsync(
            e => e.Activa && e.TipoDocumentoId == tipoDocumentoId && requisitoIds.Contains(e.RequisitoId), cancellationToken);
    }

    /// <summary>
    /// Si una Actividad del contrato cuenta en él en <paramref name="fecha"/> (B15b-5): su ventana propia cubre ese día
    /// (<see cref="ActividadContrato.EstaVigenteEn"/>: no anulada, ya empezada y sin acabar) y el contrato ya había empezado
    /// (<see cref="ActividadContrato.PrimerDiaEfectivo"/>), porque antes de que empiece el contrato no vale nada en él. El fin y el
    /// estado del contrato no se miran aquí: los decide quien elige los contratos (<see cref="ContratosQueCuentanAsync"/> en la
    /// aptitud). Con un contrato ya empezado es la regla de la lectura del Tenant TEC (<c>app_inbound_tec_requerimientos</c>), que
    /// solo lee contratos vigentes hoy; el test de paridad de integración la usa para cargar las capas del Tenant TCE.
    /// Con <paramref name="ignorarInicioDelContrato"/> (el simulador «qué se le pedirá», IN-08, y la lectura de requisitos de un contrato) no se exige que el contrato haya
    /// empezado: las Actividades de un contrato que aún no ha empezado se valoran en su <see cref="ContratoAcceso.FechaInicio"/>
    /// (el más tardío entre <paramref name="fecha"/> y el inicio del contrato: lo que se le pedirá cuando empiece), así que una sin
    /// primer día propio y una con primer día propio igual al inicio cuentan las dos. Con un contrato ya empezado, los dos modos dan
    /// lo mismo y la fecha sigue siendo <paramref name="fecha"/>.
    /// </summary>
    internal static bool ActividadCuentaEn(
        ActividadContrato actividad, ContratoAcceso contrato, DateOnly fecha, bool ignorarInicioDelContrato)
    {
        var dia = ignorarInicioDelContrato && contrato.FechaInicio > fecha ? contrato.FechaInicio : fecha;
        return actividad.EstaVigenteEn(dia) && actividad.PrimerDiaEfectivo(contrato) <= dia;
    }

    /// <summary>
    /// Lo que decide a qué capas alcanza un contrato, sea guardado o hipotético (IN-08): su Cliente empresarial, sus Actividades
    /// (de uno guardado, las que cuentan en la fecha de valoración) y sus riesgos Validados.
    /// </summary>
    public sealed record ContratoParaCapas(
        Guid Id, Guid ClienteEmpresarialId, IReadOnlyCollection<Guid> ActividadIds, IReadOnlyCollection<Guid> RiesgoIdsValidados,
        long? OrdenAltaRequisitos = null)
    {
        /// <summary>Desde cuándo le alcanza cada Actividad y cada riesgo; vacío en uno hipotético, que no valora evidencias.</summary>
        internal IReadOnlyDictionary<Guid, DateTime> ActividadDesdeUtc { get; init; } = new Dictionary<Guid, DateTime>();
        internal IReadOnlyDictionary<Guid, DateTime> RiesgoDesdeUtc { get; init; } = new Dictionary<Guid, DateTime>();
    }

    /// <summary>
    /// Los requisitos de las plantillas que alcanzan a cada contrato del lote, con el único criterio
    /// de qué plantilla alcanza a un contrato (<see cref="PlantillasQueAlcanzanContrato"/>): una sola lectura con la unión de los
    /// contratos y, después, el reparto de cada plantilla a los contratos a los que alcanza. Con <paramref name="conRetirados"/>,
    /// también las plantillas y los requisitos que ya se retiraron: no se exigen, solo dicen qué vigencia fijaron.
    /// </summary>
    private static async Task<Func<ContratoParaCapas, IReadOnlyList<RequisitoEnCapa>>> CapasDeAsync(
        IPlantillasRequisitosQueryContext plantillasContext, Func<ContratoParaCapas, Guid> centroDe, IReadOnlyList<ContratoParaCapas> contratos,
        CancellationToken cancellationToken, RequisitoPlantilla? propuestaGeneral = null, bool conRetirados = false)
    {
        var centroIds = contratos.Select(centroDe).Distinct().ToList();
        var clientesEmpresariales = contratos.Select(c => c.ClienteEmpresarialId).Distinct().ToList();
        var actividadIds = contratos.SelectMany(c => c.ActividadIds).Distinct().ToList();
        var riesgoIds = contratos.SelectMany(c => c.RiesgoIdsValidados).Distinct().ToList();

        var plantillas = await PlantillasQueAlcanzanContrato
            .Filtrar(plantillasContext.PlantillasRequisitos, centroIds, clientesEmpresariales, actividadIds, riesgoIds, conRetirados)
            .Select(p => new PlantillaEnCapa(p.Id, p.Tipo, p.CentroId, p.ClienteEmpresarialId, p.ActividadId, p.RiesgoId, p.Activa))
            .ToListAsync(cancellationToken);
        var requisitos = new List<RequisitoPlantilla>();
        if (plantillas.Count > 0)
        {
            var plantillaIds = plantillas.Select(p => p.Id).ToList();
            requisitos = await plantillasContext.RequisitosPlantilla
                .Where(r => plantillaIds.Contains(r.PlantillaId) && (conRetirados || r.Activo) && r.Entidad != EntidadRequisito.VehiculoOMaquina)
                .ToListAsync(cancellationToken);
        }

        var plantillaPorId = plantillas.ToDictionary(p => p.Id);
        // Las capas comunes se reparten por Cliente empresarial, Actividad o riesgo. Cada contrato
        // solo recorre esas capas y su propio Centro. La resolución ordena por capa e Id de requisito.
        var porCentro = requisitos.ToLookup(r =>
        {
            var p = plantillaPorId[r.PlantillaId];
            return p.Tipo == TipoPlantillaRequisitos.DeCentro ? p.CentroId : null;
        });
        bool Alcanza(PlantillaEnCapa p, ContratoParaCapas c) => PlantillasQueAlcanzanContrato.Alcanza(
            p.Tipo, p.ClienteEmpresarialId, p.ActividadId, p.RiesgoId, c.ClienteEmpresarialId, c.ActividadIds, c.RiesgoIdsValidados);
        return c => porCentro[centroDe(c)].Concat(porCentro[null])
            .Where(r => Alcanza(plantillaPorId[r.PlantillaId], c))
            .Select(r => new RequisitoEnCapa(
                propuestaGeneral is not null && propuestaGeneral.Id == r.Id && propuestaGeneral.PlantillaId == r.PlantillaId
                    && propuestaGeneral.TenantId == r.TenantId ? propuestaGeneral
                    : c.OrdenAltaRequisitos is { } alta ? r.HistorialEdiciones.ParaContrato(r, alta) : r,
                plantillaPorId[r.PlantillaId].Tipo)
            {
                ActividadId = plantillaPorId[r.PlantillaId].ActividadId,
                Retirado = !r.Activo || !plantillaPorId[r.PlantillaId].Activa,
                AlcanzaDesdeUtc = AlcanzaDesde(plantillaPorId[r.PlantillaId], c)
            })
            .ToList();

        static DateTime? AlcanzaDesde(PlantillaEnCapa p, ContratoParaCapas c) =>
            p.Tipo == TipoPlantillaRequisitos.PorActividad && p.ActividadId is { } a && c.ActividadDesdeUtc.TryGetValue(a, out var anadida) ? anadida
            : p.Tipo == TipoPlantillaRequisitos.PorRiesgo && p.RiesgoId is { } r && c.RiesgoDesdeUtc.TryGetValue(r, out var validado) ? validado
            : null;
    }

    /// <summary>De una plantilla, lo que decide a qué contratos alcanza.</summary>
    private sealed record PlantillaEnCapa(
        Guid Id, TipoPlantillaRequisitos Tipo, Guid? CentroId, Guid? ClienteEmpresarialId, Guid? ActividadId, Guid? RiesgoId, bool Activa);

    /// <summary>
    /// Evalúa cada requisito exigido con todos sus niveles y se queda con el peor. Cada nivel elige su mejor evidencia con
    /// su propia vigencia y tolerancia («Cubre N niveles», Q13). Un nivel acepta
    /// las evidencias de su tipo y de las equivalencias que acreditan. Las demás solo aportan un «No apto» vigente.
    /// Un requisito sin niveles («No aplica» en todos) sale Apto, sin fecha y
    /// marcado <see cref="RequisitoValorado.NoAplica"/>, también ante un «No apto» ajeno de su tipo (Q12).
    /// Las <paramref name="conclusiones"/> médicas del Trabajador en el Centro, las de este contrato incluidas, solo dicen qué
    /// «No apto» ha levantado un «Apto» posterior. Sin ellas no se levanta ninguno.
    /// </summary>
    public static List<RequisitoValorado> Evaluar(
        IReadOnlyList<RequisitoExigido> exigidos, IReadOnlyList<IEvidenciaValorable> delSujeto, DateOnly hoy, SujetoDelRequisitoInbound sujeto,
        IReadOnlySet<Guid>? ajenas = null, ParticipacionContratoAcceso? participacion = null, ContratoAcceso? contrato = null,
        IReadOnlyCollection<IEvidenciaValorable>? conclusiones = null) =>
        exigidos
            .Select(efectivo =>
            {
                if (efectivo.NoAplica)
                {
                    return new RequisitoValorado(
                        efectivo.Nombre, sujeto, new ResultadoRequisito(EstadoAptitudInbound.Apto, null, null), RevelaSalud: false,
                        HayRechazada: false, NoAplica: true);
                }

                bool HayConclusion(IReadOnlySet<Guid> tipos) =>
                    delSujeto.Any(e => e.SoloConclusionAptitud && tipos.Contains(e.TipoDocumentoId));

                // R-6 se decide para el requisito entero con los tipos que acreditan. Una equivalencia que solo puede
                // bloquear no cambia la tolerancia del tipo propio.
                var acreditaConSalud = efectivo.Niveles.Any(x => x.RevelaSalud || HayConclusion(x.Tipos));
                var porNivel = efectivo.Niveles
                    .Select(x =>
                    {
                        var delTipo = delSujeto.Where(e => x.Tipos.Contains(e.TipoDocumentoId)
                            || (x.TiposSoloBloqueo?.Contains(e.TipoDocumentoId) == true
                                && EvidenciasInboundProyeccion.EstaAceptada(e) && Bloquea(x, e, conclusiones, hoy))).ToList();
                        // IN-48: la identidad y la protección de salud se calculan con todas las evidencias.
                        // Validar después una subida antigua no la rehabilita. Un «No apto» sigue bloqueando.
                        // Al valorar el contrato completo, cada evidencia tiene el corte de su Participación vigente.
                        delTipo.RemoveAll(e => !EsNoApto(e)
                            && (participacion ?? contrato?.ParticipacionVigenteDe(e.TenantOrigenId, hoy))?.AdmiteSubida(e.SubidoEnUtc) == false);
                        // Solo la sustitución explícita releva una aceptación. Dos evidencias independientes
                        // siguen pudiendo cubrir niveles distintos. No se retira ningún bloqueo de salud.
                        SustitucionesInbound.RetirarAnteriores(delTipo);
                        delTipo.RemoveAll(e => EvidenciasInboundProyeccion.EstaAceptada(e) && x.AceptadaAntesDePedirla(e));
                        // Después de resolver sustituciones para no rehabilitar una versión anterior.
                        // La revisión no retira un «No apto» que siga bloqueando.
                        var pendiente = delTipo.RemoveAll(e => e is EvidenciaValorable { EnRevisionDeIdentidad: true }
                            && EvidenciasInboundProyeccion.EstaAceptada(e) && !EsNoApto(e)) != 0;
                        var rechazada = false;
                        if (x.Revalidaciones is not null)
                        {
                            delTipo.RemoveAll(e =>
                            {
                                var activa = participacion ?? contrato?.ParticipacionVigenteDe(e.TenantOrigenId, hoy);
                                var restriccion = x.Restriccion(e, activa?.Id);
                                pendiente |= restriccion == RestriccionCobertura.Pendiente
                                    && Valorar(x, e, hoy).Estado != EstadoAptitudInbound.NoApto;
                                rechazada |= restriccion == RestriccionCobertura.Rechazada;
                                return restriccion != RestriccionCobertura.Ninguna;
                            });
                        }
                        // R-6: la tolerancia nunca se aplica a la aptitud médica, tampoco cuando lo dice la marca de la evidencia y
                        // no el tipo del Tenant TCE.
                        var exigido = acreditaConSalud ? x with { ToleranciaDias = 0 } : x;
                        var resultado = MejorDe(
                            exigido, delTipo.Where(EvidenciasInboundProyeccion.EstaAceptada).ToList(),
                            ajenas ?? new HashSet<Guid>(), conclusiones, hoy);
                        return (Resultado: resultado, HayRechazada: rechazada || delTipo.Any(EvidenciasInboundProyeccion.EstaRechazada),
                            EnRevision: pendiente && resultado.Estado == EstadoAptitudInbound.NoApto);
                    })
                    .ToList();
                var peor = PeorNivel(porNivel, n => n.Resultado).Resultado;
                // Un equivalente médico que solo bloquea protege todos los NoApto, incluso sin evidencia del Trabajador.
                // Un Apto o EnTolerancia conserva la fecha del tipo que sí lo acredita.
                var revelaSalud = acreditaConSalud || (peor.Estado == EstadoAptitudInbound.NoApto
                    && (efectivo.SoloBloqueoRevelaSalud
                        || efectivo.Niveles.Any(x => x.TiposSoloBloqueo is { } tipos && HayConclusion(tipos))));
                // El estado procede de un «No apto» ajeno solo si todos los niveles que lo fijan lo deben a uno ajeno: si otro
                // nivel ya lo deja igual por lo propio, procede de lo propio (la misma regla que entre requisitos en la aptitud).
                if (peor.ContratoAjenoId is not null
                    && porNivel.Any(n => n.Resultado.Estado == peor.Estado && n.Resultado.ContratoAjenoId is null))
                    peor = peor with { ContratoAjenoId = null };
                return new RequisitoValorado(efectivo.Nombre, sujeto, peor, revelaSalud, !revelaSalud && porNivel.Any(n => n.HayRechazada),
                    Tratamiento: participacion?.TratamientoCorte)
                {
                    EsReconocimientoMedico = efectivo.EsReconocimientoMedico,
                    HayRevalidacionPendiente = !revelaSalud && porNivel.Any(n => n.EnRevision),
                    PorNoAptoVigente = porNivel.Any(n => n.Resultado.PorNoAptoVigente),
                    TiposPorNivelBloqueado = revelaSalud || peor.Estado != EstadoAptitudInbound.NoApto ? []
                        : efectivo.Niveles.Where((_, i) => porNivel[i].Resultado.Estado == EstadoAptitudInbound.NoApto && !porNivel[i].EnRevision)
                            .Select(n => n.Tipos).ToArray()
                };
            })
            .ToList();

    /// <summary>
    /// El mejor resultado de un requisito con las evidencias Aceptadas del sujeto, propias y «No apto» ajenos (<paramref name="ajenas"/>,
    /// los ids de estos últimos). Si los ajenos cambian el estado respecto de evaluar solo lo propio, el resultado lleva el contrato
    /// del «No apto» ajeno que lo provoca: el que bloquea y, si no hay, el de la emisión más reciente (el que fija el corte).
    /// </summary>
    private static ResultadoRequisito MejorDe(
        NivelRequisitoExigido exigido, IReadOnlyList<IEvidenciaValorable> candidatas, IReadOnlySet<Guid> ajenas,
        IReadOnlyCollection<IEvidenciaValorable>? conclusiones, DateOnly hoy)
    {
        var conAjenas = Calcular(exigido, candidatas, conclusiones, hoy);
        var delTipoAjenas = candidatas.Where(e => ajenas.Contains(e.Id)).ToList();
        if (delTipoAjenas.Count == 0)
            return conAjenas;

        var soloPropias = Calcular(exigido, candidatas.Where(e => !ajenas.Contains(e.Id)).ToList(), conclusiones, hoy);
        if (soloPropias.Estado == conAjenas.Estado)
            return conAjenas;

        // El que bloquea (vigente) y, si ninguno bloquea, el que fija el corte (el de emisión más reciente); a igualdad, el de menor Id.
        var bloqueantes = delTipoAjenas.Where(e => Bloquea(exigido, e, conclusiones, hoy)).ToList();
        var entre = bloqueantes.Count > 0 ? bloqueantes : delTipoAjenas;
        var emisionMasReciente = entre.Max(e => e.FechaEmision);
        var provoca = entre.Where(e => e.FechaEmision == emisionMasReciente).OrderBy(e => e.Id).First();
        return conAjenas with { ContratoAjenoId = provoca.ContratoAccesoId };
    }

    private static ResultadoRequisito Calcular(NivelRequisitoExigido exigido, IReadOnlyList<IEvidenciaValorable> lista,
        IReadOnlyCollection<IEvidenciaValorable>? conclusiones, DateOnly hoy)
    {
        if (lista.Count == 0)
            return new ResultadoRequisito(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.SinDocumentoValidado, null);

        // Un «No apto» transcrito, Aceptado y vigente bloquea al Trabajador (decisión del 2026-11-17, P3, punto 2) salvo que un
        // «Apto» posterior del mismo tipo lo haya levantado (decisión del 2026-12-26). Si ya caducó o está levantado, compite
        // como cualquier otra evidencia (sin acreditar nada).
        if (lista.Any(e => Bloquea(exigido, e, conclusiones, hoy)))
            return new ResultadoRequisito(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.NoAcreditado, null) { PorNoAptoVigente = true };

        // Lectura que falla cerrado de la misma regla (decisión del 2026-11-17, P3, revisión, punto 1): con un «No apto»
        // Aceptado, vigente o ya caducado, solo acredita un apto emitido después de él. Un apto anterior, o emitido el mismo día,
        // no revive cuando el «No apto» caduca ni cuando lo levanta el de otro contrato. La vigencia del «No apto» no cambia (D4, sin tolerancia).
        var noAptos = lista.Where(EsNoApto).ToList();
        if (noAptos.Count > 0)
        {
            var corte = noAptos.Max(e => e.FechaEmision);
            lista = lista.Where(e => EsNoApto(e) || e.FechaEmision > corte).ToList();
        }

        return MejorEvidencia(lista, e => Valorar(exigido, e, hoy)).Resultado;
    }

    /// <summary>La evidencia que mejor cubre un nivel. A igualdad de estado, la que vence más tarde.</summary>
    internal static (T Evidencia, ResultadoRequisito Resultado) MejorEvidencia<T>(
        IEnumerable<T> candidatas, Func<T, ResultadoRequisito> valorar) =>
        candidatas.Select(e => (Evidencia: e, Resultado: valorar(e)))
            .OrderBy(e => Rango(e.Resultado))
            .ThenByDescending(e => e.Resultado.Vencimiento ?? DateOnly.MaxValue)
            .First();

    /// <summary>El nivel más restrictivo. A igualdad de estado, el que vence antes.</summary>
    internal static T PeorNivel<T>(IEnumerable<T> niveles, Func<T, ResultadoRequisito> resultado) =>
        niveles.OrderByDescending(n => Rango(resultado(n)))
            .ThenBy(n => resultado(n).Vencimiento ?? DateOnly.MaxValue)
            .First();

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

    private static ResultadoRequisito Valorar(NivelRequisitoExigido exigido, IEvidenciaValorable evidencia, DateOnly hoy)
    {
        // Una conclusión «No apto» transcrita no acredita nada, aunque la evidencia esté Aceptada y en plazo: solo se sabe
        // que no acredita, no por qué.
        if (EsNoApto(evidencia) || evidencia is { SoloConclusionAptitud: true, ConclusionAptitud: null })
            return new ResultadoRequisito(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.NoAcreditado, null);

        // Con varias vigencias (un N1 con un «Modificar» que solo puede endurecerlo, B-15b), la que peor deja la evidencia; a
        // igualdad, la que vence antes.
        var tolerancia = exigido.TiposSinTolerancia.Contains(evidencia.TipoDocumentoId) ? 0 : exigido.ToleranciaDias;
        return ValorarVigencias(exigido.Vigencias, tolerancia, evidencia.FechaEmision, evidencia.FechaVencimiento, hoy);
    }

    /// <summary>La vigencia más exigente para las fechas transcritas de una evidencia.</summary>
    internal static ResultadoRequisito ValorarVigencias(
        IEnumerable<VigenciaNivel> vigencias, int tolerancia, DateOnly emision, DateOnly? vencimiento, DateOnly hoy) =>
        PeorNivel(vigencias.Select(vigencia => ValorarCon(vigencia, tolerancia, emision, vencimiento, hoy)), r => r);

    private static ResultadoRequisito ValorarCon(
        VigenciaNivel vigencia, int tolerancia, DateOnly emision, DateOnly? vencimiento, DateOnly hoy)
    {
        if (VencimientoDe(vigencia, emision, vencimiento) is not { } dia)
        {
            return vigencia.Modo == ModoVigenciaRequisito.SinVencimiento
                ? new ResultadoRequisito(EstadoAptitudInbound.Apto, null, null)
                : new ResultadoRequisito(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.SinFechaDeVencimiento, null);
        }

        if (hoy.DayNumber <= dia.DayNumber)
            return new ResultadoRequisito(EstadoAptitudInbound.Apto, null, dia);
        if (hoy.DayNumber <= dia.DayNumber + tolerancia)
            return new ResultadoRequisito(EstadoAptitudInbound.EnTolerancia, null, dia);
        return new ResultadoRequisito(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.Vencido, dia);
    }

    /// <summary>
    /// El vencimiento de la evidencia para una vigencia del nivel (D4, sin cambios): con «Fija N meses», la fecha más temprana
    /// entre la emisión más N meses y la del documento; con «Sin vencimiento» o «Lo pone el documento», la del documento si la trae.
    /// </summary>
    private static DateOnly? VencimientoDe(VigenciaNivel vigencia, DateOnly emision, DateOnly? vencimiento) =>
        vigencia.Modo switch
        {
            ModoVigenciaRequisito.Fija => MasTemprana(
                vigencia.Meses is { } meses ? emision.AddMonths(meses) : null, vencimiento),
            _ => vencimiento,
        };

    /// <summary>
    /// Una conclusión «No apto» transcrita sigue vigente hasta su vencimiento, sin tolerancia (R-6). Sin fecha que la caduque
    /// (el requisito no la fija y el documento no la trae) se da por vigente: falla cerrado. Con varias vigencias, sigue vigente
    /// mientras lo esté con alguna.
    /// </summary>
    private static bool EsNoAptoVigente(NivelRequisitoExigido exigido, IEvidenciaValorable evidencia, DateOnly hoy) =>
        EsNoApto(evidencia) && EsNoAptoVigente(exigido.Vigencias, evidencia, hoy);

    /// <summary>La misma vigencia para una evidencia que ya se sabe «No apto». Sin ninguna vigencia fijada, cuenta la del documento.</summary>
    internal static bool EsNoAptoVigente(IReadOnlyList<VigenciaNivel> vigencias, IEvidenciaValorable noApto, DateOnly hoy) =>
        vigencias.Count == 0
            ? VigenteSinTolerancia(noApto.FechaVencimiento, hoy)
            : vigencias.Any(v => VigenteSinTolerancia(VencimientoDe(v, noApto.FechaEmision, noApto.FechaVencimiento), hoy));

    private static bool Bloquea(NivelRequisitoExigido exigido, IEvidenciaValorable evidencia,
        IReadOnlyCollection<IEvidenciaValorable>? conclusiones, DateOnly hoy) =>
        EsNoAptoVigente(exigido, evidencia, hoy) && !EstaRelevado(exigido.Vigencias, evidencia, conclusiones ?? [], hoy);

    /// <summary>
    /// Si un «Apto» levanta ese «No apto» (decisión del 2026-12-26, «el nuevo manda»): del mismo tipo de documento, Trabajador y
    /// Tenant TEC, emitido después de todos sus «No apto» Aceptados, y vigente sin tolerancia con las mismas vigencias que miden el
    /// «No apto». El mismo día no basta. «Apto con restricciones» cuenta como «Apto», igual que al acreditar. Se calcula en cada
    /// lectura: si el «Apto» se rechaza, se retira o vence con el «No apto» aún vigente, este vuelve a bloquear. Falla cerrado
    /// donde falta una fecha: si alguna vigencia la toma del documento, o ninguna está fijada, el «Apto» tiene que traerla.
    /// </summary>
    internal static bool EstaRelevado(IReadOnlyList<VigenciaNivel> vigencias, IEvidenciaValorable noApto,
        IReadOnlyCollection<IEvidenciaValorable> conclusiones, DateOnly hoy)
    {
        var suyas = conclusiones.Where(e => e.TipoDocumentoId == noApto.TipoDocumentoId
            && e.TrabajadorOrigenId == noApto.TrabajadorOrigenId && e.TenantOrigenId == noApto.TenantOrigenId).ToLookup(EsNoApto);
        var ultimo = suyas[true].Append(noApto).Max(e => e.FechaEmision);
        IReadOnlyList<VigenciaNivel> conQueSeMide = vigencias.Count > 0 ? vigencias : [new(ModoVigenciaRequisito.LaPoneElDocumento, null)];
        return suyas[false].Any(e => e.ConclusionAptitud is not null && e.FechaEmision > ultimo
            && ValorarVigencias(conQueSeMide, 0, e.FechaEmision, e.FechaVencimiento, hoy).Estado == EstadoAptitudInbound.Apto);
    }

    private static bool VigenteSinTolerancia(DateOnly? vencimiento, DateOnly hoy) =>
        vencimiento is not { } dia || hoy.DayNumber <= dia.DayNumber;

    internal static readonly Expression<Func<EvidenciaInbound, bool>> NoAptoEnConsulta =
        e => e.SoloConclusionAptitud && e.ConclusionAptitud == ConclusionAptitud.NoApto;

    /// <summary>La misma pregunta que <see cref="NoAptoEnConsulta"/>, sobre una evidencia ya leída.</summary>
    public static bool EsNoApto(IEvidenciaValorable evidencia) =>
        evidencia.SoloConclusionAptitud && evidencia.ConclusionAptitud == ConclusionAptitud.NoApto;

    internal readonly record struct Certificado(
        Guid ContratoId, Guid OriginalId, Guid TipoId, Guid? TrabajadorId, DateOnly Emision, DateOnly? Vencimiento);

    // IN-48: solo para los «No apto» sin fecha de subida.
    // Se resuelven las capas en lote. Si ningún nivel fija su vigencia, se conserva la del Documento.
    public static async Task<HashSet<(Guid ContratoId, Guid OriginalId)>> BloqueadosPorVigenciaAsync(
        IContratosAccesoQueryContext contratos, IPlantillasRequisitosQueryContext plantillas,
        ITiposDocumentoQueryContext tipos, IReadOnlyList<Certificado> candidatos, DateOnly hoy, CancellationToken ct)
    {
        var vigentes = candidatos.Where(c => VigenteSinTolerancia(c.Vencimiento, hoy)).ToList();
        if (vigentes.Count == 0)
            return [];

        var ids = vigentes.Select(c => c.ContratoId).Distinct().ToList();
        var porId = await contratos.ContratosAcceso.AsNoTracking().Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);
        var exigencias = await ExigidosAsync(contratos, plantillas, tipos, null, porId.Values.ToList(), hoy, false, ct,
            sujetos: vigentes.Where(c => c.TrabajadorId.HasValue).Select(c => (c.ContratoId, c.TrabajadorId!.Value)));
        var bloqueados = new HashSet<(Guid, Guid)>();
        foreach (var c in vigentes)
        {
            if (porId.TryGetValue(c.ContratoId, out var contrato))
            {
                var entidad = c.TrabajadorId.HasValue ? EntidadRequisito.Trabajador : EntidadRequisito.Empresa;
                var vigencias = exigencias.De(contrato, entidad, c.TrabajadorId)
                    .SelectMany(r => r.Niveles)
                    .Where(n => n.Tipos.Contains(c.TipoId) || n.TiposSoloBloqueo?.Contains(c.TipoId) == true)
                    .SelectMany(n => n.Vigencias).ToList();
                if (vigencias.Count > 0 && !vigencias.Any(v => VigenteSinTolerancia(VencimientoDe(v, c.Emision, c.Vencimiento), hoy)))
                    continue;
            }

            bloqueados.Add((c.ContratoId, c.OriginalId));
        }

        return bloqueados;
    }

    // Prefiltro SQL. La vigencia fija se comprueba después con las exigencias efectivas. Vale para cualquier «No apto», también el
    // Rechazado: si está en corrección, su original no se vuelve a registrar por aquí.
    public static Expression<Func<EvidenciaInbound, T>> ConPosibleBloqueoDeRevalidacion<T>(
        Expression<Func<EvidenciaInbound, bool, T>> proyeccion)
    {
        var evidencia = NoAptoEnConsulta.Parameters[0];
        return Expression.Lambda<Func<EvidenciaInbound, T>>(
            Expression.Invoke(proyeccion, evidencia, NoAptoEnConsulta.Body), evidencia);
    }

    private static DateOnly? MasTemprana(DateOnly? a, DateOnly? b) =>
        a is null ? b : b is null ? a : a < b ? a : b;
}
