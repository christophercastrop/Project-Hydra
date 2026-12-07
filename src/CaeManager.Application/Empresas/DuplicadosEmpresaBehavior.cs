using CaeManager.Application.Clientes.Commands.CrearCliente;
using CaeManager.Application.Clientes.Commands.EditarCliente;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas.Commands.CrearEmpresa;
using CaeManager.Application.Empresas.Commands.EditarEmpresa;
using CaeManager.Application.Subcontratas.Commands.CrearSubcontrata;
using CaeManager.Application.Subcontratas.Commands.EditarSubcontrata;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Application.Empresas;

/// <summary>
/// Traduce las violaciones de los índices únicos de CIF y razón social de Empresa en carrera
/// (<see cref="DatoEmpresaDuplicadoException"/>) al mismo error de dominio que da
/// la comprobación previa de cada comando. En altas y ediciones de Cliente empresarial, Empresa y
/// Subcontrata, el detalle de una baja se limita al ámbito efectivo del usuario, incluido el Tenant entero.
/// </summary>
/// <remarks>
/// MediatR construye todos los behaviors para cualquier petición, Queries incluidas,
/// y los contenedores mínimos de los tests de integración solo llevan
/// <c>AddApplication()</c>. El repositorio se resuelve solo al traducir la excepción
/// y el ámbito efectivo solo si hay una Empresa cuyo detalle se podría devolver.
/// </remarks>
public class DuplicadosEmpresaBehavior<TRequest, TResponse>(IServiceProvider proveedor)
    : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
{
    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        try
        {
            var respuesta = await next(cancellationToken);
            return respuesta is ConflictoAltaEmpresa conflicto
                ? (TResponse)(object)Result.Fallo<Guid>(await ResolverConflictoAsync(
                    request, conflicto.Duplicadas, conflicto.EsRazonSocial, esAlta: true, cancellationToken))
                : respuesta;
        }
        catch (DatoEmpresaDuplicadoException ex)
        {
            if (typeof(TResponse) != typeof(Result)
                && (!typeof(TResponse).IsGenericType || typeof(TResponse).GetGenericTypeDefinition() != typeof(Result<>)))
                throw;

            var duplicadas = await LeerDuplicadasAsync(ex, cancellationToken);
            var esAlta = request is CrearClienteCommand or CrearEmpresaCommand or CrearSubcontrataCommand;
            var error = esAlta || request is EditarClienteCommand or EditarEmpresaCommand or EditarSubcontrataCommand
                ? await ResolverConflictoAsync(request, duplicadas, ex.EsRazonSocial, esAlta, cancellationToken, releerAmbito: true)
                : DuplicadosEmpresa.ErrorIdentidadDuplicada(ex.EsRazonSocial, PrefijoCodigo(request), duplicadas.Any(e => e.EstaEliminado));
            if (esAlta)
                return (TResponse)(object)Result.Fallo<Guid>(error);
            if (typeof(TResponse) == typeof(Result))
                return (TResponse)(object)Result.Fallo(error);
            var metodo = typeof(Result).GetMethod(nameof(Result.Fallo), 1, [typeof(Error)])!
                .MakeGenericMethod(typeof(TResponse).GetGenericArguments()[0]);
            return (TResponse)metodo.Invoke(null, [error])!;
        }
    }

    private async Task<IReadOnlyList<Empresa>> LeerDuplicadasAsync(DatoEmpresaDuplicadoException choque,
        CancellationToken cancellationToken)
    {
        if (choque.Valores.Count == 0)
            return [];

        // El handler ya salió de su transacción. Se consultan las candidatas del Tenant propietario actual.
        var repositorio = proveedor.GetRequiredService<IEmpresaRepository>();
        var duplicadas = new List<Empresa>();
        foreach (var valor in choque.Valores)
        {
            var duplicada = choque.EsRazonSocial
                ? await repositorio.ObtenerDuplicadaPorRazonSocialAsync(valor, cancellationToken: cancellationToken)
                : await repositorio.ObtenerDuplicadaPorCifAsync(valor, cancellationToken: cancellationToken);
            if (duplicada is not null)
                duplicadas.Add(duplicada);
        }

        return duplicadas;
    }

    private async Task<Error> ResolverConflictoAsync(TRequest request, IReadOnlyList<Empresa> duplicadas, bool esRazonSocial,
        bool esAlta, CancellationToken cancellationToken, bool releerAmbito = false)
    {
        var prefijoCodigo = PrefijoCodigo(request);
        if (!duplicadas.Any(e => e.EstaEliminado) || proveedor.GetService<IAlcanceDatosService>() is not { } alcance)
            return DuplicadosEmpresa.ErrorIdentidadDuplicada(esRazonSocial, prefijoCodigo);

        // La colisión pudo esperar a otra transacción después de memoizar el ámbito en el handler.
        if (releerAmbito)
            proveedor.GetService<IInvalidadorAlcance>()?.Invalidar();

        // En un alta con varias candidatas, la primera coincidencia visible determina el detalle.
        foreach (var duplicada in duplicadas)
        {
            if (duplicada.EstaEliminado)
            {
                if (await DuplicadosEmpresa.PuedeDetallarBajaAsync(alcance, duplicada, cancellationToken))
                    return DuplicadosEmpresa.ErrorIdentidadDuplicada(esRazonSocial, prefijoCodigo, dadaDeBaja: true);
            }
            else if (esAlta && await alcance.EmpresaEnAlgunAlcanceDeCarteraAsync(duplicada.Id, cancellationToken))
            {
                break;
            }
        }
        return DuplicadosEmpresa.ErrorIdentidadDuplicada(esRazonSocial, prefijoCodigo);
    }

    // El mismo código que devuelve la comprobación previa de cada comando.
    private static string PrefijoCodigo(TRequest request) => request switch
    {
        CrearClienteCommand or EditarClienteCommand => "Cliente",
        CrearSubcontrataCommand or EditarSubcontrataCommand => "Subcontrata",
        _ => "Empresa"
    };
}
