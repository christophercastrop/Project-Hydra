using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;

namespace CaeManager.Domain.Inbound.Puestos;

/// <summary>
/// Si un puesto está habilitado para un Cliente empresarial del Tenant propietario. Apunta a un puesto del catálogo común o a
/// uno propio de ese Cliente empresarial, nunca a los dos; así el catálogo, que comparten todos los Tenants, no se toca. Una
/// fila por Cliente empresarial y puesto. Sin fila, el puesto no está habilitado.
/// </summary>
public sealed class HabilitacionPuestoClienteEmpresarial : EntidadBase
{
    public Guid ClienteEmpresarialId { get; private set; }

    public Guid? PuestoCatalogoId { get; private set; }

    public Guid? PuestoPropioId { get; private set; }

    public bool Habilitado { get; private set; }

    private HabilitacionPuestoClienteEmpresarial()
    {
    }

    public static HabilitacionPuestoClienteEmpresarial DelCatalogo(Guid clienteEmpresarialId, PuestoCatalogo puesto, bool habilitado)
    {
        ArgumentNullException.ThrowIfNull(puesto);
        if (clienteEmpresarialId == Guid.Empty)
            throw new ArgumentException("Elige un Cliente.");
        if (!puesto.Activo)
            throw new InvalidOperationException("Este puesto ya no está en el catálogo.");
        return new() { ClienteEmpresarialId = clienteEmpresarialId, PuestoCatalogoId = puesto.Id, Habilitado = habilitado };
    }

    /// <summary>El Cliente empresarial es el del puesto: no se habilita el de otro.</summary>
    public static HabilitacionPuestoClienteEmpresarial DelPropio(PuestoClienteEmpresarial puesto, bool habilitado)
    {
        ArgumentNullException.ThrowIfNull(puesto);
        return new() { ClienteEmpresarialId = puesto.ClienteEmpresarialId, PuestoPropioId = puesto.Id, Habilitado = habilitado };
    }

    public void Establecer(bool habilitado) => Habilitado = habilitado;
}
