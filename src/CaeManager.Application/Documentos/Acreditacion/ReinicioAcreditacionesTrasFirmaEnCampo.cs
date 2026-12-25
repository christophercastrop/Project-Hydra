using CaeManager.Domain.Documentos;

namespace CaeManager.Application.Documentos.Acreditacion;

/// <summary>
/// Lo que hay en cada Plataforma CAE es el archivo sin la firma en campo: sus acreditaciones vuelven a Pendiente de subir
/// (Chris, 2026-12-25). La que la plataforma no pide se queda como está: solo una renovación la reabre.
/// </summary>
public class ReinicioAcreditacionesTrasFirmaEnCampo(IAcreditacionDocumentoPlataformaRepository repositorio) : IReinicioTrasFirmaEnCampo
{
    public async Task PrepararAsync(Guid documentoId, CancellationToken cancellationToken)
    {
        // Releídas: se decide según el estado de cada una, y el contexto de un circuito puede tener la copia de hace un rato.
        // El guardado compara la versión de todas: si alguien cambia una entre esta lectura y el guardado, la firma recibe el
        // conflicto. La reiniciada renueva además la suya, y quien la tuviera leída de antes no puede anotarla.
        foreach (var acreditacion in await repositorio.ObtenerPorDocumentoIdActualizadasAsync(documentoId, cancellationToken))
        {
            if (acreditacion.Estado == EstadoAcreditacion.NoRequerida)
                repositorio.ExigirMismaVersionAlGuardar(acreditacion);
            else
                acreditacion.ReiniciarPorRenovacionDocumento();
        }
    }
}
