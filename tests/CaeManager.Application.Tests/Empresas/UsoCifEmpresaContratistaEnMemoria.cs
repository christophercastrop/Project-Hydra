using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.ContratosAcceso;

namespace CaeManager.Application.Tests.Empresas;

/// <summary>
/// <see cref="IUsoCifEmpresaContratista"/> sobre una lista de contratos en memoria, con el mismo criterio que traduce a SQL
/// la implementación de Inbound (<see cref="ContratoVinculadoSinFinalizar"/>). Sin contratos, ningún CIF está bloqueado.
/// Anota por qué Empresas se ha preguntado.
/// </summary>
public sealed class UsoCifEmpresaContratistaEnMemoria(params ContratoAcceso[] contratos) : IUsoCifEmpresaContratista
{
    public List<Guid> Preguntados { get; } = [];

    public Task<bool> CifBloqueadoPorContratoVinculadoAsync(Guid empresaId, CancellationToken cancellationToken = default)
    {
        Preguntados.Add(empresaId);
        return Task.FromResult(contratos.AsQueryable().Any(ContratoVinculadoSinFinalizar.ConEmpresaContratista(empresaId)));
    }
}
