using CaeManager.Application.Clientes.Commands.CrearCliente;
using CaeManager.Application.Clientes.Commands.EditarCliente;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas.Commands.CrearEmpresa;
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
/// la comprobación previa de cada comando. En las altas de Cliente empresarial, Empresa y
/// Subcontrata, identifica el dato duplicado y solo detalla el estado de una Empresa dentro del ámbito efectivo del usuario.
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
                ? (TResponse)(object)Result.Fallo<Guid>(await ResolverAltaAsync(request, conflicto.Duplicadas, conflicto.EsRazonSocial, cancellationToken))
                : respuesta;
        }
        catch (DatoEmpresaDuplicadoException ex)
        {
            if (typeof(TResponse) != typeof(Result)
                && (!typeof(TResponse).IsGenericType || typeof(TResponse).GetGenericTypeDefinition() != typeof(Result<>)))
                throw;

            if (request is CrearClienteCommand or CrearEmpresaCommand or CrearSubcontrataCommand)
                return (TResponse)(object)Result.Fallo<Guid>(await TraducirCarreraDeAltaAsync(request, ex, cancellationToken));

            // El handler ya salió de su transacción. Se consulta únicamente el Tenant propietario actual.
            var repositorio = proveedor.GetRequiredService<IEmpresaRepository>();
            var dadaDeBaja = false;
            foreach (var valor in ex.Valores)
            {
                var duplicada = ex.EsRazonSocial
                    ? await repositorio.ObtenerDuplicadaPorRazonSocialAsync(valor, cancellationToken: cancellationToken)
                    : await repositorio.ObtenerDuplicadaPorCifAsync(valor, cancellationToken: cancellationToken);
                if (duplicada is { EstaEliminado: true })
                    dadaDeBaja = true;
            }
            var error = DuplicadosEmpresa.ErrorIdentidadDuplicada(ex.EsRazonSocial, PrefijoCodigo(request), dadaDeBaja);
            if (typeof(TResponse) == typeof(Result))
                return (TResponse)(object)Result.Fallo(error);
            var metodo = typeof(Result).GetMethod(nameof(Result.Fallo), 1, [typeof(Error)])!
                .MakeGenericMethod(typeof(TResponse).GetGenericArguments()[0]);
            return (TResponse)metodo.Invoke(null, [error])!;
        }
    }

    private async Task<Error> TraducirCarreraDeAltaAsync(TRequest request, DatoEmpresaDuplicadoException choque,
        CancellationToken cancellationToken)
    {
        if (choque.Valores.Count == 0)
            return DuplicadosEmpresa.ErrorIdentidadDuplicada(choque.EsRazonSocial, PrefijoCodigo(request));

        // En un lote, la excepción puede enumerar varias candidatas del Tenant propietario actual.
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

        // La colisión pudo esperar a otra transacción después de memoizar el ámbito en el handler.
        if (duplicadas.Count != 0)
            proveedor.GetService<IInvalidadorAlcance>()?.Invalidar();
        return await ResolverAltaAsync(request, duplicadas, choque.EsRazonSocial, cancellationToken);
    }

    private async Task<Error> ResolverAltaAsync(TRequest request, IReadOnlyList<Empresa> duplicadas, bool esRazonSocial,
        CancellationToken cancellationToken)
    {
        var prefijoCodigo = PrefijoCodigo(request);
        if (duplicadas.Count == 0 || proveedor.GetService<IAlcanceDatosService>() is not { } alcance)
            return DuplicadosEmpresa.ErrorIdentidadDuplicada(esRazonSocial, prefijoCodigo);

        // Una coincidencia visible determina el detalle. Sin ella, solo se informa del dato duplicado.
        foreach (var duplicada in duplicadas)
        {
            if (await PuedeMostrarDetalleAsync(alcance, duplicada, cancellationToken))
                return DuplicadosEmpresa.ErrorIdentidadDuplicada(esRazonSocial, prefijoCodigo, duplicada.EstaEliminado);
        }
        return DuplicadosEmpresa.ErrorIdentidadDuplicada(esRazonSocial, prefijoCodigo);
    }

    private static Task<bool> PuedeMostrarDetalleAsync(IAlcanceDatosService alcance, Empresa duplicada, CancellationToken cancellationToken) =>
        // El detalle de baja invita a restaurar: se usa la misma comprobación por fila que para restaurarla.
        duplicada switch
        {
            { EstaEliminado: false } => alcance.EmpresaEnAlgunAlcanceDeCarteraAsync(duplicada.Id, cancellationToken),
            { NivelServicio: not null } => alcance.SubcontrataEliminadaParaGestionVisibleAsync(duplicada.Id, cancellationToken),
            { EsCritico: not null } => alcance.ClienteVisibleAsync(duplicada.Id, cancellationToken),
            _ => alcance.EmpresaParaGestionVisibleAsync(duplicada.Id, cancellationToken)
        };

    // El mismo código que devuelve la comprobación previa de cada comando.
    private static string PrefijoCodigo(TRequest request) => request switch
    {
        CrearClienteCommand or EditarClienteCommand => "Cliente",
        CrearSubcontrataCommand or EditarSubcontrataCommand => "Subcontrata",
        _ => "Empresa"
    };
}
