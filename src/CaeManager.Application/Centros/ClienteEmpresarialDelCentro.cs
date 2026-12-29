using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;

namespace CaeManager.Application.Centros;

/// <summary>
/// Un Centro con la Empresa en posición de Cliente empresarial a la que pertenece, por su razón social.
/// </summary>
public sealed record CentroConClienteEmpresarial(
    Guid CentroId, string NombreCentro, Guid ClienteEmpresarialId, string RazonSocialClienteEmpresarial);

internal sealed class CentroConIdDeClienteEmpresarial
{
    public required Centro Centro { get; init; }
    public required Guid ClienteEmpresarialId { get; init; }
}

/// <summary>
/// Lectura de la pareja Cliente empresarial–Centro que comparten el analizador de la plantilla combinada y el
/// recorte de la vista previa al ámbito (<c>RecorteDeAnalisisAlAmbito</c>): los dos deciden con ella si un Centro de la
/// hoja «ya existe», así que leerla en un solo sitio evita que uno empareje con otra columna que el otro.
///
/// <para>
/// Deuda terminológica, aislada aquí: la columna <c>Centro.ClienteId</c> es el <c>Empresa.Id</c> del Cliente empresarial
/// del Centro (no la Empresa titular, que es <c>Centro.EmpresaId</c>); su estado final es la decisión D1 del plan de
/// migración de Cliente, abierta.
/// </para>
/// </summary>
public static class ClienteEmpresarialDelCentro
{
    /// <summary>Conserva los filtros del Centro sin exigir que la Empresa sea visible para leer su identificador.</summary>
    internal static IQueryable<CentroConIdDeClienteEmpresarial> ConIdDeClienteEmpresarial(this IQueryable<Centro> centros) =>
        centros.Select(c => new CentroConIdDeClienteEmpresarial { Centro = c, ClienteEmpresarialId = c.ClienteId });

    /// <summary>El emparejamiento interno excluye los Centros cuya Empresa no exista o no se vea con los filtros del contexto.</summary>
    public static IQueryable<CentroConClienteEmpresarial> ConSuClienteEmpresarial(
        this IQueryable<Centro> centros, IQueryable<Empresa> empresas, bool ordenarPorClienteEmpresarialYCentro = false)
    {
        var pares = from fila in centros.ConIdDeClienteEmpresarial()
                    join cliente in empresas on fila.ClienteEmpresarialId equals cliente.Id
                    select new { centro = fila.Centro, cliente };

        if (ordenarPorClienteEmpresarialYCentro)
            pares = pares.OrderBy(p => p.cliente.RazonSocial).ThenBy(p => p.centro.Nombre);

        return pares.Select(p => new CentroConClienteEmpresarial(
            p.centro.Id, p.centro.Nombre, p.cliente.Id, p.cliente.RazonSocial));
    }
}
