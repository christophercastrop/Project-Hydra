using CaeManager.Domain.Common;

namespace CaeManager.Application.Integraciones;

/// <summary>
/// Buzón listo para <c>ConectarBuzonMicrosoft365Command</c>: la dirección que se conecta, el token con el que se
/// suscribe, el refresh token que se guarda (null en un compartido) y su identidad estable.
/// </summary>
public sealed record BuzonMicrosoft365Preparado(
    string BuzonEmail, string AccessToken, string? RefreshToken, string? DirectorioEntraId, string IdentidadBuzon);

/// <summary>
/// Orquestación del alta de un buzón de Microsoft 365 tras el canje del código OAuth (callback de
/// <c>ConectarMicrosoft365Endpoints</c>). Vive aquí, y no en el endpoint, para que sus garantías tengan test:
/// <list type="bullet">
/// <item>el buzón propio sale de <c>/me</c> y se abre con el token delegado, que se guarda;</item>
/// <item>el compartido se abre con el token de aplicación del directorio de quien inició sesión, que sale del claim
/// <c>tid</c> del token que Entra devolvió en el canje del código (<see cref="TokensGraphDto.DirectorioEntraId"/>) y
/// nunca de un campo, de <c>state</c> ni de la query del callback; el refresh token de esa persona no se guarda;</item>
/// <item>la identidad estable del buzón (que es la clave de la reclamación global) se lee con el mismo token
/// que lo abre, y en el compartido esa lectura es además la sonda de que está dentro del ámbito de RBAC for
/// Applications: si falla, no hay alta;</item>
/// <item>escribir la propia dirección en el campo del compartido conecta el buzón propio.</item>
/// </list>
/// </summary>
public class AltaBuzonMicrosoft365Service(IMicrosoft365GraphClient graphClient)
{
    /// <summary>Fallo de autenticación o de lectura en Microsoft: el alta se repite desde el principio.</summary>
    public const string ErrorAutenticacion = "AltaBuzon.Autenticacion";

    /// <summary>El directorio no da token de aplicación o el compartido está fuera de su ámbito de Exchange.</summary>
    public const string ErrorSinAccesoCompartido = "AltaBuzon.SinAccesoCompartido";

    /// <summary>Microsoft respondió 401/403 al leer el perfil con el token delegado: no concedió los permisos pedidos.</summary>
    public const string ErrorSinPermisos = "AltaBuzon.SinPermisos";

    /// <summary>La cuenta de Microsoft no tiene buzón de Exchange Online (404 <c>MailboxNotEnabledForRESTAPI</c>).</summary>
    public const string ErrorSinBuzonExchange = "AltaBuzon.SinBuzonExchange";

    public async Task<Result<BuzonMicrosoft365Preparado>> PrepararAsync(
        TokensGraphDto tokensDelegados, string? buzonCompartido, CancellationToken cancellationToken)
    {
        var propio = await graphClient.ObtenerBuzonEmailAsync(tokensDelegados.AccessToken, cancellationToken);
        if (propio.EsFallido)
            return Fallo(propio.Error.Codigo == CodigosErrorMicrosoft365.SinPermisosDelegados ? ErrorSinPermisos : ErrorAutenticacion);

        var esCompartido = buzonCompartido is not null &&
            !string.Equals(buzonCompartido, propio.Valor, StringComparison.OrdinalIgnoreCase);

        if (!esCompartido)
        {
            var identidadPropia = await graphClient.ObtenerIdentidadBuzonAsync(
                tokensDelegados.AccessToken, new BuzonGraph(propio.Valor, EsCompartido: false), cancellationToken);
            return identidadPropia.EsFallido
                ? Fallo(identidadPropia.Error.Codigo == CodigosErrorMicrosoft365.SinBuzonExchange ? ErrorSinBuzonExchange : ErrorAutenticacion)
                : Result.Exito(new BuzonMicrosoft365Preparado(
                    propio.Valor, tokensDelegados.AccessToken, tokensDelegados.RefreshToken, null, identidadPropia.Valor));
        }

        // El directorio es el «tid» del token que Entra devolvió en este mismo canje (TokensGraphDto.DirectorioEntraId),
        // nunca algo que llegue del navegador. Solo un GUID distinto de cero: es el que va en la ruta del endpoint de
        // tokens de aplicación y en DirectorioEntraId de la conexión.
        if (!Guid.TryParse(tokensDelegados.DirectorioEntraId, out var directorioGuid) || directorioGuid == Guid.Empty)
            return Fallo(ErrorAutenticacion);
        var directorio = directorioGuid.ToString("D");

        var tokenAplicacion = await graphClient.ObtenerTokenAplicacionAsync(directorio, cancellationToken);
        // Un tiempo agotado no dice nada de los permisos del directorio: no manda a revisarlos.
        if (tokenAplicacion.EsFallido)
            return Fallo(tokenAplicacion.Error.Codigo == CodigosErrorMicrosoft365.TiempoAgotado ? ErrorAutenticacion : ErrorSinAccesoCompartido);

        var identidad = await graphClient.ObtenerIdentidadBuzonAsync(
            tokenAplicacion.Valor.AccessToken, new BuzonGraph(buzonCompartido!, EsCompartido: true), cancellationToken);
        if (identidad.EsFallido)
            return Fallo(CodigosErrorMicrosoft365.EsSinAccesoBuzon(identidad.Error) ? ErrorSinAccesoCompartido : ErrorAutenticacion);

        return Result.Exito(new BuzonMicrosoft365Preparado(
            buzonCompartido!, tokenAplicacion.Valor.AccessToken, null, directorio, identidad.Valor));
    }

    private static Result<BuzonMicrosoft365Preparado> Fallo(string codigo) =>
        Result.Fallo<BuzonMicrosoft365Preparado>(Error.Crear(codigo, "No pudimos conectar el buzón de Microsoft 365."));
}
