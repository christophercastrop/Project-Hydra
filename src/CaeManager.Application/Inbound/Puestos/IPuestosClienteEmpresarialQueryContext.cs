using CaeManager.Domain.Inbound.Puestos;

namespace CaeManager.Application.Inbound.Puestos;

/// <summary>Lectura sin tracking de los puestos propios y de los habilitados de los Clientes empresariales del Tenant propietario.</summary>
public interface IPuestosClienteEmpresarialQueryContext
{
    IQueryable<PuestoClienteEmpresarial> PuestosClienteEmpresarial { get; }
    IQueryable<HabilitacionPuestoClienteEmpresarial> HabilitacionesPuestoClienteEmpresarial { get; }
}
