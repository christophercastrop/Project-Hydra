using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Inbound.Validacion.Components;

/// <summary>
/// Vista rápida de un documento por validar. No lee del backend: pinta la fila que la lista «Documentos por validar» tiene cargada
/// (<see cref="FilasPorValidarEnPantalla"/>). Si la lista no la tiene (enlace directo, recarga, documento que salió de la cola o se
/// quedó fuera de la página o del filtro, otra pantalla), el documento no se encuentra. El original solo se abre en la pantalla de
/// validación, donde abrirlo deja traza en la Empresa contratista y anota la descarga que exige el veredicto.
/// </summary>
public partial class DocumentoPorValidarWorkspacePanel
{
    [Parameter, EditorRequired] public Guid EntidadId { get; set; }
    [Parameter] public string PestanaActiva { get; set; } = string.Empty;
    [Parameter] public EventCallback<string> PestanaActivaChanged { get; set; }

    [Inject] private FilasPorValidarEnPantalla Lista { get; set; } = default!;
    [Inject] private ColaEnCursoValidacion ColaEnCurso { get; set; } = default!;
    [Inject] private NavigationManager Navegacion { get; set; } = default!;

    protected override void OnInitialized() => Lista.Cambiaron += AlCambiarLaLista;

    private void AlCambiarLaLista() => _ = InvokeAsync(StateHasChanged);

    // La cola se fija al pulsar, no al abrir el panel: la lista puede haberse filtrado entre medias.
    private void Revisar()
    {
        ColaEnCurso.Fijar(Lista.Cola);
        Navegacion.NavigateTo($"/inbound/validacion/{EntidadId}");
    }

    public void Dispose() => Lista.Cambiaron -= AlCambiarLaLista;
}
