namespace CaeManager.Domain.Centros;

/// <summary>Por qué cambia la Plataforma CAE de un acceso de gestión documental. No hay valor por defecto: se elige.</summary>
public enum MotivoCambioDeProveedor
{
    /// <summary>Estaba mal puesta: la plataforma en la que se trabajó siempre es la nueva.</summary>
    CorreccionDeLaPlataforma = 1,

    /// <summary>El Centro ha pasado a otra plataforma: en la nueva no consta nada de lo hecho en la anterior.</summary>
    CambioDePlataforma = 2
}
