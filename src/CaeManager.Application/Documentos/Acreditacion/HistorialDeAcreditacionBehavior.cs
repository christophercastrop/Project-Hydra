using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Commands.ConfirmarSubidaDesdeExtension;
using CaeManager.Application.Documentos.Commands.MarcarAcreditacionSubida;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Application.Documentos.Acreditacion;

/// <summary>
/// Ninguna <see cref="ICambiaEstadoDeAcreditacion"/> confirma un cambio sobre un Documento que ya no es el vigente.
/// La orden se ejecuta en una transacción y, cuando ya ha guardado, se vuelve a mirar el Documento con su fila
/// bloqueada hasta el final: una sustitución confirmada entre la guarda del handler y el guardado deshace el cambio, y
/// una posterior espera a que este termine. Primero el guardado y después el bloqueo, en ese orden, para no
/// interbloquearse con la corrección del Documento (ver <c>MarcarAcreditacionNoRequeridaCommandHandler</c>).
///
/// Se registra después de los controles que pueden negar la orden: quedan fuera de la transacción, y lo que escriban al
/// negarla no se deshace con ella. Si no puede mirar el Documento, no confirma.
/// El registro de un envío de la versión sustituida solo añade una nota y exige leer el historial bajo candado.
/// </summary>
public class HistorialDeAcreditacionBehavior<TRequest, TResponse>(IServiceProvider servicios)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        if (request is not ICambiaEstadoDeAcreditacion && request is not RegistrarEnvioDeVersionSustituidaCommand)
            return await next(cancellationToken);

        TResponse respuesta = default!;
        var final = await servicios.GetRequiredService<ITransaccionDeComando>().EjecutarConRecuperacionAsync(async ct =>
        {
            if (request is RegistrarEnvioDeVersionSustituidaCommand envio)
            {
                // La nota no renueva la versión de la acreditación. Dos peticiones podrían leer a la vez
                // el historial vacío e insertar dos notas con Id distintos sin provocar conflicto de versión.
                if (servicios.GetRequiredService<ITenantActual>().TenantId is not { } tenantId)
                    return Result.Fallo(AcreditacionSubible.NoEncontrada);
                await servicios.GetRequiredService<IAcreditacionDocumentoPlataformaRepository>()
                    .BloquearEnvioDeVersionSustituidaAsync(tenantId, envio.EnvioRechazado.AcreditacionId, ct);
            }

            respuesta = await next(ct);
            var resultado = (Result)(object)respuesta!;
            if (resultado.EsFallido || request is not ICambiaEstadoDeAcreditacion cambio)
                return resultado;

            return await ErrorSiYaNoEsElVigenteAsync(cambio.AcreditacionId, ct) is { } fuera ? Result.Fallo(fuera) : resultado;
        }, cancellationToken);

        return ReferenceEquals(final, respuesta) || final.EsExitoso
            ? respuesta
            : AutorizacionEscrituraBehavior<TRequest, TResponse>.CrearRespuestaFallo<TResponse>(final.Error);
    }

    private async Task<Error?> ErrorSiYaNoEsElVigenteAsync(Guid acreditacionId, CancellationToken cancellationToken)
    {
        // La orden ya la autorizó y la cargó: aquí solo se pregunta de qué Documento es.
        var acreditacion = await servicios.GetRequiredService<IAcreditacionDocumentoPlataformaRepository>()
            .ObtenerPorIdAsync(acreditacionId, cancellationToken);
        if (acreditacion is null)
            return AcreditacionSubible.NoEncontrada;

        var documento = await servicios.GetRequiredService<IDocumentoRepository>()
            .BloquearYObtenerIncluidoEliminadoSinRastrearAsync(acreditacion.DocumentoId, acreditacion.TenantId, cancellationToken);

        return documento is null || documento.EstaEliminado ? AcreditacionSubible.NoEncontrada
            : !DocumentoOperativo.Es(documento) ? DocumentoEnHistorial.NuevoError()
            : null;
    }
}
