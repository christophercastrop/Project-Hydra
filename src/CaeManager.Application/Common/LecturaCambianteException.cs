namespace CaeManager.Application.Common;

/// <summary>
/// Una lectura que no se entrega porque los datos cambiaron mientras se hacía, también al repetirla. Quien la pide la trata como
/// un desenlace esperado que se puede reintentar. <see cref="LoggingBehavior{TRequest, TResponse}"/> la registra como aviso y no
/// la cuenta como fallo en la ventana de salud, así que solo hereda de aquí una lectura que comprueba ella misma ese cambio:
/// nunca un fallo de la base, de autorización o de red.
/// </summary>
/// <param name="codigo">Código constante para el registro, sin datos de quien lee ni de lo leído.</param>
public abstract class LecturaCambianteException(string codigo, string mensaje) : Exception(mensaje)
{
    public string Codigo { get; } = codigo;
}
