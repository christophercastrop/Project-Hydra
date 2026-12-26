using CaeManager.Application.Centros.Commands.EstablecerDocumentacionRequeridaCentro;
using CaeManager.Application.Centros.Commands.EstablecerGestionCaeCentro;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Visitas.Antelacion;

/// <summary>
/// Tras una orden satisfactoria, reevalúa los expedientes pendientes de las Visitas afectadas. Para una
/// <see cref="ICambiaEstadoDeAcreditacion"/> se parte del Documento de la Acreditación, como en
/// <c>DocumentacionCambiadaEvent</c>. Un cambio de requisitos o la retirada de la gestión CAE puede eliminar
/// el último bloqueo de un Centro de Trabajo sin que cambie ningún Documento.
/// Va dentro de la serialización de acceso a datos y por fuera
/// del resto: corre cuando la orden ya guardó, y una orden fallida no reevalúa nada. Traga sus propios errores, también
/// la cancelación, como el manejador del evento: la orden ya está guardada y no debe devolver un error porque no se
/// pudiera sellar una Visita. El Documento se busca con el contexto de la propia orden, bajo la RLS del Tenant propietario.
///
/// MediatR construye todos los behaviors en cada envío, también para consultas y órdenes sin el marcador: las
/// dependencias se resuelven solo cuando hacen falta, como en <c>RestauracionCambiosDeComandoBehavior</c>, para no exigir
/// la persistencia de Visitas a quien no la usa. También el registro: las pruebas de integración que montan
/// <c>AddApplication</c> a mano no registran el logging, y exigirlo en el constructor rompía todo envío por MediatR.
/// </summary>
public class ReevaluarExpedientesTrasCambioDeAcreditacionBehavior<TRequest, TResponse>(IServiceProvider servicios)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        var respuesta = await next(cancellationToken);

        if (respuesta is not Result { EsExitoso: true })
            return respuesta;

        if (request is ICambiaEstadoDeAcreditacion cambio)
            await ReevaluarPorAcreditacionAsync(cambio, cancellationToken);
        else if (request is EstablecerDocumentacionRequeridaCentroCommand requisitos)
            await ReevaluarPorCentroAsync(requisitos.CentroId, cancellationToken);
        else if (request is EstablecerGestionCaeCentroCommand { Modalidad: ModalidadGestionCae.SinGestionCae } gestion)
            await ReevaluarPorCentroAsync(gestion.CentroId, cancellationToken);

        return respuesta;
    }

    private async Task ReevaluarPorCentroAsync(Guid centroId, CancellationToken cancellationToken)
    {
        try
        {
            var visitas = servicios.GetRequiredService<IVisitasQueryContext>();
            var ids = await EvaluadorExpedienteVisitaService.Pendientes(visitas)
                .Where(v => v.CentroId == centroId)
                .Select(v => v.Id)
                .ToListAsync(cancellationToken);

            if (ids.Count == 0) return;
            var evaluador = servicios.GetRequiredService<IEvaluadorExpedienteVisitaService>();
            await EvaluadorExpedienteVisitaService.ReevaluarPendientesAsync(evaluador, ids,
                servicios.GetService<ILogger<ReevaluarExpedientesTrasCambioDeAcreditacionBehavior<TRequest, TResponse>>>(), cancellationToken);
        }
        catch (Exception ex)
        {
            servicios.GetService<ILogger<ReevaluarExpedientesTrasCambioDeAcreditacionBehavior<TRequest, TResponse>>>()?.LogWarning(
                "No se pudieron evaluar los expedientes de Visita del Centro de Trabajo {CentroId}. {Diagnostico}",
                centroId, DiagnosticoExcepcion.Describir(ex));
        }
    }

    private async Task ReevaluarPorAcreditacionAsync(ICambiaEstadoDeAcreditacion cambio, CancellationToken cancellationToken)
    {
        try
        {
            var documentosContext = servicios.GetRequiredService<IDocumentosQueryContext>();
            var documentoId = await documentosContext.AcreditacionesDocumentoPlataforma
                .Where(a => a.Id == cambio.AcreditacionId)
                .Select(a => (Guid?)a.DocumentoId)
                .FirstOrDefaultAsync(cancellationToken);

            if (documentoId is { } id)
                await servicios.GetRequiredService<IEvaluadorExpedienteVisitaService>().EvaluarPorDocumentoAsync(id, cancellationToken);
        }
        catch (Exception ex)
        {
            servicios.GetService<ILogger<ReevaluarExpedientesTrasCambioDeAcreditacionBehavior<TRequest, TResponse>>>()?.LogWarning(
                "No se pudieron evaluar los expedientes de visita afectados por la acreditación {AcreditacionId}. {Diagnostico}",
                cambio.AcreditacionId, DiagnosticoExcepcion.Describir(ex));
        }
    }
}
