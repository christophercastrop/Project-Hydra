using CaeManager.Application.Empresas;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Trabajadores.Deteccion;

/// <summary>A quién se avisa de los cambios de personal de una Empresa: una sola regla para la detección y para su relevo.</summary>
internal static class ClientesVinculadosDeEmpresa
{
    /// <summary>
    /// Los Clientes empresariales con relación vigente. F4.2c — la arista sustituye a la tabla puente. El JOIN discriminador
    /// (EsCritico != null) hace explícito que aquí solo cuentan Clientes reales: RelacionEmpresarial.ClienteId contiene una
    /// Empresa propia en la shape Subcontrata→Empresa, y la configuración de lectura IA por cliente no aplica a esas.
    /// </summary>
    public static Task<List<Guid>> ClientesVinculadosAsync(
        this IEmpresasQueryContext contexto, Guid empresaId, CancellationToken cancellationToken) => (
        from r in contexto.RelacionesEmpresariales
        where r.ProveedoraId == empresaId && r.VigenciaHasta == null
        join c in contexto.Empresas.Where(e => e.EsCritico != null)
            on r.ClienteId equals c.Id
        select r.ClienteId)
        .ToListAsync(cancellationToken);

    /// <summary>Los Gestores CAE de referencia de esos Clientes empresariales, cada uno una vez.</summary>
    public static Task<List<Guid>> GestoresDeReferenciaAsync(
        this IEmpresasQueryContext contexto, IReadOnlyList<Guid> clientesVinculados, CancellationToken cancellationToken) =>
        contexto.Empresas
            .Where(c => clientesVinculados.Contains(c.Id) && c.EjecutivoUsuarioId != null)
            .Select(c => c.EjecutivoUsuarioId!.Value)
            .Distinct()
            .ToListAsync(cancellationToken);
}
