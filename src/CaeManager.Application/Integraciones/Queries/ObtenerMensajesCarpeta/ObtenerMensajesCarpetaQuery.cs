using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Integraciones;
using MediatR;

namespace CaeManager.Application.Integraciones.Queries.ObtenerMensajesCarpeta;

/// <summary>Historial de una carpeta del buzón real — ver <c>ObtenerEstructuraBuzonQuery</c> sobre por qué esto llama a Graph en vivo y por qué guarda la credencial renovada pese a ser una consulta.</summary>
[AreaDelEncargo("Integraciones")]
public record ObtenerMensajesCarpetaQuery(Guid ConexionIntegracionId, string CarpetaExternoId, int Pagina = 1)
    : IRequest<Result<IReadOnlyList<MensajeResumenGraphDto>>>;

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

        var skip = (Math.Max(1, request.Pagina) - 1) * TamanoPagina;
        return await graphClient.ListarMensajesAsync(
            tokenResultado.Valor, BuzonGraph.De(conexion), request.CarpetaExternoId, TamanoPagina, skip, cancellationToken);
    }
}
