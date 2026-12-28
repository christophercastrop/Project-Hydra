using System.Resources;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Common;

/// <summary>El mensaje sale en el idioma de quien lo pide; <see cref="Error"/> se compara por su código.</summary>
public static class ErroresGuardadoSimultaneo
{
    private static readonly ResourceManager Textos = new(
        "CaeManager.Application.Common.Recursos.ErroresGuardadoSimultaneo", typeof(ErroresGuardadoSimultaneo).Assembly);

    /// <summary>
    /// Otra operación de la misma organización retiene el candado del Tenant más que el tope de espera. No se sabe cuál es: suele
    /// ser una importación, y el texto la da solo como ejemplo.
    /// </summary>
    public static Error OtroGuardadoEnCurso => Error.Crear("Guardado.OtroEnCurso", Textos.GetString("OtroGuardadoEnCurso")!);
}
