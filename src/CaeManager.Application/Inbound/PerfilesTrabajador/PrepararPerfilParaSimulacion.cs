using CaeManager.Application.Inbound.CatalogoBase;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using CaeManager.Domain.Inbound.Requisitos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.PerfilesTrabajador;

internal enum ReferenciaPerfil { Puesto, Actividad, Riesgo }
internal enum ProblemaReferenciaPerfil { Ausente, Ambigua, Retirada }
internal sealed record IncidenciaCatalogoPerfil(ReferenciaPerfil Referencia, string Codigo, ProblemaReferenciaPerfil Problema);
internal sealed record PreparacionPerfil(PerfilLeidoParaSimulacion? Perfil, IReadOnlyList<IncidenciaCatalogoPerfil> Incidencias);

/// <summary>Solo para simulaciones con lecturas ya autorizadas. Una referencia no resuelta impide usar un perfil parcial.</summary>
internal sealed class PrepararPerfilParaSimulacion(ICatalogoBaseQueryContext catalogo)
{
    internal Task<PreparacionPerfil> DesdeTecAsync(Guid tenantTce, Guid contrato, Guid tenantTec, Guid trabajador,
        DeclaracionPerfilTrabajador vigente, DateOnly dia, CancellationToken ct)
    {
        if (vigente.VigenteDesde > dia)
            throw new ArgumentException("La declaración todavía no es efectiva.", nameof(vigente));
        return DesdeTceAsync(tenantTce, contrato, tenantTec, trabajador,
            new(trabajador, vigente.CodigoPuesto, vigente.CodigosActividades, vigente.CodigosRiesgos), ct);
    }

    internal async Task<PreparacionPerfil> DesdeTceAsync(Guid tenantTce, Guid contrato, Guid tenantTec, Guid trabajador,
        PerfilInboundDto lectura, CancellationToken ct)
    {
        if (tenantTce == Guid.Empty || tenantTec == Guid.Empty || tenantTce == tenantTec || contrato == Guid.Empty
            || trabajador == Guid.Empty || lectura.TrabajadorId != trabajador)
            throw new ArgumentException("La lectura debe corresponder al Trabajador y a dos Tenants distintos.");
        var puesto = lectura.CodigoPuesto;
        var actividades = lectura.CodigosActividades.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var riesgos = lectura.CodigosRiesgos.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var incidencias = new List<IncidenciaCatalogoPerfil>();
        var puestos = await catalogo.CatalogoPuestos.Where(p => p.Codigo == puesto)
            .Select(p => new Entrada(p.Codigo, p.Id, p.Activo)).Take(2).ToListAsync(ct);
        var candidatas = actividades.Length == 0 ? [] : await catalogo.CatalogoActividades.Where(a => actividades.Contains(a.Codigo))
            .Select(a => new Entrada(a.Codigo, a.Id, a.Activa)).ToListAsync(ct);
        var candidatos = riesgos.Length == 0 ? [] : await catalogo.CatalogoRiesgos.Where(r => riesgos.Contains(r.Codigo))
            .Select(r => new Entrada(r.Codigo, r.Id, r.Activo)).ToListAsync(ct);

        var puestoId = Resolver(ReferenciaPerfil.Puesto, [puesto], puestos);
        var actividadIds = Resolver(ReferenciaPerfil.Actividad, actividades, candidatas);
        var riesgoIds = Resolver(ReferenciaPerfil.Riesgo, riesgos, candidatos);
        if (incidencias.Count != 0)
            return new(null, incidencias.AsReadOnly());
        return new(new(tenantTce, contrato, tenantTec, trabajador, puestoId.Single(), actividadIds, riesgoIds), []);

        IReadOnlyCollection<Guid> Resolver(ReferenciaPerfil clase, string[] codigos, List<Entrada> filas)
        {
            var porCodigo = filas.ToLookup(f => f.Codigo, StringComparer.Ordinal);
            var ids = new List<Guid>();
            foreach (var codigo in codigos)
            {
                var encontrados = porCodigo[codigo].Take(2).ToArray();
                if (encontrados is [{ Activa: true } una])
                    ids.Add(una.Id);
                else
                    incidencias.Add(new(clase, codigo, encontrados.Length switch
                    {
                        0 => ProblemaReferenciaPerfil.Ausente,
                        1 => ProblemaReferenciaPerfil.Retirada,
                        _ => ProblemaReferenciaPerfil.Ambigua
                    }));
            }
            return ids.AsReadOnly();
        }
    }

    private sealed record Entrada(string Codigo, Guid Id, bool Activa);
}
