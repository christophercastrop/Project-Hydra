using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Documentos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

internal sealed record TipoValidacionInbound(Guid Id, string Nombre, AmbitoAplicacion AmbitoAplicacion, bool SoloConclusionAptitud,
    bool RevelaSalud = false);

/// <summary>El catálogo completo del Tenant TCE decide la unicidad antes de acotar al pedido del contrato.</summary>
internal sealed class CatalogoValidacionInbound(IEnumerable<TipoValidacionInbound> activos)
{
    private readonly Dictionary<AmbitoAplicacion, Dictionary<string, TipoValidacionInbound>> _tipos = activos
        .GroupBy(t => t.AmbitoAplicacion)
        .ToDictionary(ambito => ambito.Key, ambito => ambito
            .GroupBy(t => t.Nombre, NombreTipoDocumento.Comparador)
            .Where(nombre => nombre.Count() == 1)
            .ToDictionary(nombre => nombre.Key, nombre => nombre.Single(), NombreTipoDocumento.Comparador));

    public static async Task<CatalogoValidacionInbound> LeerAsync(ITiposDocumentoQueryContext contexto, CancellationToken ct) =>
        new(await contexto.TiposDocumento
            .Where(t => !t.Archivado
                        && (t.AmbitoAplicacion == AmbitoAplicacion.Trabajador || t.AmbitoAplicacion == AmbitoAplicacion.Empresa))
            .Select(t => new TipoValidacionInbound(t.Id, t.Nombre, t.AmbitoAplicacion, t.SoloConclusionAptitud,
                t.Sensibilidad == SensibilidadDocumental.CategoriaEspecialSalud))
            .ToListAsync(ct));

    public TipoValidacionInbound? Resolver(DocumentoInboundDto documento) =>
        Resolver(documento.TrabajadorId, documento.TipoDocumentoNombre);

    internal TipoValidacionInbound? Resolver(Guid? trabajadorId, string nombre) =>
        _tipos.GetValueOrDefault(trabajadorId is null ? AmbitoAplicacion.Empresa : AmbitoAplicacion.Trabajador)
            ?.GetValueOrDefault(nombre);
}
