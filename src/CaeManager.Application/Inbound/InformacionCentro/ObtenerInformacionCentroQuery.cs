using CaeManager.Application.Centros;
using CaeManager.Application.Inbound.Comercial;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.InformacionCentro;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.InformacionCentro;

/// <summary>Una versión de un documento de Información del Centro, sin la referencia del archivo.</summary>
public sealed record VersionInformacionCentroDto(
    Guid Id,
    int Numero,
    string NombreArchivo,
    string HuellaSha256,
    string? Cambio,
    DateTime PublicadaEnUtc,
    DateOnly PlazoAcuseHasta,
    DateTime? SustituidaEnUtc);

/// <summary>
/// El acuse de la versión vigente por una Empresa contratista. <see cref="Esperada"/>: tiene hoy una Participación vigente
/// en un contrato de acceso vigente del Centro, así que se le pide el acuse. Una que acusó y ya no participa sale igual, con
/// <see cref="Esperada"/> a false. <see cref="EmpresaContratista"/> es el nombre de la Empresa contraparte del Tenant TCE
/// con que la representa en sus contratos, o null si no la encuentra o si el actor no puede verla (R1-06, ver
/// <see cref="ObtenerInformacionCentroQuery"/>); <see cref="FirmanteNombre"/> y <see cref="FirmanteCargo"/> siguen la misma
/// regla de autoridad (solo con acceso total, el firmante de un acuse sin Participación legible sale aunque la razón social
/// falte). <see cref="PorOperadorCaeExterno"/>: acusó una persona de un Operador CAE externo que opera el Tenant TEC.
/// </summary>
public sealed record AcuseEmpresaContratistaDto(
    Guid TenantContratistaId,
    string? EmpresaContratista,
    bool Esperada,
    DateTime? AcusadoEnUtc,
    string? FirmanteNombre,
    string? FirmanteCargo,
    bool PorOperadorCaeExterno);

/// <summary>Un documento de Información del Centro con su versión vigente, su historial y los acuses de la vigente.</summary>
public sealed record InformacionCentroDto(
    Guid DocumentoId,
    Guid CentroId,
    string Centro,
    string Nombre,
    TipoInformacionCentro Tipo,
    ModalidadAcuseInformacion Modalidad,
    Guid Version,
    VersionInformacionCentroDto Vigente,
    IReadOnlyList<VersionInformacionCentroDto> Versiones,
    IReadOnlyList<AcuseEmpresaContratistaDto> Empresas);

/// <summary>
/// La Información del Centro del Tenant TCE activo (tarjeta 15): sus documentos, de un Centro o de todos los que el actor
/// ve, con la versión vigente, el historial (de la más nueva a la más antigua) y quién ha acusado la vigente. Solo con la
/// capacidad Leer del lado del Tenant TCE; sin ella, lista vacía. Los Centros los acota la Asignación de Cartera
/// (<see cref="IAlcanceDatosService.ObtenerCentroIdsVisiblesAsync"/>).
///
/// <para>
/// R1-06 (DECISION_LOG, 2026-12-10, punto 4): la razón social de cada Empresa contratista y el firmante de su acuse siguen la
/// autoridad por Cliente empresarial, con la misma regla de presentación que
/// <see cref="ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso.ObtenerDatosDeFilasContratoAccesoQuery"/>: se toman
/// de una Participación del Tenant TEC en un contrato de acceso visible (<see cref="ContratoAccesoAutorizacion"/>) y, con un
/// papel distinto de Inbound, de una Empresa contratista dentro del ámbito de lectura de Empresas
/// (<see cref="IAlcanceDatosService.ObtenerEmpresaIdsVisiblesAsync"/>). La fila se conserva siempre (el Tenant TEC, si se
/// espera su acuse, cuándo acusó y si lo hizo un Operador CAE externo). Si el actor no tiene acceso total
/// (<see cref="ContratoAccesoAutorizacion.TieneAccesoTotalAsync"/>; la cartera universal, el papel Inbound de Q25 y la entrada
/// por Asignación de Operación no lo son) y ninguna Participación del Tenant TEC cumple esa regla, la razón social y el
/// firmante van a null, también cuando el contrato ya no se lee. No se descartan contratos ni acuses.
/// </para>
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerInformacionCentroQuery(Guid? CentroId = null) : IRequest<IReadOnlyList<InformacionCentroDto>>;

public class ObtenerInformacionCentroQueryHandler(
    IAutorizacionInbound autorizacionInbound,
    IAlcanceDatosService alcanceDatos,
    IInformacionCentroQueryContext informacionContext,
    ICentrosQueryContext centrosContext,
    IContratosAccesoQueryContext contratosContext,
    IEmpresasQueryContext empresasContext,
    ILineaInboundQueryContext lineaContext,
    ICurrentUserService usuario,
    TimeProvider reloj)
    : IRequestHandler<ObtenerInformacionCentroQuery, IReadOnlyList<InformacionCentroDto>>
{
    public async Task<IReadOnlyList<InformacionCentroDto>> Handle(ObtenerInformacionCentroQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken))
            return [];

        var visibles = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);
        if (request.CentroId is { } pedido && visibles is not null && !visibles.Contains(pedido))
            return [];

        var documentos = await informacionContext.DocumentosInformacionCentro
            .Where(d => !d.EstaEliminado)
            .Where(d => request.CentroId == null || d.CentroId == request.CentroId)
            .Where(d => visibles == null || visibles.Contains(d.CentroId))
            .ToListAsync(cancellationToken);
        if (documentos.Count == 0)
            return [];

        var documentoIds = documentos.Select(d => d.Id).ToList();
        var centroIds = documentos.Select(d => d.CentroId).Distinct().ToList();

        var versiones = (await informacionContext.VersionesInformacionCentro
                .Where(v => documentoIds.Contains(v.DocumentoId))
                .ToListAsync(cancellationToken))
            .ToLookup(v => v.DocumentoId);
        var vigenteIds = versiones.SelectMany(g => g).Where(v => v.Estado == EstadoVersionInformacionCentro.Publicada)
            .Select(v => v.Id).ToList();
        var acuses = (await informacionContext.AcusesInformacionCentro
                .Where(a => vigenteIds.Contains(a.VersionId))
                .ToListAsync(cancellationToken))
            .ToLookup(a => a.VersionId);

        var filasCentro = await centrosContext.Centros
            .Where(c => centroIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Nombre, c.EstaEliminado })
            .ToListAsync(cancellationToken);
        var centros = filasCentro.ToDictionary(c => c.Id, c => c.Nombre);
        var centrosSinBaja = filasCentro.Where(c => !c.EstaEliminado).Select(c => c.Id).ToHashSet();

        // Las Empresas contratistas de cada Centro: por las Participaciones con Tenant TEC de sus contratos de acceso. Se espera
        // el acuse del Tenant TEC al que la función definer (AlcanceDelTenantTec) deja listar y acusar, con la misma condición
        // que app_inbound_tenant_contratista_del_contrato: el Centro no está dado de baja, el Tenant TCE tiene hoy la línea
        // Inbound vigente, el contrato está vigente y sus Participaciones vigentes con Tenant TEC nombran uno solo.
        var hoy = DiaDeNegocio.Hoy();
        var ahora = reloj.GetUtcNow().UtcDateTime;
        var tenantsPropietarios = documentos.Select(d => d.TenantId).Distinct().ToList();
        var conLineaInbound = (await lineaContext.ProductosContratados.AsNoTracking()
                .Where(pc => tenantsPropietarios.Contains(pc.TenantId) && pc.Linea == LineaProductoContratado.Inbound
                    && pc.Estado == EstadoProductoContratado.Vigente && !pc.EstaEliminado && pc.VigenteDesdeUtc <= ahora)
                .Select(pc => pc.TenantId)
                .ToListAsync(cancellationToken))
            .ToHashSet();
        var contratos = await contratosContext.ContratosAcceso.AsNoTracking()
            .Include(c => c.Participaciones)
            .Where(c => centroIds.Contains(c.CentroId))
            .ToListAsync(cancellationToken);
        var esperados = contratos
            .Where(c => centrosSinBaja.Contains(c.CentroId) && conLineaInbound.Contains(c.TenantId) && c.VigenteEn(hoy))
            .Select(c => new
            {
                c.CentroId,
                Tenants = c.Participaciones.Where(p => p.TenantContratistaId is not null && p.VigenteEn(hoy))
                    .Select(p => p.TenantContratistaId!.Value).Distinct().ToList(),
            })
            .Where(c => c.Tenants.Count == 1)
            .Select(c => (c.CentroId, Tenant: c.Tenants[0]))
            .ToHashSet();

        // R1-06: qué Participaciones pueden dar nombre y firmante a la fila. Solo cambia la presentación: Esperada y las filas
        // siguen saliendo de todos los contratos del Centro, visibles o no.
        var contratosVisibles = (await ContratoAccesoAutorizacion.VisiblesAsync(contratos.AsQueryable(), alcanceDatos, cancellationToken))
            .Select(c => c.Id)
            .ToHashSet();
        // Con papel Inbound basta el contrato visible (Q25). En el Tenant de origen rige el ámbito de lectura de Empresas.
        var empresasVisibles = await usuario.ObtenerPapelActivoAsync() != PapelActivo.Inbound
            ? await alcanceDatos.ObtenerEmpresaIdsVisiblesAsync(cancellationToken)
            : null;
        var sinAccesoTotal = empresasVisibles is not null
            || !await ContratoAccesoAutorizacion.TieneAccesoTotalAsync(alcanceDatos, cancellationToken);

        var participaciones = contratos
            .SelectMany(c => c.Participaciones
                .Where(p => p.TenantContratistaId is not null && !p.EstaEliminado)
                .Select(p => new
                {
                    c.CentroId,
                    TenantContratistaId = p.TenantContratistaId!.Value,
                    p.EmpresaContratistaId,
                    Vigente = p.VigenteEn(hoy) && esperados.Contains((c.CentroId, p.TenantContratistaId!.Value)),
                    Presentable = contratosVisibles.Contains(c.Id)
                        && (empresasVisibles is null || empresasVisibles.Contains(p.EmpresaContratistaId)),
                }))
            .ToList();
        var empresaIds = participaciones.Where(p => p.Presentable).Select(p => p.EmpresaContratistaId).Distinct().ToList();
        var empresas = await empresasContext.Empresas
            .Where(e => empresaIds.Contains(e.Id))
            .Select(e => new { e.Id, e.RazonSocial })
            .ToDictionaryAsync(e => e.Id, e => e.RazonSocial, cancellationToken);

        return documentos
            .Select(d =>
            {
                var suyas = versiones[d.Id].OrderByDescending(v => v.Numero).ToList();
                var vigente = suyas.Single(v => v.Estado == EstadoVersionInformacionCentro.Publicada);
                var delCentro = participaciones.Where(p => p.CentroId == d.CentroId).ToList();
                var acusesVigente = acuses[vigente.Id].ToDictionary(a => a.TenantContratistaId);
                var tenants = delCentro.Where(p => p.Vigente).Select(p => p.TenantContratistaId)
                    .Concat(acusesVigente.Keys)
                    .Distinct();

                var filas = tenants
                    .Select(tenant =>
                    {
                        var participacion = delCentro.Where(p => p.TenantContratistaId == tenant && p.Presentable)
                            .OrderByDescending(p => p.Vigente).FirstOrDefault();
                        var nombre = participacion is not null && empresas.TryGetValue(participacion.EmpresaContratistaId, out var razon)
                            ? razon : null;
                        acusesVigente.TryGetValue(tenant, out var acuse);
                        // El firmante sigue la regla de la razón social: sin acceso total, sin una Participación presentable no
                        // se nombra, tampoco si el contrato que lo justificaba ya no se lee (dado de baja). Con acceso total, toda
                        // Participación es presentable y el firmante sale como antes.
                        var firmante = participacion is null && sinAccesoTotal ? null : acuse;
                        return new AcuseEmpresaContratistaDto(
                            tenant, nombre, delCentro.Any(p => p.TenantContratistaId == tenant && p.Vigente),
                            acuse?.AcusadoEnUtc, firmante?.FirmanteNombre, firmante?.FirmanteCargo, acuse?.TenantOrigenId is not null);
                    })
                    .OrderBy(f => f.EmpresaContratista ?? string.Empty, StringComparer.CurrentCulture)
                    .ThenBy(f => f.TenantContratistaId)
                    .ToList();

                return new InformacionCentroDto(
                    d.Id, d.CentroId, centros.GetValueOrDefault(d.CentroId, string.Empty), d.Nombre, d.Tipo, d.Modalidad, d.Version,
                    Dto(vigente), suyas.Select(Dto).ToList(), filas);
            })
            .OrderBy(d => d.Centro, StringComparer.CurrentCulture)
            .ThenBy(d => d.Nombre, StringComparer.CurrentCulture)
            .ThenBy(d => d.DocumentoId)
            .ToList();
    }

    private static VersionInformacionCentroDto Dto(VersionInformacionCentro v) =>
        new(v.Id, v.Numero, v.NombreArchivo, v.HuellaSha256, v.Cambio, v.PublicadaEnUtc, v.PlazoAcuseHasta, v.SustituidaEnUtc);
}
