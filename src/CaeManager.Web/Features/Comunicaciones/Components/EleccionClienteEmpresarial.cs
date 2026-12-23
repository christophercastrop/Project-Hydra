namespace CaeManager.Web.Features.Comunicaciones.Components;

/// <summary>
/// El Cliente empresarial elegido para una conversación sin asignar, qué conversación era y la <c>Version</c> del detalle que se
/// veía al elegirlo.
///
/// Viajan juntos en el valor de cada opción del selector, y no solo el Cliente empresarial, porque el navegador puede ir por detrás
/// del servidor: un cambio o un clic hechos sobre lo anterior llegan cuando la página ya tiene otro detalle, y leer la versión al
/// atenderlos daría por visto lo que no se vio.
/// </summary>
public readonly record struct EleccionClienteEmpresarial(Guid Conversacion, Guid VersionVista, Guid Cliente)
{
    public string Valor => $"{Conversacion}:{VersionVista}:{Cliente}";

    /// <summary>Nulo si no hay elección: la opción vacía o un valor que no es de este selector.</summary>
    public static EleccionClienteEmpresarial? Leer(string? valor) =>
        valor?.Split(':') is [var conversacion, var version, var cliente]
        && Guid.TryParse(conversacion, out var deLaConversacion) && Guid.TryParse(version, out var versionVista) && Guid.TryParse(cliente, out var elegido)
            ? new EleccionClienteEmpresarial(deLaConversacion, versionVista, elegido)
            : null;
}