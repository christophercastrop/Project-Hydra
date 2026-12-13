using CaeManager.Web.Components.Inicio;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Features.Inbound.CentroInbound;
using CaeManager.Web.Features.Inbound.Configuracion;
using CaeManager.Web.Features.Inbound.Configuracion.Gobierno;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using CaeManager.Web.Features.Inbound.InformacionDelCentro;
using CaeManager.Web.Features.Inbound.Plantillas.Servicios;
using CaeManager.Web.Features.Inbound.TenantTec.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Features.Inbound;

/// <summary>
/// Registro de los servicios de Web de las pantallas de Inbound. La línea Inbound vigente se lee del Producto Contratado
/// (<see cref="LineaInboundVigenteDelProductoContratado"/>). Las lecturas que todavía no tienen backend fusionado
/// (por ejemplo, la actividad de un contrato) llevan aquí su implementación vacía, con la marca
/// «shortcut: sin backend, cablear cuando entre B-xx» en la propia implementación.
/// </summary>
public static class InboundServicios
{
    public static IServiceCollection Registrar(IServiceCollection servicios)
    {
        servicios.AddScoped<ILineaInboundVigente, LineaInboundVigenteDelProductoContratado>();
        servicios.AddScoped<IEsTenantTecInbound, EsTenantTecPorContratoVinculado>();
        servicios.AddScoped<IActividadDeContratoAcceso, ActividadDeContratoAccesoNoDisponible>();
        servicios.AddScoped<IAptosHoyDelCentro, AptosHoyDelCentroConBackend>();
        servicios.AddScoped<IInformacionDelCentro, InformacionDelCentroConBackend>();
        servicios.AddScoped<ResolutorContratosAcceso>();
        servicios.AddScoped<IUsoDePlantillasRequisitos, UsoDePlantillasRequisitos>();
        servicios.AddScoped<ResolutorPlantillasRequisitos>();
        servicios.AddScoped<IServicioReglasAviso, ServicioReglasAvisoSinBackend>();
        servicios.AddScoped<IServicioGobiernoInbound, ServicioGobiernoInboundSinBackend>();
        servicios.AddScoped<IConfiguracionCadenasInbound, ConfiguracionCadenasInboundConBackend>();
        servicios.AddSingleton(new ComponenteDeInicio(typeof(AvisoContratoNuevoAlInicio), Orden: 100));
        return servicios;
    }
}
