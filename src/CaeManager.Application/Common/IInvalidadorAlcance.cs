namespace CaeManager.Application.Common;

/// <summary>
/// Descarta lo que <see cref="IAlcanceDatosService"/> haya memoizado en esta instancia Scoped
/// (en Blazor Server, la vida del circuito). El alcance se memoiza a propósito —varios filtros
/// de una misma Query lo piden en cascada—, pero una escritura puede cambiarlo (un Centro, una
/// Asignación Trabajador→Centro, una Relación Empresarial nuevos, una cartera reasignada), y sin
/// invalidar, un circuito largo sigue viendo el alcance anterior a esa escritura.
///
/// La invoca <see cref="InvalidacionAlcanceBehavior{TRequest,TResponse}"/> antes y después de cada Command, así
/// que no hace falta una lista de los Commands que cambian el alcance: invalidar de más solo cuesta
/// recalcular; invalidar de menos deja una visión obsoleta, que es el fallo que corrige. La invoca también
/// <c>BloqueoRespuestaSugerida.ComprobarEnvioPorBuzonAsync</c> al abrir su instantánea de lectura, para que los
/// conjuntos de cartera se calculen dentro de ella y no vengan memoizados de un momento anterior;
/// <see cref="Comunicaciones.LecturaConVisibilidad"/>, al entrar y al salir de cada intento de su lectura; y, por la misma
/// razón, los escritores de la regla A-1 que vuelven a comprobar la Asignación de Cartera bajo el candado de
/// <c>ISerializacionAltasAcreditacionEmpresa</c> (RestaurarDocumento, RestaurarCentro,
/// EliminarDocumentacionRequeridaCentro, EstablecerDocumentacionRequeridaCentro, EstablecerGestionCaeCentro,
/// CrearCanalGestion, CrearDocumento, RenovarDocumento, EditarTipoDocumento, CrearAsignacion, CrearAsignaciones,
/// ReactivarAsignacion, GenerarDocumentoIndividual y CrearVisita con AsignarYCrearGestiones, que lo hace en
/// AltaDeVisitaConAsignaciones; EjecutarImportacion sigue pendiente, issue #2118), para no
/// decidir con el alcance de antes de esperarlo. Y <c>CrearTipoDocumento</c>, que vuelve a comprobar el rol antes de guardar. Y <see cref="MemoriasDeAutorizacion"/>,
/// con las que los envíos de Comunicaciones vuelven a autorizar justo antes de llamar al proveedor, y el paquete
/// documental de una Visita antes de armarlo y de adjuntarlo. Solo la
/// memoización de esta instancia: no toca el ámbito de Tenant, la cartera ni la autorización.
/// </summary>
public interface IInvalidadorAlcance
{
    void Invalidar();
}

/// <summary>Valor por defecto cuando no hay servicio de alcance memoizado que invalidar (fixtures mínimos).</summary>
public sealed class InvalidadorAlcanceInerte : IInvalidadorAlcance
{
    public void Invalidar() { }
}
