using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Inbound.Validacion.Components;

/// <summary>
/// Vista rápida de un documento por validar. No lee del backend: pinta la fila que la lista «Documentos por validar» tiene cargada
/// (<see cref="FilasPorValidarEnPantalla"/>). Hasta que la lista publica (enlace directo, recarga) se está cargando; si publicó y no
/// lo tiene (salió de la cola o se quedó fuera de la página o del filtro), lo dice; en otra pantalla no hay lista que esperar. El panel
/// no se cierra solo. El original solo se abre en la pantalla de validación, donde abrirlo deja traza en la Empresa contratista y anota
/// la descarga que exige el veredicto.
/// </summary>
public partial class DocumentoPorValidarWorkspacePanel
{
    [Parameter, EditorRequired] public Guid EntidadId { get; set; }
    [Parameter] public string PestanaActiva { get; set; } = string.Empty;
    [Parameter] public EventCallback<string> PestanaActivaChanged { get; set; }

    [Inject] private FilasPorValidarEnPantalla Lista { get; set; } = default!;
    [Inject] private ColaEnCursoValidacion ColaEnCurso { get; set; } = default!;
    [Inject] private NavigationManager Navegacion { get; set; } = default!;

    // La lista y el panel se montan por separado y sin orden fijo: que se vaya a publicar se sabe por la ruta, no por quién llegó antes.
    private bool EnLaLista => Navegacion.ToBaseRelativePath(Navegacion.Uri).Split('?', '#')[0].TrimEnd('/')
        .Equals("inbound/validacion", StringComparison.OrdinalIgnoreCase);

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
