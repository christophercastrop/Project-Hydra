using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using MediatR;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

public enum EstadoEntregaTec
{
    NoDisponible,
    SinEntrega,
    LecturaVigente,

    /// <summary>El contrato se lee, pero la asignación de ese Trabajador aún no está confirmada.</summary>
    AsignacionSinConfirmar,
}

/// <summary>Información para la pantalla. Nunca decide si se puede asignar o subir.</summary>
internal sealed class EntregaDocumentalTec
{
    private readonly Dictionary<Guid, EstadoEntregaTec> _porContrato = [];
    private readonly EstadoEntregaTec _porDefecto = EstadoEntregaTec.NoDisponible;

    private readonly Dictionary<Guid, DateOnly> _inicios = [];
    private readonly HashSet<Guid> _seResuelvenEnQuienLee = [];

    private EntregaDocumentalTec(QuienLeeDto? panorama)
    {
        if (panorama is null)
            return;

        foreach (var contrato in panorama.TenantsTce.SelectMany(destinatario => destinatario.Contratos))
            _inicios[contrato.ContratoAccesoId] = contrato.FechaInicio;

        // Las dos causas que «Quién lee mis documentos» arregla: falta el consentimiento único o se revocó a ese Tenant TCE.
        // Autorizar exige cuenta administradora propia y, sin consentimiento vigente, que se pueda conceder.
        if (panorama.TieneCuentaPropiaAdministradora && (panorama.Consentimiento is not null || panorama.Autorizante is not null))
        {
            _seResuelvenEnQuienLee.UnionWith(panorama.TenantsTce
                .Where(d => d.Estado is EstadoLecturaTenantTce.SinConsentimiento or EstadoLecturaTenantTce.RevocadaPorTi)
                .SelectMany(d => d.Contratos)
                .Where(c => c.EnVigor)
                .Select(c => c.ContratoAccesoId));
        }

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

    /// <summary>
    /// Contratos a los que les falta una lectura que se puede dar desde «Quién lee mis documentos». Solo lo trae la consulta
    /// completa: con <c>SoloEntrega</c> no se proyectan acciones.
    /// </summary>
    public IReadOnlySet<Guid> SeResuelvenEnQuienLee => _seResuelvenEnQuienLee;

    public static Task<EntregaDocumentalTec> ConsultarAsync(ISender mediator, CancellationToken ct) =>
        ConsultarAsync(mediator, refresco: false, propagarDenegacion: false, soloEntrega: false, ct);

    public static Task<EntregaDocumentalTec> ConsultarAsync(ISender mediator, bool refresco, bool conAcciones, CancellationToken ct) =>
        ConsultarAsync(mediator, refresco, propagarDenegacion: true, soloEntrega: refresco && !conAcciones, ct);

    private static async Task<EntregaDocumentalTec> ConsultarAsync(
        ISender mediator, bool refresco, bool propagarDenegacion, bool soloEntrega, CancellationToken ct)
    {
        QuienLeeDto? panorama;
        try
        {
            panorama = await mediator.Send(new ObtenerQuienLeeQuery(SoloEntrega: soloEntrega), ct);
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
