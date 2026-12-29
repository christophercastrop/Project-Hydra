using CaeManager.Application.Inbound.CredencialesAcceso.Queries.ObtenerCarnesTec;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;

namespace CaeManager.Web.Features.Inbound.TenantTec.Pages;

public partial class Credenciales
{
    private sealed record LecturaCarnes(IReadOnlyList<CarneTecDto> Carnes, IReadOnlyList<(string Centro, string ClienteEmpresarial)> Avisos);
    private IReadOnlyList<(string Centro, string ClienteEmpresarial)> _suspensiones = [];

    // Ambas lecturas comparten el control de cambio de Tenant propietario y de permisos del refresco.
    // Los contratos suspendidos no producen filas de carné. Nunca se emparejan por nombre.
    private async Task<IReadOnlyList<LecturaCarnes>> LeerCarnesAsync(bool firmar, CancellationToken ct)
    {
        var carnes = await Carnes.ListarAsync(firmar, ct);
        try
        {
            var contratos = Servicios.GetService<IContratosAccesoTenantTec>();
            var panorama = contratos is null ? null : await contratos.ObtenerAsync(ct);
            var avisos = panorama?.Clientes.SelectMany(grupo => grupo.Contratos
                .Where(c => c.Estado == EstadoContratoTec.Suspendido)
                .Select(c => (c.Centro, grupo.Cliente))).ToList() ?? [];
            return [new(carnes, avisos)];
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or UnauthorizedAccessException)
            && !RefrescoListado<LecturaCarnes>.EsDenegacion(ex))
        {
            Registro.LogWarning("No se han podido consultar los avisos de suspensión de contratos.");
            return [new(carnes, [])];
        }
    }

    /// <summary>Separa «nada coincide con los filtros» de «no hay registros».</summary>
    private bool HayFiltrosActivos => _busqueda.Trim().Length > 0 || _cliente.Length > 0;
}
