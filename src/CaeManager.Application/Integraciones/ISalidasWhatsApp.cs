namespace CaeManager.Application.Integraciones;

/// <summary>
/// El consumidor del webhook anota cada efecto en la misma unidad de trabajo que el entrante.
/// Solo quien obtiene la reserva duradera puede llamar a Meta, también al recuperar una confirmación perdida.
/// </summary>
public interface ISalidasWhatsApp
{
    void RegistrarAviso(Guid mensajeId, Guid conversacionId);
    IIntentoSalidaIngesta RegistrarTriaje(Guid mensajeId, Guid conversacionId);
}

/// <summary>La reserva excluye otros intentos. Solo un resultado conocido permite cerrar el despacho.</summary>
public interface IIntentoSalidaIngesta
{
    Task<bool> ReservarAsync();
    Task FinalizarAsync();
}
