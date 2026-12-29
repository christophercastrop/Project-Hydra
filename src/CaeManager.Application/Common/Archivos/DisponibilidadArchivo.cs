namespace CaeManager.Application.Common.Archivos;

/// <summary>Respuesta de <see cref="IFileStorageService.ConsultarDisponibilidadAsync"/>.</summary>
public enum DisponibilidadArchivo
{
    /// <summary>El almacén no ha podido responder: no está montado, no deja leer, tarda demasiado o la clave no es del Tenant activo.</summary>
    SinComprobar = 0,

    /// <summary>El archivo está.</summary>
    Disponible = 1,

    /// <summary>El almacén responde y el archivo no está.</summary>
    Ausente = 2
}
