using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Components;

/// <summary>Solo decide qué enlaces ofrecer. Las guardas de los comandos siguen decidiendo cada escritura.</summary>
internal static class DisponibilidadPuestaEnMarcha
{
    // La Empresa propia y la Subcontrata sin Clientes empresariales siguen abiertas al Tenant TEC
    // participante sin línea Outbound (DN-4 y D5). El alta de Subcontrata sí es del módulo Outbound.
    public static Task<bool> PermiteAltaAsync(IServiceProvider servicios, AvisoRequisitoAlta.Falta requisito) =>
        requisito switch
        {
            AvisoRequisitoAlta.Falta.Empresa => Task.FromResult(true),
            AvisoRequisitoAlta.Falta.Subcontrata => AdmiteOutboundAsync(servicios),
            AvisoRequisitoAlta.Falta.Centro or AvisoRequisitoAlta.Falta.CentroDelCliente => SinCierrePorTenantTecAsync(servicios),
            AvisoRequisitoAlta.Falta.ClienteEmpresarial => AdmiteClientesOImportacionAsync(servicios),
            _ => Task.FromResult(false)
        };

    public static async Task<bool> AdmiteClientesOImportacionAsync(IServiceProvider servicios) =>
        await AdmiteOutboundAsync(servicios) && await SinCierrePorTenantTecAsync(servicios);

    private static async Task<bool> AdmiteOutboundAsync(IServiceProvider servicios) =>
        servicios.GetService<ICurrentUserService>() is { } usuario
        && servicios.GetService<ICriterioDeOutbound>() is { } criterio
        && await criterio.AdmiteOutboundAsync(await usuario.ObtenerPapelActivoAsync());

    private static async Task<bool> SinCierrePorTenantTecAsync(IServiceProvider servicios) =>
        servicios.GetService<ITenantActual>()?.TenantId is { } tenantId
        && servicios.GetService<IOutboundCerradoTenantTec>() is { } limite
        && !await limite.EstaCerradoAsync(tenantId);
}
