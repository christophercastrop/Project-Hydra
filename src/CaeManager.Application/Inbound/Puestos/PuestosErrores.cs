using CaeManager.Domain.Common;

namespace CaeManager.Application.Inbound.Puestos;

public static class PuestosErrores
{
    /// <summary>También cuando existe pero queda fuera de la cartera: no se revela si existe.</summary>
    public static readonly Error ClienteNoEncontrado = Error.Crear("Puestos.ClienteNoEncontrado", "No encontramos este Cliente.");

    /// <summary>También cuando es de un Cliente empresarial fuera de la cartera: no se revela si existe.</summary>
    public static readonly Error NoEncontrado = Error.Crear("Puestos.NoEncontrado", "No encontramos este puesto.");

    public static readonly Error NombreDuplicado = Error.Crear("Puestos.NombreDuplicado", "Este Cliente ya tiene un puesto con ese nombre.");

    public static readonly Error TipoDocumentoNoEncontrado =
        Error.Crear("Puestos.TipoDocumentoNoEncontrado", "No encontramos uno de los documentos elegidos.");

    /// <summary>Sin la versión leída, <c>ConcurrenciaOptimista</c> no comprueba nada y dos ediciones a la vez se pisarían sin verlo.</summary>
    public const string MensajeVersionObligatoria = "Falta la versión del puesto que leíste: vuelve a abrirlo.";

    public static Error Invalido(string mensaje) => Error.Crear("Puestos.Invalido", mensaje);
}
