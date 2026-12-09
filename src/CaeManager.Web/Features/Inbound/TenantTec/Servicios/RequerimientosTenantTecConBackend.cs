using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Domain.Documentos;
using CaeManager.Web.Features.Inbound.TenantTec.Recursos;
using MediatR;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>
/// Requerimientos del Tenant TEC con datos reales (demo Inbound, P1): la pantalla recibe lo que calcula
/// <see cref="ObtenerRequerimientosTecQuery"/> (tipo de documento de la lectura inversa X-2, con los niveles que lo piden,
/// × sujeto asignado × documento vigente propio, con el veredicto del Tenant TCE). Sin documento vigente propio, «Pendiente de
/// subir»; con documento, el veredicto manda: «Validado», «Rechazado» con su motivo (que la base calla en salud) y la acción
/// de subir otro, o «Pendiente de validar» si el Tenant TCE todavía no lo ha visto. Un «Validado» con vigencia vencida o sin
/// confirmar también permite subir otro. El historial lleva la entrada del rechazo actual. Sin lectura automática. Los
/// errores suben a la pantalla, que los enseña como aviso sin el mensaje.
/// </summary>
public sealed class RequerimientosTenantTecConBackend(IMediator mediator, IStringLocalizer<TextosInboundTenantTec> textos)
    : IRequerimientosTenantTec
{
    public bool Disponible => true;

    public async Task<IReadOnlyList<RequerimientoTec>> ListarAsync(CancellationToken ct = default)
    {
        var filas = await mediator.Send(new ObtenerRequerimientosTecQuery(), ct);
        return filas.Select(Mapear).ToList();
    }

    private RequerimientoTec Mapear(RequerimientoTecDto f)
    {
        var conDocumento = f.Estado == EstadoRequerimientoTecSinVeredicto.PendienteDeValidar;
        // El veredicto solo existe sobre un documento vigente propio; sin documento no hay nada que validar.
        var veredicto = conDocumento ? f.Veredicto : null;
        var estado = veredicto?.Estado switch
        {
            EstadoVeredictoTec.Aceptada => EstadoRequerimientoTec.Validado,
            EstadoVeredictoTec.Rechazada => EstadoRequerimientoTec.Rechazado,
            _ => conDocumento ? EstadoRequerimientoTec.PendienteDeValidar : EstadoRequerimientoTec.PendienteDeSubir,
        };
        var rechazo = veredicto is { Estado: EstadoVeredictoTec.Rechazada } ? veredicto : null;
        var puedeSubir = estado is EstadoRequerimientoTec.PendienteDeSubir or EstadoRequerimientoTec.Rechazado
            || estado == EstadoRequerimientoTec.Validado && f.EstadoDocumento is EstadoDocumento.Vencido or EstadoDocumento.SinConfirmar;
        return new RequerimientoTec(
            f.Id,
            f.ClienteEmpresarialNombre,
            f.TipoDocumentoNombre,
            f.EmpresaNombre,
            PapelEmpresa: null,
            f.Sujeto == SujetoRequerimientoTec.Empresa ? EntidadRequerimientoTec.Empresa : EntidadRequerimientoTec.Trabajador,
            f.SujetoNombre,
            AmbitoEntidad: null,
            f.CentroNombre,
            estado,
            VigenciaDe(f.EstadoDocumento),
            f.DocumentoVencimiento,
            f.DocumentosVigentes,
            Motivo: rechazo?.MotivoRechazo,
            Falta: null,
            f.Criterio,
            puedeSubir ? AccionRequerimientoTec.Subir : AccionRequerimientoTec.Ninguna,
            conDocumento,
            f.EsAptitudMedica,
            Lectura: [],
            // «Cubre N niveles»: un requerimiento por tipo de documento y sujeto, con un nivel por cada capa que lo pide.
            f.Niveles.Select(n => new NivelRequerimientoTec(NivelDe(n.CapaPlantilla), f.TipoDocumentoNombre, f.DocumentoVencimiento)).ToList(),
            Historial: rechazo is null ? [] :
            [
                new VersionDocumentoTec(rechazo.DocumentoOrigenId, rechazo.FechaVeredictoUtc, EstadoRequerimientoTec.Rechazado,
                    SubidoPor: null, AportadoPorAutorizacionUnica: false, Motivo: rechazo.MotivoRechazo, Emision: null),
            ]);
    }

    /// <summary>
    /// Nombre visible de la capa que pide el requisito. Las cuatro capas de plantilla que devuelve la lectura X-2 y el requisito
    /// incluido en el contrato con «Incluir» («Exigencia del contrato», decisión del 2026-12-03) tienen texto propio; una capa
    /// que no se conozca se enseña con un texto genérico, nunca con el valor interno.
    /// </summary>
    private string NivelDe(string capa) => capa switch
    {
        "PorActividad" => textos["NivelActividad"].Value,
        "PorRiesgo" => textos["NivelRiesgo"].Value,
        "DeCentro" => textos["NivelCentro"].Value,
        "ExigenciasClienteEmpresarial" => textos["NivelClienteEmpresarial"].Value,
        RequisitoTecDto.CapaExigenciaContrato => textos["NivelExigenciaContrato"].Value,
        _ => textos["NivelOtro"].Value,
    };

    private static VigenciaRequerimientoTec VigenciaDe(EstadoDocumento? estado) => estado switch
    {
        EstadoDocumento.SinCaducidad or EstadoDocumento.Vigente => VigenciaRequerimientoTec.Vigente,
        EstadoDocumento.Proximo => VigenciaRequerimientoTec.Proximo,
        EstadoDocumento.Urgente => VigenciaRequerimientoTec.Urgente,
        EstadoDocumento.Vencido => VigenciaRequerimientoTec.Vencido,
        _ => VigenciaRequerimientoTec.SinVigencia,
    };
}
