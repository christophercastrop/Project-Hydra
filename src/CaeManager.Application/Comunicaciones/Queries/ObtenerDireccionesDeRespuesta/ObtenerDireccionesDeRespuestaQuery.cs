using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using MediatR;

namespace CaeManager.Application.Comunicaciones.Queries.ObtenerDireccionesDeRespuesta;

/// <summary>
/// Entre qué direcciones puede elegir quien responde a una conversación de correo, cuando el envío ha avisado de que el correo pide la
/// respuesta en otra (<see cref="DireccionesDeRespuesta.PideOtraDireccion"/>). Se lee del buzón: la conversación solo guarda quién escribió.
/// </summary>
[AreaDelEncargo("Comunicaciones")]
public record ObtenerDireccionesDeRespuestaQuery(Guid ConversacionId) : IRequest<Result<DireccionesDeRespuestaDto>>;

/// <param name="Version">La de la conversación leída: con otra en pantalla, estas direcciones pueden ser de otro mensaje.</param>
/// <param name="Otras">Las que pide el correo, sin la de quien escribió.</param>
public record DireccionesDeRespuestaDto(Guid Version, string Remitente, IReadOnlyList<string> Otras);

/// <summary>
/// Pasa por la misma puerta que el envío (<see cref="PuertaEnvioConversacion.AbrirAsync"/>): solo las ve quien podría responder. El envío no
/// se fía de esta lectura y comprueba otra vez la dirección elegida.
/// </summary>
public class ObtenerDireccionesDeRespuestaQueryHandler(
    IConversacionRepository conversaciones, IConexionIntegracionRepository conexiones, IAlcanceDatosService alcanceDatos,
    AccesoGraphService accesoGraph, IMicrosoft365GraphClient graphClient)
    : IRequestHandler<ObtenerDireccionesDeRespuestaQuery, Result<DireccionesDeRespuestaDto>>
{
    public async Task<Result<DireccionesDeRespuestaDto>> Handle(
        ObtenerDireccionesDeRespuestaQuery request, CancellationToken cancellationToken)
    {
        var puerta = await PuertaEnvioConversacion.AbrirAsync(
            conversaciones, conexiones, alcanceDatos, request.ConversacionId, ViaEnvioConversacion.Correo, cancellationToken);
        if (puerta.EsFallido)
            return Result.Fallo<DireccionesDeRespuestaDto>(puerta.Error);
        var conversacion = puerta.Valor;

        var origen = UltimoMensajeEntrante.Elegir(conversacion.Mensajes.AsQueryable().AQuienResponderia());
        if (origen is null || conversacion.ConexionIntegracionId is not { } conexionId)
            return Result.Fallo<DireccionesDeRespuestaDto>(PuertaEnvioConversacion.BuzonNoDisponible);

        var conexion = await conexiones.ObtenerActualPorIdAsync(conexionId, cancellationToken);
        if (conexion is null || conexion.Estado != EstadoConexionIntegracion.Habilitada)
            return Result.Fallo<DireccionesDeRespuestaDto>(PuertaEnvioConversacion.BuzonNoDisponible);
        if (!conexion.OperativaVerificada(DateTime.UtcNow))
            return Result.Fallo<DireccionesDeRespuestaDto>(ErroresBuzonSinVerificar.Crear());

        var token = await accesoGraph.ObtenerAccessTokenVigenteYGuardarAsync(conexion, cancellationToken);
        if (token.EsFallido)
            return Result.Fallo<DireccionesDeRespuestaDto>(token.Error);

        // Pedir el token puede tardar: el buzón se relee justo antes de llamar a Graph, como en las demás consultas al buzón.
        if (!await conexiones.SigueOperativaVerificadaAsync(conexion.Id, DateTime.UtcNow, cancellationToken))
            return Result.Fallo<DireccionesDeRespuestaDto>(ErroresBuzonSinVerificar.Crear());

        var mensaje = await graphClient.ObtenerMensajeAsync(
            token.Valor, BuzonGraph.De(conexion), origen.MensajeExternoId!, cancellationToken);
        if (mensaje.EsFallido)
            return Result.Fallo<DireccionesDeRespuestaDto>(mensaje.Error);

        var direcciones = new DireccionesDeRespuesta(origen.Remitente, mensaje.Valor.ResponderA ?? []);
        return Result.Exito(new DireccionesDeRespuestaDto(conversacion.Version, direcciones.Remitente, direcciones.Otras));
    }
}
