using CaeManager.Domain.Common;

namespace CaeManager.Application.Asignaciones;

/// <summary>
/// El candado del Tenant bajo el que se crean, reabren y cierran las Asignaciones de un Centro. Es el mismo que el de la regla A-1
/// (<c>ISerializacionAltasAcreditacionEmpresa</c>, que hereda de este puerto y documenta quién lo toma y qué hay que releer dentro):
/// quien solo trata con Centros y Asignaciones lo pide por aquí, sin depender de la acreditación en plataformas.
/// </summary>
public interface ISerializacionAsignaciones
{
    Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default);
}
