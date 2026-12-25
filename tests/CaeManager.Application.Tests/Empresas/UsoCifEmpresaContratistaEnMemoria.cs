using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;

namespace CaeManager.Application.Tests.Empresas;

/// <summary>
/// <see cref="IUsoCifEmpresaContratista"/> sobre una lista de contratos en memoria, con el mismo criterio que traduce a SQL
/// la implementación de Inbound (<see cref="ContratoVinculadoSinFinalizar"/>). Sin contratos, ningún CIF está bloqueado.
/// Anota por qué Empresas se ha preguntado y si la operación corre bajo el bloqueo, para que los tests comprueben que el
/// guardado va dentro (<see cref="DentroDelBloqueo"/>) y que un fallo lo deshace (<see cref="Deshechas"/>).
/// </summary>
public sealed class UsoCifEmpresaContratistaEnMemoria(params ContratoAcceso[] contratos) : IUsoCifEmpresaContratista
{
    public List<Guid> Preguntados { get; } = [];

    /// <summary>Las Empresas por las que se ejecutó una operación bajo bloqueo.</summary>
    public List<Guid> Bloqueadas { get; } = [];

    /// <summary>
    /// Corre al tomar el bloqueo, antes de la operación: lo que cambia mientras el cambio de CIF espera (una Asignación de
    /// Cartera revocada, un contrato que se vincula).
    /// </summary>
    public Action? AlBloquear { get; set; }

    /// <summary>Si en este momento corre una operación bajo el bloqueo.</summary>
    public bool DentroDelBloqueo { get; private set; }

    /// <summary>Operaciones bajo bloqueo que devolvieron un fallo o lanzaron: la transacción real las deshace.</summary>
    public int Deshechas { get; private set; }

    /// <summary>Preguntas hechas fuera de una operación bajo bloqueo: con ellas no se puede decidir un cambio de CIF.</summary>
    public int PreguntasSinBloqueo { get; private set; }

    public Task<bool> CifBloqueadoPorContratoVinculadoAsync(Guid empresaId, CancellationToken cancellationToken = default)
    {
        Preguntados.Add(empresaId);
        if (!DentroDelBloqueo)
            PreguntasSinBloqueo++;
        // Como el filtro global de EF: un contrato dado de baja no se ve.
        return Task.FromResult(contratos.Where(c => !c.EstaEliminado).AsQueryable().Any(ContratoVinculadoSinFinalizar.ConEmpresaContratista(empresaId)));
    }

    public async Task<Result> EjecutarConContratosBloqueadosAsync(
        Guid empresaId, Func<bool, CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
    {
        Bloqueadas.Add(empresaId);
        AlBloquear?.Invoke();
        DentroDelBloqueo = true;
        try
        {
            var bloqueado = await CifBloqueadoPorContratoVinculadoAsync(empresaId, cancellationToken);
            // Como la implementación real: la subcontratista de un contrato con límites no llega a la operación.
            var resultado = !bloqueado && contratos.Where(c => !c.EstaEliminado).AsQueryable()
                    .Any(ContratoVinculadoSinFinalizar.ConSubcontratistaYLimite(empresaId))
                ? Result.Fallo(DuplicadosEmpresa.ErrorCifDeSubcontratistaConLimite())
                : await operacion(bloqueado, cancellationToken);
            if (resultado.EsFallido)
                Deshechas++;
            return resultado;
        }
        catch
        {
            Deshechas++;
            throw;
        }
        finally
        {
            DentroDelBloqueo = false;
        }
    }
}
