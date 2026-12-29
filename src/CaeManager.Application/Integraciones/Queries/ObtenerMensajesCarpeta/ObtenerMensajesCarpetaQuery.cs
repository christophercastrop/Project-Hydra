using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Integraciones;
using MediatR;

namespace CaeManager.Application.Integraciones.Queries.ObtenerMensajesCarpeta;

/// <summary>Historial de una carpeta del buzón real — ver <c>ObtenerEstructuraBuzonQuery</c> sobre por qué esto llama a Graph en vivo y por qué guarda la credencial renovada pese a ser una consulta.</summary>
[AreaDelEncargo("Integraciones")]
public record ObtenerMensajesCarpetaQuery(
    Guid ConexionIntegracionId, string CarpetaExternoId, int Pagina = 1, int Vistos = 0, string? UltimoMensajeVistoId = null)
    : IRequest<Result<IReadOnlyList<MensajeResumenGraphDto>>>
{
    public const string CarpetaCambiada = "Integraciones.Microsoft365.CarpetaCambiada";
}

public class ObtenerMensajesCarpetaQueryHandler(
    IConexionIntegracionRepository conexionRepositorio, AccesoGraphService accesoGraph, IMicrosoft365GraphClient graphClient,
    IAlcanceDatosService alcanceDatos)
    : IRequestHandler<ObtenerMensajesCarpetaQuery, Result<IReadOnlyList<MensajeResumenGraphDto>>>
{
    private const int TamanoPagina = 25;

    public async Task<Result<IReadOnlyList<MensajeResumenGraphDto>>> Handle(
        ObtenerMensajesCarpetaQuery request, CancellationToken cancellationToken)
    {
        var conexion = await conexionRepositorio.ObtenerPorIdAsync(request.ConexionIntegracionId, cancellationToken);
        if (conexion is null || !await alcanceDatos.ClienteOpcionalVisibleAsync(conexion.ClienteId, cancellationToken))
            return Result.Fallo<IReadOnlyList<MensajeResumenGraphDto>>(
                Error.Crear("ConexionIntegracion.NoEncontrada", "No encontramos esta conexión."));

        // Un buzón personal de OTRO gestor no se resuelve por cartera de
        // Cliente (tiene ClienteId null, igual que el genérico del tenant) —
        // mismo hallazgo y mismo fix que EnviarMensajeNuevoCommandHandler.
        if (!await alcanceDatos.ConexionIntegracionVisibleAsync(conexion.Id, cancellationToken))
            return Result.Fallo<IReadOnlyList<MensajeResumenGraphDto>>(
                Error.Crear("ConexionIntegracion.NoEncontrada", "No encontramos esta conexión."));

        if (conexion.Estado != EstadoConexionIntegracion.Habilitada)
            return Result.Fallo<IReadOnlyList<MensajeResumenGraphDto>>(
                Error.Crear("ConexionIntegracion.NoDisponible", "Este buzón no está disponible."));

        // Sin identidad verificada en la ventana, la dirección puede corresponder hoy a otro buzón: no se muestra.
        if (!conexion.OperativaVerificada(DateTime.UtcNow))
            return Result.Fallo<IReadOnlyList<MensajeResumenGraphDto>>(ErroresBuzonSinVerificar.Crear());

        var tokenResultado = await accesoGraph.ObtenerAccessTokenVigenteYGuardarAsync(conexion, cancellationToken);
        if (tokenResultado.EsFallido)
            return Result.Fallo<IReadOnlyList<MensajeResumenGraphDto>>(tokenResultado.Error);

        // Pedir el token puede tardar (y rotar el refresh token): se relee la conexión de la base justo antes de llamar a
        // Graph. Si otra operación la desconectó o la pasó a ConError entre medias, no se muestra el buzón. El token rotado
        // ya está guardado.
        if (!await conexionRepositorio.SigueOperativaVerificadaAsync(conexion.Id, DateTime.UtcNow, cancellationToken))
            return Result.Fallo<IReadOnlyList<MensajeResumenGraphDto>>(ErroresBuzonSinVerificar.Crear());

        // Graph aplica el desplazamiento sobre la carpeta actual. Hay que volver a encontrar el último correo
        // mostrado en su posición, también al reintentar. Una página corta cuenta solo las filas recibidas.
        var solape = request.Pagina > 1 ? 1 : 0;
        var resultado = await graphClient.ListarMensajesAsync(
            tokenResultado.Valor, BuzonGraph.De(conexion), request.CarpetaExternoId, TamanoPagina + solape,
            solape == 0 ? 0 : Math.Max(1, request.Vistos) - 1, cancellationToken);
        if (resultado.EsFallido || solape == 0)
            return resultado;

        if (request.Vistos < 1 || resultado.Valor.Count == 0 ||
            !string.Equals(resultado.Valor[0].MensajeExternoId, request.UltimoMensajeVistoId, StringComparison.Ordinal))
            return Result.Fallo<IReadOnlyList<MensajeResumenGraphDto>>(Error.Crear(
                ObtenerMensajesCarpetaQuery.CarpetaCambiada, "La carpeta ha cambiado. Al reintentar verás la primera página."));

        return Result.Exito<IReadOnlyList<MensajeResumenGraphDto>>([.. resultado.Valor.Skip(1)]);
    }
}
