using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Clientes.Commands.RestaurarCliente;

/// <summary>
/// Fase D ("Deshacer al eliminar"): <c>EntidadBase.Restaurar()</c> ya
/// existía en el dominio, probado en <c>ClienteTests</c>, pero ningún
/// Command lo invocaba — la promesa "Podrás recuperarlo desde Auditoría" de
/// los diálogos de confirmación de eliminar era, hasta esta fase, un texto
/// sin nada detrás.
///
/// F3b — reemplaza <c>IClientesQueryContext</c> por <c>IEmpresasQueryContext</c>:
/// una Empresa (ex-Cliente) ya eliminada no la encuentra
/// <c>IEmpresaRepository.ObtenerPorIdAsync</c> (el filtro global lo
/// excluye), así que hace falta <c>IgnoreQueryFilters()</c> — y como ese
/// filtro combina tenant + soft-delete en una sola condición (ver
/// <c>CaeManagerDbContext</c>), ignorarlo también deja de filtrar por
/// tenant. Por eso el <c>TenantId</c> se compara aquí a mano: sin esa
/// comprobación, el Id de una Empresa eliminada de **otro** tenant se
/// restauraría igual — el mismo tipo de fallo que la frontera de aislamiento
/// de CLAUDE.md pide revisar explícitamente en cualquier
/// <c>IgnoreQueryFilters()</c> nuevo.
/// </summary>
[AreaDelEncargo("Clientes")]
public record RestaurarClienteCommand(Guid Id) : ICommand;

public class RestaurarClienteCommandHandler(
    IEmpresasQueryContext empresasContext, ITenantActual tenantActual,
    IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork, ILimiteEmpresaPropia limiteEmpresaPropia,
    IInvalidadorAlcance? invalidadorAlcance = null)
    : IRequestHandler<RestaurarClienteCommand, Result>
{
    public async Task<Result> Handle(RestaurarClienteCommand request, CancellationToken cancellationToken)
    {
        var consulta = empresasContext.Empresas
            .IgnoreQueryFilters()
            .Where(e => e.Id == request.Id && e.TenantId == tenantActual.TenantId);
        var empresa = await consulta.AsNoTracking().FirstOrDefaultAsync(cancellationToken);

        if (empresa is null || !empresa.EstaEliminado)
            return Result.Fallo(Error.Crear("Cliente.NoEncontrado", "No encontramos este Cliente eliminado."));

        // Autoridad de cartera, no solo tenant (auditoría Módulo 5, hallazgo
        // crítico 8/9, mismo patrón que RestaurarCentro/RestaurarTrabajador).
        if (!await alcanceDatos.ClienteVisibleAsync(empresa.Id, cancellationToken))
            return Result.Fallo(Error.Crear("Cliente.NoEncontrado", "No encontramos este Cliente eliminado."));

        // D-P11: este comando no comprueba el papel de la Empresa, así que también puede devolver a activa una
        // Empresa propia; entonces pasa por el mismo límite que RestaurarEmpresaCommand, bajo el mismo candado.
        return await limiteEmpresaPropia.EjecutarConcesionAsync(async ct =>
        {
            // Un intento deshecho descarta lo rastreado. Cada intento lee bajo el candado la fila que va a guardar.
            var empresaActual = await consulta.FirstOrDefaultAsync(ct);
            if (empresaActual is null || !empresaActual.EstaEliminado)
                return Result.Fallo(Error.Crear("Cliente.NoEncontrado", "No encontramos este Cliente eliminado."));

            // La Asignación de Cartera se vuelve a decidir después de esperar el candado, sin el alcance memoizado de
            // antes de la espera (issue #2118).
            invalidadorAlcance?.Invalidar();
            if (!await alcanceDatos.ClienteVisibleAsync(empresaActual.Id, ct))
                return Result.Fallo(Error.Crear("Cliente.NoEncontrado", "No encontramos este Cliente eliminado."));

            if (empresaActual.EsPropia
                && await limiteEmpresaPropia.ComprobarAltaAsync(0, esIntento: true, ct) is { } limite)
                return Result.Fallo(limite);

            empresaActual.Restaurar();
            await unitOfWork.SaveChangesAsync(ct);
            return Result.Exito();
        }, cancellationToken);
    }
}
