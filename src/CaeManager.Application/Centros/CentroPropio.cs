using CaeManager.Application.Empresas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Centros;

/// <summary>La Empresa propia del Tenant propietario como titular de un Centro.</summary>
internal sealed record TitularPropia(bool EstaEliminada);

/// <summary>
/// Un Centro propio es el que tiene como Empresa titular la Empresa propia del Tenant propietario (issue 748). Su nombre no se
/// repite, y sin índice único eso solo se sostiene si todo lo que crea, renombra o restaura uno lo comprueba bajo el mismo
/// candado (<see cref="ILimiteEmpresaPropia.SerializarAsync"/>). Renombrar el Centro de un
/// Cliente empresarial no toma ese candado; crearlo o restaurarlo sí, porque también lo toma la baja de sus Empresas.
/// </summary>
internal static class CentroPropio
{
    internal static readonly Error NombreDuplicado = Error.Crear(
        "Centro.NombreDuplicado", "Tu organización ya tiene un centro con este nombre.");

    internal static readonly Error EmpresaDadaDeBaja = Error.Crear(
        "Centro.EmpresaPropiaDadaDeBaja",
        "La empresa de tu organización está dada de baja. Restáurala antes de restaurar este centro.");

    /// <summary>La titular si es la Empresa propia, también dada de baja; <c>null</c> si es cualquier otra.</summary>
    internal static Task<TitularPropia?> TitularAsync(
        IEmpresasQueryContext empresas, Centro centro, CancellationToken cancellationToken) =>
        EmpresasDelCentro(empresas, centro, soloTitular: true)
            .Where(e => e.EsPropia)
            .Select(e => new TitularPropia(e.EstaEliminado))
            .FirstOrDefaultAsync(cancellationToken);

    internal static Task<bool> HayEmpresaDeBajaAsync(
        IEmpresasQueryContext empresas, Centro centro, CancellationToken cancellationToken) =>
        EmpresasDelCentro(empresas, centro, soloTitular: false)
            .AnyAsync(e => e.EstaEliminado, cancellationToken);

    // Las dos claves externas del Centro incluyen el Tenant propietario. RLS sigue aplicándose.
    private static IQueryable<Empresa> EmpresasDelCentro(IEmpresasQueryContext empresas, Centro centro, bool soloTitular) =>
        empresas.Empresas.IgnoreQueryFilters()
            .Where(e => e.TenantId == centro.TenantId
                && (e.Id == centro.ClienteId || (!soloTitular && e.Id == centro.EmpresaId)));

    /// <summary>Si otro Centro activo de la misma titular ya usa el nombre, sin contar espacios ni mayúsculas.</summary>
    internal static Task<bool> NombreOcupadoAsync(
        ICentroRepository centros, Centro centro, string nombre, CancellationToken cancellationToken) =>
        centros.ExisteConNombreEnClienteAsync(centro.ClienteId, nombre.Trim(), centro.Id, cancellationToken);
}
