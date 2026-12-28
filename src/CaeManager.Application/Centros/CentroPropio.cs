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
/// candado (<see cref="ILimiteEmpresaPropia.SerializarAsync"/>). Los Centros de un Cliente empresarial siguen la misma regla.
/// Editar un Centro sin cambiarle el nombre no lo comprueba ni toma el candado: no puede dejar dos iguales donde no los había.
/// La Empresa titular de un Centro no cambia después del alta.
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

    /// <summary>Si el nombre pedido es el que el Centro ya tiene, comparado como en <see cref="NombreOcupadoAsync(ICentroRepository, Centro, string, CancellationToken)"/>.</summary>
    internal static bool ConservaElNombre(Centro centro, string nombre) =>
        string.Equals(centro.Nombre, Centro.NormalizarNombre(nombre), StringComparison.OrdinalIgnoreCase);

    /// <summary>Si otro Centro activo de la misma titular ya usa el nombre, sin contar los espacios de los extremos ni las mayúsculas.</summary>
    internal static Task<bool> NombreOcupadoAsync(
        ICentroRepository centros, Centro centro, string nombre, CancellationToken cancellationToken) =>
        NombreOcupadoAsync(centros, centro.ClienteId, nombre, centro.Id, cancellationToken);

    /// <inheritdoc cref="NombreOcupadoAsync(ICentroRepository, Centro, string, CancellationToken)"/>
    internal static Task<bool> NombreOcupadoAsync(
        ICentroRepository centros, Guid titularId, string nombre, Guid? excluirId, CancellationToken cancellationToken) =>
        centros.ExisteConNombreEnClienteAsync(titularId, Centro.NormalizarNombre(nombre), excluirId, cancellationToken);
}
