using CaeManager.Domain.Common;
using CaeManager.Domain.Integraciones;

namespace CaeManager.Application.Integraciones;

/// <summary>
/// Devuelve el access token vigente de una ConexionIntegracion — cacheado en
/// <see cref="CredencialIntegracion"/> mientras no esté a punto de expirar
/// (auditoría módulo 6); solo si hace falta, refresca contra Graph a partir
/// del refresh token guardado y actualiza (sin guardar) tanto el refresh
/// token como la caché del access token — Graph puede rotar el primero en
/// cada canje. <see cref="ObtenerAccessTokenVigenteAsync(ConexionIntegracion, CancellationToken)"/> no guarda: el Command o
/// el servicio de fondo que lo invoca decide cuándo confirmar, para que el refresh y el resto de su trabajo se guarden como
/// una única transacción. Quien envía un mensaje y las consultas usan <see cref="ObtenerAccessTokenVigenteYGuardarAsync"/>.
///
/// Cachear no es solo una optimización: cuantas menos veces se rota el
/// refresh token, más pequeña es la ventana en la que dos operaciones
/// concurrentes sobre la misma conexión pueden competir por el mismo
/// refresco (ver <see cref="CredencialIntegracion.Version"/>).
///
/// Un buzón compartido (<see cref="ConexionIntegracion.EsBuzonCompartido"/>) no tiene credencial: se abre
/// con el token de aplicación de su directorio. Por eso las entradas públicas reciben la conexión: es la
/// que decide entre credencial delegada y token de aplicación, y un compartido nunca cae en el token de una
/// persona.
/// </summary>
public class AccesoGraphService(ICredencialIntegracionRepository credencialRepositorio, IMicrosoft365GraphClient graphClient)
{
    public Task<Result<string>> ObtenerAccessTokenVigenteAsync(ConexionIntegracion conexion, CancellationToken cancellationToken) =>
        ObtenerAsync(conexion, guardarRenovacion: false, cancellationToken);

    /// <summary>
    /// Para las consultas (<c>*Query</c>) y para los Commands que envían un mensaje: si renueva la credencial, la guarda antes de
    /// devolver el token. Lo que pase después —que Graph falle o rechace el envío, que la persona cambie de carpeta y se
    /// cancele— ya no puede perder la renovación ni dejarla sin guardar en el circuito, donde bloquearía sus notas y sus envíos
    /// (<c>IConversacionRepository.HayCambiosPendientes</c>). En un envío, además, el choque con otra renovación simultánea salta
    /// aquí, con el mensaje aún sin salir, y no al registrarlo. No sirve para una credencial recién añadida y sin guardar, ni
    /// dentro de una transacción: guarda en un contexto aparte.
    /// </summary>
    public Task<Result<string>> ObtenerAccessTokenVigenteYGuardarAsync(ConexionIntegracion conexion, CancellationToken cancellationToken) =>
        ObtenerAsync(conexion, guardarRenovacion: true, cancellationToken);

    private async Task<Result<string>> ObtenerAsync(
        ConexionIntegracion conexion, bool guardarRenovacion, CancellationToken cancellationToken)
    {
        if (!conexion.EsBuzonCompartido)
            return await ObtenerDelegadoAsync(conexion.Id, guardarRenovacion, cancellationToken);

        if (conexion.DirectorioEntraId is not { } directorio)
            return Result.Fallo<string>(Error.Crear(
                "ConexionIntegracion.SinDirectorio", "Este buzón compartido no tiene directorio de Microsoft."));

        var token = await graphClient.ObtenerTokenAplicacionAsync(directorio, cancellationToken);
        return token.EsFallido ? Result.Fallo<string>(token.Error) : Result.Exito(token.Valor.AccessToken);
    }

    /// <summary>
    /// Token delegado de la credencial de una conexión que no es compartida. Privado a propósito: nadie puede
    /// pedir un token sin pasar la conexión, y un llamador que volviese al Id dejaría de compilar en vez de
    /// abrir un compartido con una credencial delegada o dejarlo sin ingesta en silencio.
    /// </summary>
    private async Task<Result<string>> ObtenerDelegadoAsync(
        Guid conexionIntegracionId, bool guardarRenovacion, CancellationToken cancellationToken)
    {
        var credencial = await credencialRepositorio.ObtenerPorConexionAsync(conexionIntegracionId, cancellationToken);
        if (credencial is null)
            return Result.Fallo<string>(Error.Crear(
                "ConexionIntegracion.SinCredencial", "Esta conexión no tiene credenciales configuradas."));

        if (credencial.TieneAccessTokenVigente(DateTime.UtcNow))
            return Result.Exito(credencial.AccessToken!);

        var resultado = await graphClient.RefrescarTokensAsync(credencial.RefreshToken, cancellationToken);
        if (resultado.EsFallido)
            return Result.Fallo<string>(resultado.Error);

        credencial.ActualizarRefreshToken(resultado.Valor.RefreshToken);
        credencial.ActualizarAccessTokenCacheado(resultado.Valor.AccessToken, resultado.Valor.AccessTokenExpiraUtc);
        if (guardarRenovacion)
            await credencialRepositorio.GuardarRenovacionAsync(credencial);

        return Result.Exito(resultado.Valor.AccessToken);
    }
}
