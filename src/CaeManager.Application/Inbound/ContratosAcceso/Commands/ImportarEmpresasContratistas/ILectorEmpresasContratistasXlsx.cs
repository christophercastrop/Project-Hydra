using CaeManager.Application.Common;

namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.ImportarEmpresasContratistas;

/// <summary>
/// Lee de un .xlsx las filas de una importación de Empresas contratistas (IN-34, parte 2). Solo lee: no decide qué se crea ni
/// qué se rechaza, que es cosa de <see cref="ImportarEmpresasContratistasCommand"/>. Toda fila con algún dato sale, con su número
/// de fila en la hoja, para que el informe la nombre; solo se saltan las filas sin ningún dato en las columnas de identificación, actividad y prevención.
/// </summary>
public interface ILectorEmpresasContratistasXlsx
{
    /// <param name="archivo">El .xlsx, en un flujo con búsqueda.</param>
    /// <exception cref="ArchivoRechazadoException">
    /// El fichero no es un .xlsx que se pueda abrir con seguridad, no tiene las columnas que se esperan o supera
    /// <see cref="ImportarEmpresasContratistasCommand.MaximoFilas"/>. El mensaje se puede enseñar: no cita el contenido.
    /// </exception>
    IReadOnlyList<FilaEmpresaContratistaAImportar> Leer(Stream archivo);
}
