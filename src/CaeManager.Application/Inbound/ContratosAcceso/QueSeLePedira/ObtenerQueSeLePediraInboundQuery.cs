using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.CatalogoBase;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.QueSeLePedira;

/// <summary>
/// Un nivel de lo que se pide por un tipo de documento (IN-05, IN-06): de qué capa sale, su nivel de origen, su efecto, su base
/// normativa y los valores que cuentan en ese contrato. <see cref="Capa"/> es nula en un nivel que añade un ajuste «Incluir» del
/// contrato, que no es de ninguna plantilla (y no tiene base normativa). <see cref="BaseNormativa"/> es la que cita el requisito de la
/// plantilla y, si no cita ninguna, el fundamento del requisito del catálogo base que adopta (obligatorio en todo N1 y N2).
/// <see cref="ToleranciaDias"/> es la efectiva del tipo de documento propio del requisito (R-6).
/// </summary>
public record NivelQueSePideDto(
    NivelExigencia NivelOrigen, TipoPlantillaRequisitos? Capa, EfectoRequisito Efecto, string? BaseNormativa,
    string? ReferenciaNormativa, IReadOnlyList<VigenciaNivel> Vigencias, int ToleranciaDias);

/// <summary>
/// Lo que se pide por un tipo de documento, una sola vez aunque lo pidan varias capas («Cubre N niveles»). <see cref="NivelOrigen"/>
/// es el más exigente de sus niveles (R-2: gana el más exigente, y queda el N1) y <see cref="Efecto"/> la unión de los de sus
/// niveles (Q13). <see cref="BaseNormativa"/> es la del nivel más exigente que la cita, si alguno la cita.
/// </summary>
public record RequisitoQueSePideDto(
    Guid TipoDocumentoId, string Nombre, NivelExigencia NivelOrigen, EfectoRequisito Efecto, string? BaseNormativa,
    IReadOnlyList<NivelQueSePideDto> Niveles);

/// <summary>
/// Lo que se le pedirá a una Empresa contratista y a sus Trabajadores en un Centro (IN-08). <see cref="ContratoAccesoId"/> es nulo
/// con un contrato hipotético. <see cref="Trabajadores"/> incluye los niveles individuales solo al consultar una asignación confirmada: el modelo de contratación no se
/// conoce en el Tenant TCE y se pide todo (B-15b, falla cerrado).
/// </summary>
public record QueSeLePediraInboundDto(
    Guid CentroId, Guid ClienteEmpresarialId, Guid? ContratoAccesoId, string? PaisEmpresaContratista,
    IReadOnlyList<RequisitoQueSePideDto> EmpresaContratista, IReadOnlyList<RequisitoQueSePideDto> Trabajadores)
{
    public IReadOnlyList<CambioRequisitoHipotetico>? Comparacion { get; init; }
}

/// <summary>Selección de catálogo sin identidad. Las actividades y los riesgos individuales se suman a los del contrato.</summary>
public sealed record PerfilHipotetico(IReadOnlyList<Guid>? ActividadIds = null, IReadOnlyList<Guid>? RiesgoIds = null)
{
    internal bool Admisible => (ActividadIds?.Count ?? 0) <= ObtenerQueSeLePediraInboundQuery.MaximoDeActividadesORiesgos
        && (RiesgoIds?.Count ?? 0) <= ObtenerQueSeLePediraInboundQuery.MaximoDeActividadesORiesgos;
}

public sealed record CompararPerfilesHipoteticos(PerfilHipotetico Actual, PerfilHipotetico Propuesto)
{
    internal bool Admisible => Actual is { Admisible: true } && Propuesto is { Admisible: true };
}

/// <summary>Un tipo compartido puede cambiar de niveles. No implica que un documento anterior siga siendo suficiente.</summary>
public sealed record CambioRequisitoHipotetico(Guid TipoDocumentoId, RequisitoQueSePideDto? Actual,
    RequisitoQueSePideDto? Propuesto, int NivelesAnadidos, int NivelesRetirados);

/// <summary>
/// Simulador «qué se le pedirá» (IN-08): para un contrato de acceso guardado (<paramref name="ContratoAccesoId"/>) o hipotético
/// (<paramref name="CentroId"/>, con sus <paramref name="ActividadIds"/>, los <paramref name="RiesgoIds"/> que se darían por
/// Validados y el <paramref name="PaisEmpresaContratista"/>), la lista de requisitos que se exigirían a la Empresa contratista y a
/// sus Trabajadores, con su nivel, su efecto, su base normativa y la capa de la que vienen. O uno u otro modo, nunca los dos: el
/// validador lo exige para que ningún campo se ignore en silencio.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerQueSeLePediraInboundQuery(
    Guid? ContratoAccesoId = null, Guid? CentroId = null, IReadOnlyList<Guid>? ActividadIds = null,
    IReadOnlyList<Guid>? RiesgoIds = null, string? PaisEmpresaContratista = null) : IRequest<Result<QueSeLePediraInboundDto>>
{
    /// <summary>Hasta cuántas Actividades o riesgos admite un contrato hipotético; acota la consulta.</summary>
    public const int MaximoDeActividadesORiesgos = 100;

    public Guid? TrabajadorAsignadoId { get; init; }
    public CompararPerfilesHipoteticos? CompararPerfiles { get; init; }

    public static ObtenerQueSeLePediraInboundQuery DeUnContrato(Guid contratoAccesoId) => new(ContratoAccesoId: contratoAccesoId);

    public static ObtenerQueSeLePediraInboundQuery DeUnContratoHipotetico(
        Guid centroId, IReadOnlyList<Guid>? actividadIds = null, IReadOnlyList<Guid>? riesgoIds = null, string? paisEmpresaContratista = null) =>
        new(CentroId: centroId, ActividadIds: actividadIds, RiesgoIds: riesgoIds, PaisEmpresaContratista: paisEmpresaContratista);
}

/// <summary>Rechaza, antes de leer nada, una petición que no es de un solo modo o que lleva un país o una lista fuera de forma.</summary>
public class ObtenerQueSeLePediraInboundQueryValidator : AbstractValidator<ObtenerQueSeLePediraInboundQuery>
{
    public ObtenerQueSeLePediraInboundQueryValidator()
    {
        RuleFor(q => q).Must(AdmiteComparacion)
            .WithMessage("La comparación requiere dos perfiles acotados y un contrato hipotético.");
        RuleFor(q => q).Must(q => q.ContratoAccesoId is null != (q.CentroId is null))
            .WithMessage("Indica un contrato de acceso o un Centro de trabajo, no los dos ni ninguno.");
        RuleFor(q => q.ContratoAccesoId).NotEqual(Guid.Empty).When(q => q.ContratoAccesoId is not null);
        RuleFor(q => q.CentroId).NotEqual(Guid.Empty).When(q => q.CentroId is not null);
        RuleFor(q => q).Must(q => q.ActividadIds is not { Count: > 0 } && q.RiesgoIds is not { Count: > 0 }
                                  && string.IsNullOrWhiteSpace(q.PaisEmpresaContratista))
            .When(q => q.ContratoAccesoId is not null)
            .WithMessage("Un contrato de acceso guardado ya tiene sus Actividades, sus riesgos y su país.");
        RuleFor(q => q.ActividadIds).Must(l => l is null || l.Count <= ObtenerQueSeLePediraInboundQuery.MaximoDeActividadesORiesgos)
            .WithMessage("Demasiadas Actividades.");
        RuleFor(q => q.RiesgoIds).Must(l => l is null || l.Count <= ObtenerQueSeLePediraInboundQuery.MaximoDeActividadesORiesgos)
            .WithMessage("Demasiados riesgos.");
        RuleFor(q => q.PaisEmpresaContratista).Must(p => string.IsNullOrWhiteSpace(p) || ParaIso(p) is not null)
            .WithMessage("El país es un código ISO 3166-1 alfa-2: dos letras.");
    }

    internal static bool AdmiteComparacion(ObtenerQueSeLePediraInboundQuery q) =>
        (q.TrabajadorAsignadoId is null || q.TrabajadorAsignadoId != Guid.Empty && q.ContratoAccesoId.HasValue)
        && (q.CompararPerfiles is null || (q.ContratoAccesoId is null && q.CentroId is not null
            && q.CompararPerfiles.Admisible && new PerfilHipotetico(q.ActividadIds, q.RiesgoIds).Admisible));

    internal static string? ParaIso(string? pais)
    {
        var codigo = pais?.Trim().ToUpperInvariant();
        return codigo is { Length: ContratoAcceso.LongitudPais } && codigo.All(c => c is >= 'A' and <= 'Z') ? codigo : null;
    }
}

/// <summary>
/// <b>Qué calcula.</b> Lo mismo que la aptitud (<see cref="ValoradorRequisitoInbound"/> y
/// <see cref="ResolucionRequisitosPorCapas"/>): las capas que alcanzan al contrato (el Centro, las exigencias de su Cliente
/// empresarial, sus Actividades y sus riesgos Validados), con los «No aplica», las equivalencias y los ajustes del contrato si es
/// uno guardado. No tiene resolución propia: la aptitud solo conserva lo que bloquea el acceso y esta devuelve también lo que
/// bloquea el pago y lo que solo avisa. Un requisito con «No aplica» vigente en todos sus niveles no se pide y no sale. Con un
/// contrato hipotético no hay «No aplica» ni ajustes: no existen todavía. Solo se calcula para hoy: es lo que se le pedirá si el
/// contrato empezara hoy. De las Actividades de un contrato guardado (B15b-5) cuentan las no anuladas que valen el día de
/// valoración de Actividades: hoy si el contrato ya ha empezado y, si no, su fecha de inicio (lo que se le pedirá cuando empiece;
/// <c>ignorarInicioDelContrato</c>). Así, de un contrato futuro cuentan tanto la Actividad sin primer día propio como la que
/// empieza el mismo día que el contrato. No cuentan la cerrada antes de ese día ni la que empieza después: IN-08 no enseña
/// Actividades que empiezan después de la fecha de valoración. Es la diferencia con la aptitud, la portería, el informe y la
/// reclamación, que no cuentan ninguna Actividad de un contrato que aún no ha empezado. Los «No aplica» y los ajustes se valoran
/// siempre en hoy.
///
/// <para>
/// <b>Autorización.</b> Como la lectura de contratos: <see cref="CapacidadInbound.LeerInbound"/>, actor del lado de gestión y
/// Asignación de Cartera (el Centro y el Cliente empresarial del contrato, o del Centro, tienen que estar en su alcance). Sin la
/// capacidad o fuera del lado de gestión, <see cref="AutorizacionInboundErrores.SinCapacidad"/>; un contrato o un Centro que no
/// existe o no se ve da un único error, para no servir de oráculo.
/// </para>
///
/// <para>
/// <b>Huecos declarados.</b> (1) El modelo de contratación del Trabajador no se conoce en el Tenant TCE: se pide todo a todos, como
/// la aptitud (B-15b). (2) La retirada de un ajuste futuro no se modela (B-15b). (3) Vehículo y máquina no entran, como en la
/// aptitud. (4) La ficha del Centro muestra los requisitos base. La simulación con Actividades y riesgos sigue sin pantalla.
/// </para>
/// </summary>
public class ObtenerQueSeLePediraInboundQueryHandler(
    IContratosAccesoQueryContext contratosContext,
    IPlantillasRequisitosQueryContext plantillasContext,
    ITiposDocumentoQueryContext tiposContext,
    ICentrosQueryContext centrosContext,
    ICatalogoBaseQueryContext catalogoContext,
    IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound,
    IInvalidadorAlcance invalidador, ITenantActual tenantActual, ICurrentUserService usuario)
    : IRequestHandler<ObtenerQueSeLePediraInboundQuery, Result<QueSeLePediraInboundDto>>
{
    private static readonly Error NoEncontrado = Error.Crear(
        "QueSeLePedira.NoEncontrado", "No encontramos el contrato de acceso o el Centro de trabajo.");

    private static readonly Error PaisNoValido = Error.Crear(
        "QueSeLePedira.PaisNoValido", "El país es un código ISO 3166-1 alfa-2: dos letras.");

    // Un único error para una Actividad o un riesgo inexistente y para uno retirado del catálogo base: no distingue entre ambos.
    private static readonly Error ActividadORiesgoNoValido = Error.Crear(
        "QueSeLePedira.ActividadORiesgoNoValido", "Alguna Actividad o algún riesgo no está en el catálogo base o está retirado.");

    public async Task<Result<QueSeLePediraInboundDto>> Handle(ObtenerQueSeLePediraInboundQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken))
            return Result.Fallo<QueSeLePediraInboundDto>(AutorizacionInboundErrores.SinCapacidad);
        if (!await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return Result.Fallo<QueSeLePediraInboundDto>(AutorizacionInboundErrores.SinCapacidad);

        if (!ObtenerQueSeLePediraInboundQueryValidator.AdmiteComparacion(request))
            return Result.Fallo<QueSeLePediraInboundDto>(Error.Crear("QueSeLePedira.ComparacionNoValida",
                "Comprueba los dos perfiles y el Centro del contrato hipotético."));
        var hoy = DiaDeNegocio.Hoy();
        return request.ContratoAccesoId is { } contratoId
            ? await DeUnContratoGuardadoAsync(contratoId, request.TrabajadorAsignadoId, hoy, cancellationToken)
            : request.CentroId is { } centroId
                ? await DeUnContratoHipoteticoAsync(request, centroId, hoy, cancellationToken)
                : Result.Fallo<QueSeLePediraInboundDto>(NoEncontrado);
    }

    private async Task<Result<QueSeLePediraInboundDto>> DeUnContratoGuardadoAsync(Guid contratoId, Guid? trabajador, DateOnly hoy, CancellationToken cancellationToken)
    {
        var consulta = contratosContext.ContratosAcceso.AsNoTracking();
        if (trabajador.HasValue)
        {
            consulta = await LecturaInboundAutoridad.LegiblesAsync(consulta, alcanceDatos, usuario, cancellationToken);
            consulta = consulta.Where(ContratoAcceso.EstaVigenteEn(hoy)).Include(c => c.Participaciones);
        }
        var contrato = await consulta.FirstOrDefaultAsync(c => c.Id == contratoId, cancellationToken);
        if (contrato is null
            || !await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken)
            || !await alcanceDatos.CentroVisibleAsync(contrato.CentroId, cancellationToken))
            return Result.Fallo<QueSeLePediraInboundDto>(NoEncontrado);

        if (trabajador is { } persona)
        {
            var vigentes = contrato.Participaciones.Where(p => p.TenantContratistaId is { } tec
                && contrato.ParticipacionVigenteDe(tec, hoy)?.Id == p.Id);
            var confirmadas = await ValoradorRequisitoInbound.AsignacionesDelLoteAsync(contratosContext,
                vigentes.Select(p => (p.TenantContratistaId!.Value, contrato.Id, trabajador)), persona,
                _ => contrato.CentroId, cancellationToken);
            if (!confirmadas.Any(a => a.Trabajador == persona))
                return Result.Fallo<QueSeLePediraInboundDto>(NoEncontrado);
        }
        var exigencias = await ValoradorRequisitoInbound.ExigidosAsync(
            contratosContext, plantillasContext, tiposContext, contrato.CentroId, [contrato], hoy, ignorarInicioDelContrato: trabajador is null,
            cancellationToken, sujetos: trabajador.HasValue ? [(contrato.Id, trabajador.Value)] : []);
        return Result.Exito(await ComponerAsync(
            exigencias, contrato.CentroId, contrato.ClienteEmpresarialId, contrato.Id, contrato.Id, contrato.PaisEmpresaContratista,
            cancellationToken, trabajador));
    }

    private async Task<Result<QueSeLePediraInboundDto>> DeUnContratoHipoteticoAsync(
        ObtenerQueSeLePediraInboundQuery request, Guid centroId, DateOnly hoy, CancellationToken cancellationToken)
    {
        string? pais = null;
        if (!string.IsNullOrWhiteSpace(request.PaisEmpresaContratista))
        {
            pais = ObtenerQueSeLePediraInboundQueryValidator.ParaIso(request.PaisEmpresaContratista);
            if (pais is null)
                return Result.Fallo<QueSeLePediraInboundDto>(PaisNoValido);
        }

        // Un único error para «no existe» y «no lo ves»: como el alta del contrato, no sirve de oráculo de qué Centros hay.
        var referenciaCentro = centrosContext.Centros
            .Where(c => c.Id == centroId)
            .Select(c => new { ClienteEmpresarialId = c.ClienteId });
        var centro = await referenciaCentro.FirstOrDefaultAsync(cancellationToken);
        if (centro is null
            || !await ContratoAccesoAutorizacion.VisibleAsync(centro.ClienteEmpresarialId, alcanceDatos, cancellationToken)
            || !await alcanceDatos.CentroVisibleAsync(centroId, cancellationToken))
            return Result.Fallo<QueSeLePediraInboundDto>(NoEncontrado);

        // Como al añadirlas a un contrato (ActividadContrato.Anadir, RiesgoContrato.Proponer): una Actividad o un riesgo retirado del
        // catálogo base, o que no existe, no se simula. Un único error, que no distingue entre ambos.
        var tenant = tenantActual.TenantId;
        var actor = request.CompararPerfiles is null ? null : await usuario.ObtenerUsuarioActualIdAsync();
        if (request.CompararPerfiles is not null && (tenant.GetValueOrDefault() == Guid.Empty || actor.GetValueOrDefault() == Guid.Empty))
            return Result.Fallo<QueSeLePediraInboundDto>(NoEncontrado);

        var actividadIds = (request.ActividadIds ?? []).Distinct().ToList();
        var riesgoIds = (request.RiesgoIds ?? []).Distinct().ToList();
        var hipotetico = new ValoradorRequisitoInbound.ContratoParaCapas(Guid.Empty, centro.ClienteEmpresarialId, actividadIds, riesgoIds);
        ValoradorRequisitoInbound.ContratoParaCapas ConPerfil(PerfilHipotetico perfil) => hipotetico with
        {
            ActividadIds = actividadIds.Union(perfil.ActividadIds ?? []).ToArray(),
            RiesgoIdsValidados = riesgoIds.Union(perfil.RiesgoIds ?? []).ToArray()
        };
        ValoradorRequisitoInbound.ContratoParaCapas[] variantes = request.CompararPerfiles is { } perfiles
            ? [ConPerfil(perfiles.Actual), ConPerfil(perfiles.Propuesto)] : [];
        var actividades = variantes.SelectMany(v => v.ActividadIds).Union(actividadIds).ToList();
        var riesgos = variantes.SelectMany(v => v.RiesgoIdsValidados).Union(riesgoIds).ToList();
        if (!await SeAdmitenAsync(actividades, riesgos, cancellationToken))
            return Result.Fallo<QueSeLePediraInboundDto>(ActividadORiesgoNoValido);

        var (exigencias, capas) = await ValoradorRequisitoInbound.ExigidosDeUnContratoHipoteticoAsync(
            plantillasContext, tiposContext, centroId, hipotetico, hoy, cancellationToken, variantes);
        var resultado = await ComponerAsync(exigencias, centroId, centro.ClienteEmpresarialId, null, hipotetico.Id, pais, cancellationToken);
        if (variantes.Length == 0)
            return Result.Exito(resultado);

        var actual = exigencias.PedidosEnHipotesis(capas(variantes[0]), EntidadRequisito.Trabajador, pais);
        var propuesto = exigencias.PedidosEnHipotesis(capas(variantes[1]), EntidadRequisito.Trabajador, pais);
        var fundamentos = await FundamentosDeLaBaseAsync(actual.Concat(propuesto), cancellationToken);
        var antes = Mapear(exigencias, actual, fundamentos).ToDictionary(r => r.TipoDocumentoId);
        var despues = Mapear(exigencias, propuesto, fundamentos).ToDictionary(r => r.TipoDocumentoId);
        var anteriores = Niveles(actual);
        var posteriores = Niveles(propuesto);
        var cambios = antes.Keys.Union(despues.Keys).Order().Select(id =>
        {
            var previos = anteriores.GetValueOrDefault(id) ?? [];
            var nuevos = posteriores.GetValueOrDefault(id) ?? [];
            return new CambioRequisitoHipotetico(id, antes.GetValueOrDefault(id), despues.GetValueOrDefault(id),
                nuevos.Except(previos).Count(), previos.Except(nuevos).Count());
        }).ToList();

        invalidador.Invalidar();
        if (DiaDeNegocio.Hoy() != hoy || tenantActual.TenantId != tenant || await usuario.ObtenerUsuarioActualIdAsync() != actor
            || !await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken)
            || !await ContratoAccesoAutorizacion.GestionableAsync(centro.ClienteEmpresarialId, alcanceDatos, cancellationToken)
            || !await alcanceDatos.CentroVisibleAsync(centroId, cancellationToken)
            || !await referenciaCentro.AnyAsync(c => c.ClienteEmpresarialId == centro.ClienteEmpresarialId, cancellationToken))
            return Result.Fallo<QueSeLePediraInboundDto>(NoEncontrado);
        return Result.Exito(resultado with { Comparacion = cambios });

        static Dictionary<Guid, Guid[]> Niveles(IReadOnlyList<RequisitoEfectivo> requisitos) =>
            requisitos.ToDictionary(r => r.TipoDocumentoId,
                r => r.Niveles.Select(n => n.Requisito!.Id).ToArray());
    }

    /// <summary>
    /// Si todas las Actividades y todos los riesgos pedidos están en el catálogo base y se admiten en un contrato, con la misma
    /// definición que <see cref="ActividadContrato.Anadir(Guid, ActividadCatalogo, Guid)"/> y <see cref="RiesgoContrato.Proponer"/>.
    /// </summary>
    private async Task<bool> SeAdmitenAsync(IReadOnlyList<Guid> actividadIds, IReadOnlyList<Guid> riesgoIds, CancellationToken cancellationToken)
    {
        if (actividadIds.Count > 0)
        {
            var actividades = await catalogoContext.CatalogoActividades.Where(a => actividadIds.Contains(a.Id)).ToListAsync(cancellationToken);
            var admitidas = actividades.Where(ActividadContrato.PuedeAnadirse).Select(a => a.Id).ToHashSet();
            if (!actividadIds.All(admitidas.Contains))
                return false;
        }

        if (riesgoIds.Count > 0)
        {
            var riesgos = await catalogoContext.CatalogoRiesgos.Where(r => riesgoIds.Contains(r.Id)).ToListAsync(cancellationToken);
            var admitidos = riesgos.Where(RiesgoContrato.PuedeProponerse).Select(r => r.Id).ToHashSet();
            if (!riesgoIds.All(admitidos.Contains))
                return false;
        }

        return true;
    }

    private async Task<QueSeLePediraInboundDto> ComponerAsync(
        ExigenciasDelCentro exigencias, Guid centroId, Guid clienteEmpresarialId, Guid? contratoAccesoId, Guid contratoParaResolver,
        string? pais, CancellationToken cancellationToken, Guid? trabajador = null)
    {
        var empresa = exigencias.Pedidos(contratoParaResolver, pais, EntidadRequisito.Empresa, null);
        var trabajadores = exigencias.Pedidos(contratoParaResolver, pais, EntidadRequisito.Trabajador, trabajador);
        var fundamentos = await FundamentosDeLaBaseAsync(empresa.Concat(trabajadores), cancellationToken);
        return new QueSeLePediraInboundDto(
            centroId, clienteEmpresarialId, contratoAccesoId, pais, Mapear(exigencias, empresa, fundamentos),
            Mapear(exigencias, trabajadores, fundamentos));
    }

    /// <summary>
    /// El fundamento de cada requisito del catálogo base que adoptan los niveles pedidos, por la misma vía que el resto del código
    /// lee el catálogo base. Se lee aunque el requisito de base se haya retirado después: el nivel lo adoptó y su norma sigue
    /// siendo la que lo funda.
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, string>> FundamentosDeLaBaseAsync(
        IEnumerable<RequisitoEfectivo> pedidos, CancellationToken cancellationToken)
    {
        var ids = pedidos.SelectMany(r => r.Niveles).Select(n => n.Requisito?.RequisitoBaseId).OfType<Guid>().Distinct().ToList();
        if (ids.Count == 0)
            return new Dictionary<Guid, string>();
        var filas = await catalogoContext.CatalogoRequisitosBase
            .Where(r => ids.Contains(r.Id))
            .Select(r => new { r.Id, r.Fundamento })
            .ToListAsync(cancellationToken);
        return filas.ToDictionary(f => f.Id, f => f.Fundamento);
    }

    /// <summary>
    /// La base normativa de un nivel: la que cita el requisito de la plantilla, si la informa (texto libre y opcional) y, si no, el
    /// fundamento del requisito del catálogo base que adopta, que es obligatorio: todo requisito N1 o N2 adopta uno. Nula en un
    /// nivel que no cita ninguna y no adopta ninguno (un requisito propio o una exigencia del Cliente empresarial) y en el que
    /// añade un ajuste «Incluir».
    /// </summary>
    private static string? BaseNormativaDe(NivelExigido nivel, IReadOnlyDictionary<Guid, string> fundamentos) =>
        nivel.Requisito?.BaseNormativa
        ?? (nivel.Requisito?.RequisitoBaseId is { } baseId ? fundamentos.GetValueOrDefault(baseId) : null);

    private static IReadOnlyList<RequisitoQueSePideDto> Mapear(
        ExigenciasDelCentro exigencias, IReadOnlyList<RequisitoEfectivo> pedidos, IReadOnlyDictionary<Guid, string> fundamentos) =>
        pedidos
            .Select(r =>
            {
                var tipo = exigencias.Tipo(r.TipoDocumentoId);
                // R-6 sobre el tipo de hoy, como la aptitud: un tipo que no admite tolerancia, o que no se encuentra, no la tiene.
                var admiteTolerancia = tipo is not null && ReglaToleranciaRequisito.AdmiteTolerancia(tipo);
                var niveles = r.Niveles
                    .Select(n => new NivelQueSePideDto(
                        n.NivelOrigen, n.Capa, EfectoDe(n.BloqueaAcceso, n.BloqueaPago), BaseNormativaDe(n, fundamentos),
                        n.Requisito?.ReferenciaNormativa, n.Vigencias, admiteTolerancia ? n.ToleranciaDias : 0))
                    .OrderBy(n => n.NivelOrigen).ThenBy(n => n.Capa)
                    .ToList();
                return new RequisitoQueSePideDto(
                    r.TipoDocumentoId, tipo?.Nombre ?? "Requisito sin nombre", r.NivelOrigen, EfectoDe(r.BloqueaAcceso, r.BloqueaPago),
                    niveles.Select(n => n.BaseNormativa).FirstOrDefault(b => b is not null), niveles);
            })
            .OrderBy(r => r.NivelOrigen).ThenBy(r => r.Nombre, StringComparer.CurrentCultureIgnoreCase).ThenBy(r => r.TipoDocumentoId)
            .ToList();

    private static EfectoRequisito EfectoDe(bool bloqueaAcceso, bool bloqueaPago) =>
        (bloqueaAcceso ? EfectoRequisito.BloqueaAcceso : EfectoRequisito.SoloAviso)
        | (bloqueaPago ? EfectoRequisito.BloqueaPago : EfectoRequisito.SoloAviso);
}
