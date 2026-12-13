using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.EnviarMensajeNuevo;
using CaeManager.Application.Integraciones;
using MediatR;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso.Components;

// Una sola confirmación. El reintento conserva el mensaje y nunca vuelve a ejecutar la baja.
public sealed class MensajeSalidaContrato(
    Guid tenantId, Guid contratoId, bool retirada, EnviarMensajeNuevoCommand comando)
{
    public bool Retirada => retirada;
    public string Correo => comando.Destinatarios.Single();
    public bool EnCurso { get; private set; }
    public bool Enviado { get; private set; }
    public bool Incierto { get; private set; }

    public bool CorrespondeA(Guid? actual, Guid contrato) => tenantId == actual && contrato == contratoId;

    internal async Task EnviarAsync(IMediator mediador, ITenantActual tenant)
    {
        if (EnCurso || Enviado || Incierto || tenant.TenantId != tenantId) return;
        EnCurso = true;
        try
        {
            var resultado = await mediador.Send(comando);
            Enviado = resultado.EsExitoso;
            // Graph puede haber aceptado el mensaje antes de fallar la asociación del hilo o el guardado.
            // Solo se permite repetir un rechazo anterior al envío.
            Incierto = !Enviado && resultado.Error.Codigo is not (
                "ConexionIntegracion.NoEncontrada" or "ConexionIntegracion.NoDisponible" or
                "ConexionIntegracion.SinDirectorio" or "ConexionIntegracion.SinCredencial" or
                "Empresa.NoEncontrada" or "Email.EnvioCerrado" or "Respuesta.SugerenciaSinRevisar" or
                ErroresBuzonSinVerificar.Codigo or CodigosErrorMicrosoft365.SinPermisoEscritura);
        }
        catch (Exception)
        {
            Incierto = true;
        }
        finally
        {
            EnCurso = false;
        }
    }
}
