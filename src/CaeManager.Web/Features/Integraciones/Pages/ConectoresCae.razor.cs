using CaeManager.Application.Common;
using CaeManager.Application.Integraciones.Commands.CambiarActivoProveedorPlataforma;
using CaeManager.Application.Integraciones.Queries.ObtenerProveedoresPlataformaCae;
using MediatR;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Integraciones.Pages;

public partial class ConectoresCae : CaeManager.Web.Components.PaginaInteractiva
{
    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ILogger<ConectoresCae> Logger { get; set; } = default!;

    private bool _cargando = true;
    private string? _error;

    /// <summary>La última lectura del catálogo falló: no se enseña ni el vacío ni lo leído antes, que ya puede no ser cierto.</summary>
    private bool _cargaFallida;

    /// <summary>El catálogo se está releyendo tras un cambio que sí se guardó: si la lectura falla, se dice.</summary>
    private bool _cambioGuardado;
    private IReadOnlyList<ProveedorPlataformaCaeListaDto> _proveedores = [];
    private Guid? _procesandoId;

    protected override async Task OnInitializedAsync() => await CargarAsync();

    private async Task CargarAsync()
    {
        _cargando = true;
        _error = null;
        try
        {
            // SoloActivos: false — a diferencia del selector de canal
            // (CentroWorkspacePanel.razor), esta pantalla existe justo para
            // gestionar los inactivos también.
            _proveedores = await Mediator.Send(new ObtenerProveedoresPlataformaCaeQuery(SoloActivos: false));
            _cargaFallida = false;
            _cambioGuardado = false;
        }
        catch (Exception ex)
        {
            Logger.LogError("Error al cargar el catálogo de conectores CAE. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            _proveedores = [];
            _cargaFallida = true;
        }
        finally
        {
            _cargando = false;
        }
    }

    private async Task CambiarActivoAsync(Guid proveedorId, bool activo)
    {
        // De uno en uno, relectura incluida: el aviso de que el cambio se guardó es del que se está procesando.
        if (_procesandoId is not null) return;
        _procesandoId = proveedorId;
        _error = null;
        try
        {
            var resultado = await Mediator.Send(new CambiarActivoProveedorPlataformaCommand(proveedorId, activo));
            if (resultado.EsFallido)
            {
                _error = resultado.Error.Mensaje;
                return;
            }

            _cambioGuardado = true;
            await CargarAsync();
        }
        finally
        {
            _procesandoId = null;
        }
    }
}
