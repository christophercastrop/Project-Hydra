using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using MediatR;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

public enum EstadoEntregaTec
{
    NoDisponible,
    SinEntrega,
    LecturaVigente,
}

/// <summary>Información para la pantalla. Nunca decide si se puede asignar o subir.</summary>
internal sealed class EntregaDocumentalTec
{
    private readonly Dictionary<Guid, EstadoEntregaTec> _porContrato = [];
    private readonly EstadoEntregaTec _porDefecto = EstadoEntregaTec.NoDisponible;

    private readonly Dictionary<Guid, DateOnly> _inicios = [];

    private EntregaDocumentalTec(QuienLeeDto? panorama)
    {
        if (panorama is null)
            return;

        foreach (var contrato in panorama.TenantsTce.SelectMany(destinatario => destinatario.Contratos))
            _inicios[contrato.ContratoAccesoId] = contrato.FechaInicio;

        // La consulta solo devuelve el consentimiento sin revocar.
        if (panorama.Consentimiento is null)
        {
            _porDefecto = EstadoEntregaTec.SinEntrega;
            return;
        }

        foreach (var destinatario in panorama.TenantsTce)
        {
            foreach (var contrato in destinatario.Contratos)
            {
                _porContrato[contrato.ContratoAccesoId] = destinatario.Estado == EstadoLecturaTenantTce.Lee && contrato.EnVigor
                    ? EstadoEntregaTec.LecturaVigente
                    : EstadoEntregaTec.SinEntrega;
            }
        }
    }

    public EstadoEntregaTec ParaContrato(Guid contratoId) => _porContrato.GetValueOrDefault(contratoId, _porDefecto);

    /// <summary>Fecha de inicio de cada contrato que trae el panorama, también sin consentimiento.</summary>
    public IReadOnlyDictionary<Guid, DateOnly> Inicios => _inicios;

    public static Task<EntregaDocumentalTec> ConsultarAsync(IMediator mediator, CancellationToken ct) =>
        ConsultarAsync(mediator, refresco: false, propagarDenegacion: false, ct);

    public static Task<EntregaDocumentalTec> ConsultarAsync(IMediator mediator, bool refresco, CancellationToken ct) =>
        ConsultarAsync(mediator, refresco, propagarDenegacion: true, ct);

    private static async Task<EntregaDocumentalTec> ConsultarAsync(
        IMediator mediator, bool refresco, bool propagarDenegacion, CancellationToken ct)
    {
        QuienLeeDto? panorama;
        try
        {
            panorama = await mediator.Send(new ObtenerQuienLeeQuery(SoloEntrega: refresco), ct);
            // La consulta reserva null para la denegación. Sin consentimiento hay un panorama sin entrega.
            if (propagarDenegacion && panorama is null) throw new AccesoListadoDenegadoException();
        }
        catch (Exception ex) when (!refresco && !ct.IsCancellationRequested
            && (!propagarDenegacion || !RefrescoListado<RequerimientoTec>.EsDenegacion(ex)))
        {
            // Una lectura auxiliar fallida deja el dato sin determinar y conserva la operación principal.
            panorama = null;
        }
        return new EntregaDocumentalTec(panorama);
    }
}
