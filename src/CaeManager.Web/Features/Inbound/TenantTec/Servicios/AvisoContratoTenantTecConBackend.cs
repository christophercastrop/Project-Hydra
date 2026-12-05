using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DecidirTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerAvisosContratoNuevo;
using CaeManager.Web.Features.Inbound.TenantTec.Recursos;
using MediatR;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>
/// El aviso de contrato nuevo con datos reales (B-09b, PLAN-B09 § aviso de contrato nuevo): lee los Tenants TCE que esperan
/// la confirmación del par por <see cref="ObtenerAvisosContratoNuevoQuery"/> y responde con <see cref="DecidirTenantTceCommand"/>.
/// La autoridad la deciden los handlers (solo un Administrador con cuenta del propio Tenant TEC, B9-2); aquí solo se traduce.
/// </summary>
/// <remarks>
/// La lectura vinculada de los contratos (<c>app_inbound_tec_contratos_vinculados</c>) da el Tenant TCE, el Centro y las
/// fechas, y nada más: quién dio de alta el contrato y cuándo, su tipo, sus Actividades, quién entra, la dirección y el
/// cupo del Centro, sus requisitos y los documentos pedidos quedan en null, y el aviso no los enseña antes que inventarlos.
/// Deuda terminológica: <c>clienteEmpresarialId</c> lleva aquí el <c>TenantTceId</c>, como en <see cref="QuienLeeTenantTecConBackend"/>.
/// </remarks>
public sealed class AvisoContratoTenantTecConBackend(IMediator mediator, IStringLocalizer<TextosInboundTenantTec> textos)
    : IAvisoContratoTenantTec
{
    public bool Disponible => true;

    public async Task<IReadOnlyList<AvisoContratoTec>> PendientesAsync(CancellationToken ct = default)
    {
        var avisos = await mediator.Send(new ObtenerAvisosContratoNuevoQuery(), ct);
        return avisos.Select(Traducir).ToList();
    }

    /// <param name="clienteEmpresarialId">El <c>TenantTceId</c> (deuda terminológica: ver la clase).</param>
    public async Task<ResultadoAccionTec> ConfirmarAsync(Guid clienteEmpresarialId, CancellationToken ct = default) =>
        (await mediator.Send(new DecidirTenantTceCommand(clienteEmpresarialId, Confirmar: true), ct)).EsExitoso
            ? ResultadoAccionTec.Hecho
            : ResultadoAccionTec.Error;

    /// <summary>Rechaza el par, que se puede revertir; no rechaza ningún contrato concreto, cuyo rechazo sería final.</summary>
    /// <param name="clienteEmpresarialId">El <c>TenantTceId</c> (deuda terminológica: ver la clase).</param>
    public async Task<ResultadoAccionTec> RechazarAsync(Guid clienteEmpresarialId, CancellationToken ct = default) =>
        (await mediator.Send(new DecidirTenantTceCommand(clienteEmpresarialId, Confirmar: false), ct)).EsExitoso
            ? ResultadoAccionTec.Hecho
            : ResultadoAccionTec.Error;

    private AvisoContratoTec Traducir(AvisoContratoNuevoDto aviso)
    {
        var cliente = aviso.Nombre ?? textos["QlClienteSinNombre"].Value;
        var inicio = aviso.Contratos.Min(c => c.FechaInicio);
        var vigencia = aviso.Contratos.All(c => c.FechaFin is not null)
            ? textos["AvVigenciaRango", PresentacionTenantTec.Fecha(inicio), PresentacionTenantTec.Fecha(aviso.Contratos.Max(c => c.FechaFin!.Value))].Value
            : textos["AvVigenciaDesde", PresentacionTenantTec.Fecha(inicio)].Value;

        return new AvisoContratoTec(
            aviso.TenantTceId,
            cliente,
            Iniciales(cliente),
            Fecha: null,
            Por: null,
            EsClienteNuevo: true,
            aviso.Contratos.Count,
            Tipo: null,
            vigencia,
            Actividades: null,
            Entran: null,
            aviso.Contratos
                .Where(c => c.CentroNombre is not null)
                .DistinctBy(c => c.CentroId)
                .Select(c => new CentroAvisoTec(c.CentroNombre!, Direccion: null, Cupo: null, Requisitos: null, Propios: []))
                .ToList(),
            DocumentosAportados: null,
            DocumentosPedidos: null);
    }

    internal static string Iniciales(string nombre) =>
        string.Concat(nombre
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => char.IsLetterOrDigit(p[0]))
            .Take(2)
            .Select(p => char.ToUpperInvariant(p[0])));
}
