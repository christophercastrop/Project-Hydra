using CaeManager.Domain.Common;

namespace CaeManager.Application.Inbound.Requisitos;

/// <summary>Errores de las equivalencias entre documentos (IN-07).</summary>
public static class EquivalenciaDocumentalErrores
{
    /// <summary>También cuando existe pero su plantilla queda fuera de la cartera: no se revela si existe.</summary>
    public static readonly Error NoEncontrada =
        Error.Crear("EquivalenciaDocumental.NoEncontrada", "No encontramos esta equivalencia entre documentos.");

    /// <summary>También cuando el requisito existe pero su plantilla queda fuera de la cartera.</summary>
    public static readonly Error RequisitoNoEncontrado =
        Error.Crear("EquivalenciaDocumental.RequisitoNoEncontrado", "No encontramos este requisito de plantilla.");

    public static readonly Error TipoDocumentoNoEncontrado =
        Error.Crear("EquivalenciaDocumental.TipoDocumentoNoEncontrado", "No encontramos este tipo de documento.");

    public static readonly Error YaExiste =
        Error.Crear("EquivalenciaDocumental.YaExiste", "Este tipo de documento ya cubre este requisito.");

    public static readonly Error PlantillaRetirada =
        Error.Crear("EquivalenciaDocumental.PlantillaRetirada", "La plantilla de este requisito está retirada: no recibe equivalencias.");

    /// <summary>
    /// Retirar trae la versión que se leyó: sin ella, <c>ConcurrenciaOptimista</c> no comprueba nada y dos Gestores CAE se
    /// pisarían sin verlo.
    /// </summary>
    public const string MensajeVersionObligatoria = "Falta la versión de la equivalencia que leíste: vuelve a abrirla.";

    public static Error Invalida(string mensaje) => Error.Crear("EquivalenciaDocumental.Invalida", mensaje);
}
