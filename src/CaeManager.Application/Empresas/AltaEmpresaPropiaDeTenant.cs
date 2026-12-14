using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Commands.CrearTenantPropietario;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;

namespace CaeManager.Application.Empresas;

/// <summary>El candado de Empresa propia se mantiene hasta que termine la transacción del alta del Tenant.</summary>
public sealed class AltaEmpresaPropiaDeTenant(
    ILimiteEmpresaPropia limite, IEmpresaRepository empresas, IUnitOfWork unidadDeTrabajo) : IAltaEmpresaPropiaDeTenant
{
    public Task<Result> GuardarAsync(string razonSocial, string cifNormalizado, CancellationToken cancellationToken) =>
        limite.SerializarAsync(async ct =>
        {
            if (await limite.ComprobarAltaAsync(0, esIntento: true, ct) is { } error)
                return Result.Fallo(error);

            empresas.Agregar(new Empresa(razonSocial, cifNormalizado));
            await unidadDeTrabajo.SaveChangesAsync(ct);
            return Result.Exito();
        }, cancellationToken);
}
