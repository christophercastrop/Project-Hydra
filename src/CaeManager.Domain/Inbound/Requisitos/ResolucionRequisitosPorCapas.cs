using System.Collections.Frozen;
using System.Collections.Immutable;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using CaeManager.Domain.Trabajadores;

namespace CaeManager.Domain.Inbound.Requisitos;

/// <summary>
/// Un requisito de plantilla con la capa de la que sale (CA-1): la plantilla que lo pide. Quien llama pasa solo las capas que
/// alcanzan a ese contrato de acceso: la del Centro, las exigencias de su Cliente empresarial, las de sus Actividades y las de sus
/// riesgos Validados.
/// </summary>
public sealed record RequisitoEnCapa(RequisitoPlantilla Requisito, TipoPlantillaRequisitos Capa)
{
    public Guid? ActividadId { get; init; }

    /// <summary>Si la plantilla o el requisito ya se retiró. Uno así no se exige: solo dice qué vigencia fijó.</summary>
    public bool Retirado { get; init; }

    /// <summary>
    /// Desde cuándo alcanza esta capa al contrato, si pudo ser después de añadirse el requisito: el alta de su Actividad o la
    /// validación de su riesgo. Nulo en las del Centro y del Cliente empresarial, que no cambian en un contrato.
    /// </summary>
    public DateTime? AlcanzaDesdeUtc { get; init; }

    /// <summary>
    /// Desde cuándo pide esta capa su documento específico en el contrato (CA-16): cuando se añadió el requisito, que nace con su
    /// ámbito y solo puede pasar a general, o cuando la capa alcanzó al contrato si fue después. Nulo si lo pide general.
    /// </summary>
    public DateTime? PideEspecificoDesdeUtc => Requisito.AmbitoDocumento == AmbitoDocumentoRequisito.GeneralTec ? null
        : AlcanzaDesdeUtc is { } alcanza && alcanza > Requisito.CreadoEnUtc ? alcanza : Requisito.CreadoEnUtc;
}

/// <summary>Proyección de la lectura vigente para una simulación. No contiene el convenio ni otorga acceso al perfil.</summary>
public sealed record PerfilLeidoParaSimulacion(
    Guid TenantTceId, Guid ContratoAccesoId, Guid TenantTecId, Guid TrabajadorId,
    Guid PuestoId, IReadOnlyCollection<Guid> ActividadIds, IReadOnlyCollection<Guid> RiesgoIds);

/// <summary>Cómo vence un nivel: el modo y, con vigencia fija, los meses.</summary>
public sealed record VigenciaNivel
{
    public ModoVigenciaRequisito Modo { get; }
    public int? Meses { get; }

    public VigenciaNivel(ModoVigenciaRequisito modo, int? meses)
    {
        ReglasCatalogoBase.ValidarEnum(modo, nameof(modo));
        if ((modo == ModoVigenciaRequisito.Fija) != meses.HasValue)
            throw new ArgumentException("La vigencia en meses se indica si y solo si la vigencia es fija.", nameof(meses));
        if (meses is < 1 or > AtributosRequisito.VigenciaMaximaMeses)
            throw new ArgumentOutOfRangeException(nameof(meses), meses,
                $"La vigencia va de 1 a {AtributosRequisito.VigenciaMaximaMeses} meses.");

        Modo = modo;
        Meses = meses;
    }

    /// <summary>
    /// Si pasar de <paramref name="anterior"/> a esta vigencia es al menos igual de exigente con cualquier evidencia que lleve
    /// fecha de emisión o de documento (opción A del 2026-12-03 para un N1): desde «Sin vencimiento», cualquier modo; con el
    /// mismo modo, los mismos meses o menos. Entre «Lo pone el documento» y «Fija N meses» ninguno lo es: sin fecha del documento,
    /// el primero no acredita y el segundo sí.
    /// </summary>
    public bool AlMenosTanExigenteQue(VigenciaNivel anterior)
    {
        ArgumentNullException.ThrowIfNull(anterior);
        if (anterior.Modo == ModoVigenciaRequisito.SinVencimiento)
            return true;
        if (Modo != anterior.Modo)
            return false;
        return Modo != ModoVigenciaRequisito.Fija || Meses <= anterior.Meses;
    }
}

/// <summary>
/// Un nivel que se exige a un sujeto, con los valores que cuentan en ese contrato de acceso y los tipos que lo cubren.
/// Son el suyo y los de las equivalencias activas que el llamante aporta para acreditar (IN-07). Cada nivel se cumple con su
/// propia vigencia, tolerancia y bloqueo (DECISION_LOG 2026-11-14).
/// <para>
/// <see cref="Requisito"/> y <see cref="Capa"/> son nulos en el nivel que añade un ajuste «Incluir». <see cref="Vigencias"/> lleva
/// una sola, salvo en un N1 con un ajuste «Modificar» cuya vigencia endurece o no es comparable con la del requisito: entonces
/// lleva la del requisito y la del ajuste, y cada evidencia se valora con la que peor la deja. Una vigencia del ajuste que relaja
/// con cualquier evidencia se ignora y queda solo la del requisito (decisión 1 del 2026-12-03: el ajuste solo endurece un N1).
/// <see cref="ToleranciaDias"/> es la fijada (0 sin tolerancia): R-6 la vuelve a aplicar quien conoce el tipo que acredita.
/// </para>
/// </summary>
public sealed record NivelExigido(
    RequisitoPlantilla? Requisito,
    TipoPlantillaRequisitos? Capa,
    NivelExigencia NivelOrigen,
    IReadOnlyList<VigenciaNivel> Vigencias,
    int ToleranciaDias,
    bool BloqueaAcceso,
    bool BloqueaPago,
    IReadOnlySet<Guid> TiposQueLoCubren)
{
    public IReadOnlyList<VigenciaNivel> Vigencias { get; } = Vigencias.ToImmutableArray();
    public IReadOnlySet<Guid> TiposQueLoCubren { get; } = TiposQueLoCubren.ToFrozenSet();

    /// <summary>El criterio de validación escrito en el requisito o en el «Incluir». Solo informa: no decide qué se exige.</summary>
    public string? Criterio { get; init; } = Requisito?.Criterio;

    /// <summary>
    /// Desde cuándo cuenta lo aceptado en un nivel que pide un documento específico (CA-16), de una plantilla
    /// (<see cref="RequisitoEnCapa.PideEspecificoDesdeUtc"/>) o de un «Incluir»: lo aceptado antes se aceptó cuando no se pedía ese
    /// ámbito. Nulo si no hay corte.
    /// </summary>
    public DateTime? AceptadaDesdeUtc { get; init; }

    /// <summary>Ámbito que debe acreditar una decisión nueva, incluido un «Incluir» sin plantilla.</summary>
    public AmbitoDocumentoRequisito AmbitoPedido { get; init; } =
        Requisito?.AmbitoDocumento ?? AmbitoDocumentoRequisito.GeneralTec;
}

/// <summary>
/// Lo que se pide a un sujeto por un tipo de documento, una sola vez aunque lo pidan varias capas («Cubre N niveles»,
/// DECISION_LOG 2026-11-13). <see cref="Niveles"/> son los que se exigen; <see cref="NivelesNoAplica"/>, los que un «No aplica»
/// vigente quita a ese sujeto. Si todos los niveles tienen «No aplica», el requisito no se pide:
/// <see cref="ResolucionRequisitosPorCapas.Resolver"/>
/// no lo devuelve y <see cref="ResolucionRequisitosPorCapas.ResolverConNoAplica"/> lo devuelve sin niveles.
/// </summary>
public sealed record RequisitoEfectivo(
    EntidadRequisito Entidad, Guid TipoDocumentoId, IReadOnlyList<NivelExigido> Niveles, IReadOnlyList<RequisitoEnCapa> NivelesNoAplica)
{
    public IReadOnlyList<NivelExigido> Niveles { get; } = Niveles.ToImmutableArray();
    public IReadOnlyList<RequisitoEnCapa> NivelesNoAplica { get; } = NivelesNoAplica.ToImmutableArray();

    public int CubreNiveles => Niveles.Count;

    /// <summary>Bloquea el acceso si lo pide así cualquiera de sus niveles: manda el más exigente (Q13, 2026-11-25).</summary>
    public bool BloqueaAcceso => Niveles.Any(n => n.BloqueaAcceso);

    public bool BloqueaPago => Niveles.Any(n => n.BloqueaPago);

    /// <summary>
    /// Si alguno de los niveles que quita un «No aplica» bloquearía el acceso con los valores de ese contrato (con su ajuste
    /// «Modificar», si lo tiene). Lo usa quien solo cuenta lo que bloquea para saber si el «No aplica» quitó un bloqueo.
    /// </summary>
    public bool NoAplicaQuitaUnBloqueo { get; init; }

    /// <summary>
    /// El nivel de origen más exigente de los que se exigen (N1 antes que N2 y N3); sin niveles exigidos, el de los que tienen
    /// «No aplica».
    /// </summary>
    public NivelExigencia NivelOrigen => Niveles.Count > 0
        ? Niveles.Min(n => n.NivelOrigen)
        : NivelesNoAplica.Min(n => n.Requisito.NivelOrigen);
}

/// <summary>
/// Resolución por capas de lo que se pide a un sujeto de un contrato de acceso (B-15; CA-1, capas que se resuelven al leer y
/// nunca se copian al contrato). Es pura: recibe las capas que el llamador ya sabe que alcanzan al contrato y no lee nada.
///
/// <para>
/// <b>Reglas.</b>
/// <list type="number">
/// <item>Inclusión: las capas solo suman (Centro, exigencias del Cliente empresarial, Actividades del contrato y sus riesgos
/// Validados, CA-4). Solo cuentan los requisitos activos de la <see cref="EntidadRequisito"/> pedida.</item>
/// <item>Trabajador: el modelo de contratación es el único criterio (#2338, decisión del 2026-11-17); <c>SePideA</c> no se lee.
/// Si no se conoce el modelo, se pide todo (falla cerrado).</item>
/// <item>Empresa contratista: <c>SePideA</c> se lee con el país del contrato (decisión del 2026-11-14): España
/// (<see cref="PaisNacional"/>) es nacional y cualquier otro código, extranjero. Sin un código válido se pide todo (decisión 3 del 2026-12-03).</item>
/// <item>«No aplica» (<see cref="ExcepcionRequisito"/>): quita el nivel al que apunta si es del contrato, está vigente ese día y es
/// para todos los sujetos o para ese. Nunca quita un N1 (Q-9), aunque la fila exista. Quita el nivel aunque tenga un ajuste
/// «Modificar», y nunca quita un nivel incluido, que no es de plantilla.</item>
/// <item>Ajuste «Modificar» (<see cref="AjusteRequisitoContrato"/>) vigente y sin anular del contrato: sustituye los valores de su nivel y de
/// ninguno más; los demás niveles del mismo tipo siguen contando y manda el más exigente (decisión 2 del 2026-12-03). En un N1
/// solo endurece (decisión 1): el dominio rechaza al crear lo que relaja y, al leer, lo que relajaría se ignora campo a campo y
/// el campo conserva el valor del requisito; una vigencia que endurece se suma a la del requisito y cada evidencia se valora con
/// la que peor la deja. Un ajuste sobre
/// un requisito que no alcanza al contrato no añade nada.</item>
/// <item>Documento específico (CA-16): el ámbito no decide lo que se exige, solo desde cuándo cuenta lo aceptado
/// (<see cref="NivelExigido.AceptadaDesdeUtc"/>), igual en una plantilla que en un «Incluir».</item>
/// <item>Ajuste «Incluir» vigente y sin anular del contrato: añade un nivel N3 de su tipo, con su vigencia, tolerancia, bloqueo y máscara de
/// contratación y su bloqueo de pago (decisión 6); si faltara un valor que decide un bloqueo, bloquea. Si pide un documento
/// específico del Tenant TCE o del Centro, solo lo acredita lo aceptado desde que se pide ese ámbito (CA-16).</item>
/// <item>«Cubre N niveles»: los niveles que piden el mismo tipo de documento al mismo sujeto forman un solo requisito, que no
/// fusiona sus atributos: cada nivel conserva vigencia, tolerancia, bloqueo y equivalencias, y quien evalúa toma el peor.</item>
/// <item>Una <see cref="EquivalenciaDocumental"/> activa solo añade su tipo al nivel al que apunta. La resolución no consulta
/// el catálogo. El llamante excluye de la acreditación las equivalencias con algún tipo archivado y conserva aparte su
/// bloqueo por «No apto» vigente.</item>
/// </list>
/// </para>
/// </summary>
public static class ResolucionRequisitosPorCapas
{
    /// <summary>El país de una Empresa contratista nacional (ISO 3166-1 alfa-2; decisión del 2026-11-14).</summary>
    public const string PaisNacional = "ES";

    /// <param name="paisEmpresaContratista">El país del contrato (<c>ContratoAcceso.PaisEmpresaContratista</c>); nulo si no se conoce.</param>
    /// <param name="ajustes">
    /// Los ajustes «Modificar» e «Incluir»; solo cuentan los del contrato vigentes ese día, nunca un anulado (B15b-5,
    /// <see cref="AjusteRequisitoContrato.EstaVigente"/>).
    /// </param>
    public static IReadOnlyList<RequisitoEfectivo> Resolver(
        IEnumerable<RequisitoEnCapa> capas,
        Guid contratoAccesoId,
        string? paisEmpresaContratista,
        IEnumerable<ExcepcionRequisito> excepciones,
        IEnumerable<EquivalenciaDocumental> equivalencias,
        IEnumerable<AjusteRequisitoContrato> ajustes,
        EntidadRequisito entidad,
        Guid? sujetoId,
        TipoContratacion? tipoContratacion,
        DateOnly dia) =>
        ResolverConNoAplica(
                capas, contratoAccesoId, paisEmpresaContratista, excepciones, equivalencias, ajustes, entidad, sujetoId,
                tipoContratacion, dia)
            .Where(r => r.Niveles.Count > 0)
            .ToImmutableArray();

    /// <summary>
    /// Como <see cref="Resolver"/>, pero devuelve también los requisitos que un «No aplica» vigente deja sin ningún nivel (con
    /// <see cref="RequisitoEfectivo.Niveles"/> vacío y todos en <see cref="RequisitoEfectivo.NivelesNoAplica"/>). No se piden ni
    /// bloquean; el informe de cumplimiento los cuenta como al día (DECISION_LOG 2026-11-26, «Como cumplido»), con las mismas
    /// capas, país y ajustes que la aptitud. <see cref="NivelExigido.AceptadaDesdeUtc"/> necesita además los ajustes ya acabados:
    /// quien valore evidencias con estos niveles tiene que pasarlos.
    /// </summary>
    public static IReadOnlyList<RequisitoEfectivo> ResolverConNoAplica(
        IEnumerable<RequisitoEnCapa> capas,
        Guid contratoAccesoId,
        string? paisEmpresaContratista,
        IEnumerable<ExcepcionRequisito> excepciones,
        IEnumerable<EquivalenciaDocumental> equivalencias,
        IEnumerable<AjusteRequisitoContrato> ajustes,
        EntidadRequisito entidad,
        Guid? sujetoId,
        TipoContratacion? tipoContratacion,
        DateOnly dia)
    {
        ArgumentNullException.ThrowIfNull(capas);
        return ResolverCapasSeleccionadas(capas.Where(c => c.Capa != TipoPlantillaRequisitos.PorPuesto),
            contratoAccesoId, paisEmpresaContratista, excepciones, equivalencias, ajustes, entidad, sujetoId, tipoContratacion, dia);
    }

    /// <summary>
    /// IN-43b. Previa aislada para los dos lados de un contrato. Las capas del contrato ya vienen resueltas para su alta.
    /// Sin lectura vigente se ignora incluso la corrección. La corrección sustituye solo lo declarado por el Tenant TEC.
    /// </summary>
    public static IReadOnlyList<RequisitoEfectivo> SimularParaTrabajador(
        IEnumerable<RequisitoEnCapa> capasDelContrato, Guid tenantTceId, Guid contratoAccesoId, long ordenAlta,
        Guid tenantTecId, Guid trabajadorId, TipoContratacion? tipoContratacion, DateOnly dia,
        PerfilLeidoParaSimulacion? lectura, IEnumerable<CorreccionPerfilTrabajador> correcciones,
        IEnumerable<PlantillaRequisitos> plantillas, IEnumerable<ExcepcionRequisito> excepciones,
        IEnumerable<EquivalenciaDocumental> equivalencias, IEnumerable<AjusteRequisitoContrato> ajustes)
    {
        if (tenantTceId == Guid.Empty || contratoAccesoId == Guid.Empty || tenantTecId == Guid.Empty
            || tenantTceId == tenantTecId || trabajadorId == Guid.Empty || ordenAlta < 0)
            throw new ArgumentException("La simulación requiere dos Tenants distintos, contrato, orden de alta y Trabajador.");

        var comunes = capasDelContrato.Where(c => c.Requisito.TenantId == tenantTceId && c.Capa != TipoPlantillaRequisitos.PorPuesto);
        var capas = comunes.Concat(Individuales()).DistinctBy(c => c.Requisito.Id);
        return ResolverCapasSeleccionadas(capas, contratoAccesoId, null,
                excepciones.Where(e => e.TenantId == tenantTceId && !e.EstaEliminado),
                equivalencias.Where(e => e.TenantId == tenantTceId && !e.EstaEliminado),
                ajustes.Where(a => a.TenantId == tenantTceId && !a.EstaEliminado),
                EntidadRequisito.Trabajador, trabajadorId, tipoContratacion, dia)
            .Where(r => r.Niveles.Count > 0).ToImmutableArray();

        IEnumerable<RequisitoEnCapa> Individuales()
        {
            if (lectura is null)
                yield break;
            if (lectura.TenantTceId != tenantTceId || lectura.ContratoAccesoId != contratoAccesoId
                || lectura.TenantTecId != tenantTecId || lectura.TrabajadorId != trabajadorId)
                throw new ArgumentException("La lectura no corresponde a esta asignación.", nameof(lectura));

            var correccion = correcciones.Where(c => c.TenantId == tenantTceId && c.ContratoAccesoId == contratoAccesoId
                    && c.TenantOrigenId == tenantTecId && c.TrabajadorOrigenId == trabajadorId && c.VigenteDesde <= dia)
                .OrderByDescending(c => c.Revision).FirstOrDefault();
            if (correccion is { Retirada: true })
                correccion = null;
            var efectivo = correccion is null ? lectura : new PerfilLeidoParaSimulacion(
                tenantTceId, contratoAccesoId, tenantTecId, trabajadorId, correccion.PuestoId,
                correccion.ActividadIds, correccion.RiesgoIds);
            foreach (var capa in ResolucionRequisitosPorCapas.Individuales(efectivo, ordenAlta, plantillas))
                yield return capa;
        }
    }

    public static IEnumerable<RequisitoEnCapa> Individuales(PerfilLeidoParaSimulacion perfil,
        long ordenAlta, IEnumerable<PlantillaRequisitos> plantillas)
    {
        var tenantTceId = perfil.TenantTceId;
        var puesto = perfil.PuestoId;
        var actividades = perfil.ActividadIds.ToHashSet();
        var riesgos = perfil.RiesgoIds.ToHashSet();
        foreach (var p in plantillas.Where(p => p.Activa && !p.EstaEliminado && p.TenantId == tenantTceId))
        {
            var aplica = p.Tipo switch
            {
                TipoPlantillaRequisitos.PorPuesto => p.PuestoId == puesto,
                TipoPlantillaRequisitos.PorActividad => p.ActividadId is { } a && actividades.Contains(a),
                TipoPlantillaRequisitos.PorRiesgo => p.RiesgoId is { } r && riesgos.Contains(r),
                _ => false
            };
            if (!aplica)
                continue;
            foreach (var requisito in p.Requisitos.Where(r => r.TenantId == tenantTceId && r.Activo && r.Entidad == EntidadRequisito.Trabajador))
                yield return new(requisito.HistorialEdiciones.ParaContrato(requisito, ordenAlta), p.Tipo);
        }
    }

    public static IReadOnlyList<RequisitoEfectivo> ResolverAsignacion(
        IEnumerable<RequisitoEnCapa> capas, Guid contratoId, string? pais, Guid trabajadorId,
        IEnumerable<ExcepcionRequisito> excepciones, IEnumerable<EquivalenciaDocumental> equivalencias,
        IEnumerable<AjusteRequisitoContrato> ajustes, DateOnly dia) =>
        ResolverCapasSeleccionadas(capas, contratoId, pais, excepciones, equivalencias, ajustes,
            EntidadRequisito.Trabajador, trabajadorId, null, dia);

    private static IReadOnlyList<RequisitoEfectivo> ResolverCapasSeleccionadas(
        IEnumerable<RequisitoEnCapa> capas, Guid contratoAccesoId, string? paisEmpresaContratista,
        IEnumerable<ExcepcionRequisito> excepciones, IEnumerable<EquivalenciaDocumental> equivalencias,
        IEnumerable<AjusteRequisitoContrato> ajustes, EntidadRequisito entidad, Guid? sujetoId,
        TipoContratacion? tipoContratacion, DateOnly dia)
    {
        ArgumentNullException.ThrowIfNull(capas);
        ArgumentNullException.ThrowIfNull(excepciones);
        ArgumentNullException.ThrowIfNull(equivalencias);
        ArgumentNullException.ThrowIfNull(ajustes);
        ajustes = ajustes as IReadOnlyCollection<AjusteRequisitoContrato> ?? ajustes.ToList();

        var pais = paisEmpresaContratista?.Trim().ToUpperInvariant();
        if (pais is not { Length: ContratoAcceso.LongitudPais } || !pais.All(c => c is >= 'A' and <= 'Z'))
            pais = null;

        var ajustesVigentes = ajustes.Where(a => a.ContratoAccesoId == contratoAccesoId && a.EstaVigente(dia)).ToList();
        var candidatos = capas
            .Where(c => c.Requisito.Activo && c.Requisito.Entidad == entidad)
            .Where(c => SeLePide(entidad, c.Requisito.TiposContratacion, tipoContratacion))
            .Where(c => entidad != EntidadRequisito.Empresa || SePideALaEmpresa(c.Requisito.SePideA, pais))
            .ToList();
        var inclusiones = ajustesVigentes
            .Where(a => a.Clase == ClaseAjusteRequisito.Incluir && a.Entidad == entidad && a.TipoDocumentoId is not null)
            .Where(a => SeLePide(entidad, a.TiposContratacion ?? TiposContratacion.Todos, tipoContratacion))
            .OrderBy(a => a.Id)
            .ToList();
        if (candidatos.Count == 0 && inclusiones.Count == 0)
            return [];

        var noAplican = excepciones
            .Where(e => e.ContratoAccesoId == contratoAccesoId && e.EstaVigente(dia)
                        && (e.SujetoId is null || e.SujetoId == sujetoId))
            .Select(e => e.RequisitoId)
            .ToHashSet();
        var equivalentesPorRequisito = equivalencias
            .Where(e => e.Activa)
            .ToLookup(e => e.RequisitoId, e => e.TipoDocumentoId);
        var modificaciones = ajustesVigentes
            .Where(a => a.Clase == ClaseAjusteRequisito.Modificar && a.RequisitoId is not null)
            .ToLookup(a => a.RequisitoId!.Value);

        var ordenados = candidatos.OrderBy(c => c.Capa).ThenBy(c => c.Requisito.Id).ToList();
        var quitados = ordenados
            .Where(c => ReglaNoAplicaRequisito.AdmiteNoAplica(c.Requisito) && noAplican.Contains(c.Requisito.Id))
            .ToList();
        var niveles = ordenados
            .Except(quitados)
            .Select(c => (Tipo: c.Requisito.TipoDocumentoId,
                Nivel: NivelDeCapa(c, modificaciones[c.Requisito.Id].ToList(), equivalentesPorRequisito[c.Requisito.Id])))
            .Concat(inclusiones.Select(a => (Tipo: a.TipoDocumentoId!.Value, Nivel: NivelIncluido(a, ajustes))))
            .ToList();

        return ordenados.Select(c => c.Requisito.TipoDocumentoId)
            .Concat(inclusiones.Select(a => a.TipoDocumentoId!.Value))
            .Distinct()
            .Select(tipo =>
            {
                var quitadosDelTipo = quitados.Where(c => c.Requisito.TipoDocumentoId == tipo).ToList();
                return new RequisitoEfectivo(
                    entidad, tipo, niveles.Where(n => n.Tipo == tipo).Select(n => n.Nivel).ToList(), quitadosDelTipo)
                {
                    // El «No aplica» quita el nivel aunque tenga un «Modificar»; si bloquearía se mira con los valores del contrato.
                    NoAplicaQuitaUnBloqueo = quitadosDelTipo.Any(c =>
                        NivelDeCapa(c, modificaciones[c.Requisito.Id].ToList(), []).BloqueaAcceso),
                };
            })
            .OrderBy(r => r.TipoDocumentoId)
            .ToImmutableArray();
    }

    private static bool SeLePide(EntidadRequisito entidad, TiposContratacion mascara, TipoContratacion? tipoContratacion) =>
        entidad != EntidadRequisito.Trabajador || tipoContratacion is not { } tipo || !Enum.IsDefined(tipo) || mascara.Incluye(tipo);

    /// <summary>
    /// <c>SePideA</c> en la Empresa contratista. Sin país se pide todo (falla cerrado); un valor que no se conoce, también.
    /// </summary>
    private static bool SePideALaEmpresa(DestinatarioRequisito sePideA, string? pais) => sePideA switch
    {
        DestinatarioRequisito.Nacionales => pais is null || string.Equals(pais, PaisNacional, StringComparison.Ordinal),
        DestinatarioRequisito.Extranjeros => pais is null || !string.Equals(pais, PaisNacional, StringComparison.Ordinal),
        _ => true,
    };

    /// <summary>
    /// Las vigencias que un requisito fijaba en el contrato ese día, con sus «Modificar» de entonces, aunque hoy esté retirado o
    /// ya no alcance al contrato. Es la misma regla que en un requisito que se exige.
    /// </summary>
    public static IReadOnlyList<VigenciaNivel> VigenciasEn(
        RequisitoEnCapa enCapa, Guid contratoAccesoId, IEnumerable<AjusteRequisitoContrato> ajustes, DateOnly dia) =>
        NivelDeCapa(enCapa, ajustes.Where(a => a.ContratoAccesoId == contratoAccesoId && a.Clase == ClaseAjusteRequisito.Modificar
            && a.RequisitoId == enCapa.Requisito.Id && a.EstaVigente(dia)).ToList(), []).Vigencias;

    private static NivelExigido NivelDeCapa(
        RequisitoEnCapa enCapa, IReadOnlyList<AjusteRequisitoContrato> modificaciones, IEnumerable<Guid> equivalentes)
    {
        var requisito = enCapa.Requisito;
        var propios = new Valores(
            [new VigenciaNivel(requisito.ModoVigencia, requisito.VigenciaMeses)], requisito.ToleranciaDias ?? 0, requisito.BloqueaAcceso);
        // Decisión 2: un «Modificar» sustituye los valores de su nivel. Decisión 1: en un N1 solo endurece, y se mira también la
        // copia del nivel que guarda el ajuste (el dominio ya rechaza al crear lo que relaja; esto cubre un requisito que sube a N1
        // después). Con más de uno vigente (la base lo impide con una restricción de exclusión), tampoco relajan: falla cerrado.
        var esN1 = requisito.NivelOrigen == NivelExigencia.N1 || modificaciones.Any(a => a.NivelOrigenRequisito == NivelExigencia.N1);
        var valores = modificaciones.Count == 0 ? propios
            : esN1 ? modificaciones.Select(a => SoloLoQueEndurece(propios, a)).Aggregate(MasExigente)
            : modificaciones.Count > 1 ? modificaciones.Aggregate(propios, (acumulado, a) => MasExigente(acumulado, Sustituidos(requisito, a)))
            : Sustituidos(requisito, modificaciones[0]);
        return new NivelExigido(
            requisito, enCapa.Capa, requisito.NivelOrigen, valores.Vigencias, valores.ToleranciaDias, valores.BloqueaAcceso,
            requisito.BloqueaPago, equivalentes.Append(requisito.TipoDocumentoId).ToHashSet())
        {
            AceptadaDesdeUtc = enCapa.PideEspecificoDesdeUtc
        };
    }

    /// <summary>
    /// Los valores de un nivel con un «Modificar»: lo informado sustituye al del requisito. Modo y meses van juntos, y un modo
    /// efectivo sin vencimiento no tiene tolerancia, tampoco la heredada (contrato de <see cref="ValoresModificadosRequisito"/>).
    /// </summary>
    private static Valores Sustituidos(RequisitoPlantilla requisito, AjusteRequisitoContrato ajuste)
    {
        var vigencia = ajuste.ModoVigencia is { } modo
            ? new VigenciaNivel(modo, ajuste.VigenciaMeses)
            : new VigenciaNivel(requisito.ModoVigencia, requisito.VigenciaMeses);
        var tolerancia = vigencia.Modo == ModoVigenciaRequisito.SinVencimiento ? 0 : ajuste.ToleranciaDias ?? requisito.ToleranciaDias ?? 0;
        return new Valores([vigencia], tolerancia, ajuste.BloqueaAcceso ?? requisito.BloqueaAcceso);
    }

    /// <summary>
    /// Un «Modificar» sobre un N1 (decisión 1): lo que relajaría se ignora y el campo conserva el valor del requisito. La
    /// tolerancia es la menor y el nivel bloquea si bloquea el requisito o el ajuste. Una vigencia que relaja con cualquier
    /// evidencia se ignora; una que endurece, o que no es comparable (entre «Lo pone el documento» y «Fija N meses»), se suma a
    /// la del requisito y cada evidencia se valora con la que peor la deja. Así un «No apto» transcrito sigue vigente con la
    /// vigencia del requisito aunque el ajuste la acorte.
    /// </summary>
    private static Valores SoloLoQueEndurece(Valores propios, AjusteRequisitoContrato ajuste)
    {
        var delRequisito = propios.Vigencias[0];
        var delAjuste = ajuste.ModoVigencia is { } modo ? new VigenciaNivel(modo, ajuste.VigenciaMeses) : delRequisito;
        var relaja = delRequisito.AlMenosTanExigenteQue(delAjuste) && !delAjuste.AlMenosTanExigenteQue(delRequisito);
        IReadOnlyList<VigenciaNivel> vigencias = relaja ? [delRequisito] : new[] { delRequisito, delAjuste }.Distinct().ToList();
        var tolerancia = vigencias.All(v => v.Modo == ModoVigenciaRequisito.SinVencimiento)
            ? 0
            : Math.Min(propios.ToleranciaDias, ajuste.ToleranciaDias ?? propios.ToleranciaDias);
        return new Valores(vigencias, tolerancia, propios.BloqueaAcceso || ajuste.BloqueaAcceso == true);
    }

    /// <summary>
    /// Lo más exigente de dos juegos de valores, campo a campo: la menor tolerancia, bloquea si alguno bloquea y las dos vigencias,
    /// para que quien evalúa valore cada evidencia con la que peor la deja. Así nada de lo que relaja cuenta.
    /// </summary>
    private static Valores MasExigente(Valores a, Valores b) =>
        new(a.Vigencias.Concat(b.Vigencias).Distinct().ToList(), Math.Min(a.ToleranciaDias, b.ToleranciaDias), a.BloqueaAcceso || b.BloqueaAcceso);

    /// <summary>
    /// El nivel que añade un «Incluir»: N3, sin equivalencias (apuntan a requisitos de plantilla). El esquema de la #78 garantiza
    /// modo y bloqueo con CHECK; si faltaran, sin modo se toma «Lo pone el documento» (sin fecha no acredita) y sin bloqueo, bloquea.
    /// </summary>
    private static NivelExigido NivelIncluido(AjusteRequisitoContrato inclusion, IEnumerable<AjusteRequisitoContrato> ajustes)
    {
        var modo = inclusion.ModoVigencia ?? ModoVigenciaRequisito.LaPoneElDocumento;
        var meses = modo == ModoVigenciaRequisito.Fija ? inclusion.VigenciaMeses : null;
        var tolerancia = modo == ModoVigenciaRequisito.SinVencimiento ? 0 : inclusion.ToleranciaDias ?? 0;
        // El «Incluir» guarda su bloqueo de pago (decisión 6 del 2026-12-03); sin él, se da por cierto (falla cerrado). El ámbito se comprueba al validar
        // y fija desde cuándo cuenta lo aceptado; el criterio solo se copia para mostrarlo.
        return new NivelExigido(
            null, null, inclusion.NivelOrigenRequisito, [new VigenciaNivel(modo, meses)], tolerancia,
            inclusion.BloqueaAcceso ?? true, inclusion.BloqueaPago ?? true, new HashSet<Guid> { inclusion.TipoDocumentoId!.Value })
        {
            Criterio = inclusion.Criterio,
            AmbitoPedido = inclusion.AmbitoDocumento ?? default,
            AceptadaDesdeUtc = AceptadaDesde(inclusion, ajustes)
        };
    }

    /// <summary>
    /// Si entre <paramref name="desdeUtc"/> y <paramref name="hastaUtc"/> una inclusión de este tipo, no acabada, empezó a pedir un
    /// documento específico (CA-16). Lo decidido en el primer instante no cuenta como decidido con esa exigencia en el segundo.
    /// Basta con que esté dada de alta, aunque empiece otro día o el tipo se pida además por otra capa: la evidencia no guarda con
    /// qué ámbito se aceptó, y el coste es decidir otra vez.
    /// </summary>
    /// <param name="ajustes">Los del contrato de acceso, también los acabados y los anulados.</param>
    public static bool EmpezoAPedirseEspecifico(
        IReadOnlyCollection<AjusteRequisitoContrato> ajustes, Guid tipoDocumentoId, DateTime desdeUtc, DateTime hastaUtc)
    {
        var dia = DiaDeNegocio.De(hastaUtc);
        return ajustes.Any(a => a.Clase == ClaseAjusteRequisito.Incluir && a.AnuladoEnUtc is null
            && a.TipoDocumentoId == tipoDocumentoId && (a.VigenteHasta is null || a.VigenteHasta >= dia)
            && AceptadaDesde(a, ajustes) is { } corte && corte > desdeUtc && corte <= hastaUtc);
    }

    /// <summary>
    /// Desde cuándo se pide sin interrupción el ámbito específico de esta inclusión. Cambiar otro valor acaba un ajuste y abre otro
    /// al día siguiente con el mismo ámbito: esa cadena no se corta. Su comienzo es cuando se dio de alta el primero, y nunca antes
    /// de que acabe la última inclusión del mismo tipo que pedía otro ámbito, aunque entre medias haya días sin pedir nada.
    /// </summary>
    private static DateTime? AceptadaDesde(AjusteRequisitoContrato inclusion, IEnumerable<AjusteRequisitoContrato> ajustes)
    {
        if (inclusion.AmbitoDocumento is null or AmbitoDocumentoRequisito.GeneralTec)
            return null;

        var primera = inclusion;
        var seguida = true;
        foreach (var anterior in ajustes
                     .Where(a => a.Clase == ClaseAjusteRequisito.Incluir && a.AnuladoEnUtc is null
                         && a.ContratoAccesoId == inclusion.ContratoAccesoId && a.TipoDocumentoId == inclusion.TipoDocumentoId
                         && a.VigenteHasta is not null && a.VigenteDesde < inclusion.VigenteDesde)
                     .OrderByDescending(a => a.VigenteDesde))
        {
            var siguiente = anterior.VigenteHasta!.Value.AddDays(1);
            if (anterior.AmbitoDocumento != inclusion.AmbitoDocumento)
            {
                var acaba = DiaDeNegocio.InicioEnUtc(siguiente);
                return acaba > primera.CreadoEnUtc ? acaba : primera.CreadoEnUtc;
            }

            seguida &= siguiente == primera.VigenteDesde;
            if (seguida)
                primera = anterior;
        }

        return primera.CreadoEnUtc;
    }

    private sealed record Valores(IReadOnlyList<VigenciaNivel> Vigencias, int ToleranciaDias, bool BloqueaAcceso);
}
