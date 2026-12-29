using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;

/// <summary>Datos de presentación de los contratos de acceso visibles, identificados por su Id.</summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerDatosDeFilasContratoAccesoQuery(IReadOnlyList<Guid> ContratoIds)
    : IRequest<IReadOnlyList<DatosFilaContratoAccesoDto>>
{
    public bool IncluirNombresDeParticipaciones { get; init; }
    public bool IncluirEmpresasParaBusqueda { get; init; }
}

public sealed record EmpresaParaBusquedaDto(string RazonSocial, string? Cif);

public record DatosFilaContratoAccesoDto(
    Guid ContratoAccesoId, string? EmpresaNombre, string? EmpresaCif, string? CentroNombre, string? ClienteEmpresarialNombre)
{
    /// <summary>Para la ficha y el listado de Centros. Las Empresas contratistas no visibles no aportan ninguna entrada.</summary>
    public IReadOnlyDictionary<Guid, string>? NombresPorParticipacion { get; init; }
    public IReadOnlyList<EmpresaParaBusquedaDto> EmpresasParaBusqueda { get; init; } = [];

    /// <summary>El Centro del contrato está dado de baja: no se ofrece para nada nuevo.</summary>
    public bool CentroDeBaja { get; init; }
}

public class ObtenerDatosDeFilasContratoAccesoQueryHandler(
    IContratosAccesoQueryContext contratosContext, ICentrosQueryContext centrosContext, IEmpresasQueryContext empresasContext,
    IAlcanceDatosService alcanceDatos, IAutorizacionInbound autorizacionInbound, ITenantActual tenantActual, ICurrentUserService usuario)
    : IRequestHandler<ObtenerDatosDeFilasContratoAccesoQuery, IReadOnlyList<DatosFilaContratoAccesoDto>>
{
    public async Task<IReadOnlyList<DatosFilaContratoAccesoDto>> Handle(
        ObtenerDatosDeFilasContratoAccesoQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken))
            return [];

        if (tenantActual.TenantId is not { } tenantId || request.ContratoIds.Count == 0)
            return [];

        var contratos = await ContratoAccesoAutorizacion.VisiblesAsync(
            contratosContext.ContratosAcceso.Where(c => c.TenantId == tenantId && request.ContratoIds.Contains(c.Id)),
            alcanceDatos, cancellationToken);

        var centros = centrosContext.Centros.Where(c => c.TenantId == tenantId);
        var centrosVisibles = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);
        if (centrosVisibles is not null)
            centros = centros.Where(c => centrosVisibles.Contains(c.Id));

        var empresas = empresasContext.Empresas.Where(e => e.TenantId == tenantId && !e.EstaEliminado);
        // El selector exige las dos Empresas del Centro de Trabajo. La Empresa titular se comprueba en la proyección.
        centros = centros.Where(c => empresas.Any(e => e.Id == c.EmpresaId));

        var empresasContratistas = await EmpresasContratistasInbound.ParaPresentacionAsync(
            empresas, alcanceDatos, usuario, cancellationToken);

        var centrosVigentes = contratosContext.CentrosVigentes;
        var filas =
            from contrato in contratos
            join empresa in empresasContratistas on contrato.EmpresaContratistaId equals empresa.Id into empresasDelContrato
            from empresa in empresasDelContrato.DefaultIfEmpty()
            join centro in centros on contrato.CentroId equals centro.Id into centrosDelContrato
            from centro in centrosDelContrato.DefaultIfEmpty()
            join clienteEmpresarial in empresas on contrato.ClienteEmpresarialId equals clienteEmpresarial.Id into clientesDelContrato
            from clienteEmpresarial in clientesDelContrato.DefaultIfEmpty()
            select new
            {
                contrato,
                Datos = new DatosFilaContratoAccesoDto(
                    contrato.Id, empresa == null ? null : empresa.RazonSocial, empresa == null ? null : empresa.Cif,
                    centro == null || clienteEmpresarial == null ? null : centro.Nombre,
                    // En un Centro propio la titular es la Empresa propia, no un Cliente empresarial: no se presenta como tal.
                    centro == null || clienteEmpresarial == null || clienteEmpresarial.EsPropia ? null : clienteEmpresarial.RazonSocial)
                {
                    CentroDeBaja = !centrosVigentes.Contains(contrato.CentroId)
                }
            };

        if (!request.IncluirNombresDeParticipaciones && !request.IncluirEmpresasParaBusqueda)
            return await filas.Select(f => f.Datos).ToListAsync(cancellationToken);

        // La ficha y la búsqueda comparten las razones sociales visibles, incluidas las retiradas y anuladas.
        // Solo la Empresa contratista principal aporta el CIF que muestra la ficha.
        var conHistorial = await (
            from fila in filas
            select new
            {
                fila.Datos,
                Historial = (from participacion in fila.contrato.Participaciones
                             join empresa in empresasContratistas on participacion.EmpresaContratistaId equals empresa.Id
                             select new
                             {
                                 participacion.Id,
                                 empresa.RazonSocial,
                                 EsPrincipal = empresa.Id == fila.contrato.EmpresaContratistaId
                             }).ToList()
            }).ToListAsync(cancellationToken);

        return conHistorial.Select(f => f.Datos with
        {
            NombresPorParticipacion = request.IncluirNombresDeParticipaciones
                ? f.Historial.ToDictionary(p => p.Id, p => p.RazonSocial) : null,
            EmpresasParaBusqueda = request.IncluirEmpresasParaBusqueda
                ? f.Historial.Select(p => new EmpresaParaBusquedaDto(p.RazonSocial, p.EsPrincipal ? f.Datos.EmpresaCif : null))
                    .Distinct().ToList() : []
        }).ToList();
    }
}
