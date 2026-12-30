using CaeManager.Application.Inbound.ReglasAviso;
using CaeManager.Web.Components.Inicio;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.BusquedaGlobal;
using CaeManager.Web.Features.Inbound.CentroInbound;
using CaeManager.Web.Features.Inbound.Configuracion;
using CaeManager.Web.Features.Inbound.Configuracion.Gobierno;
using CaeManager.Web.Features.Inbound.Configuracion.ReglasAviso;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Components;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using CaeManager.Web.Features.Inbound.InformacionDelCentro;
using CaeManager.Web.Features.Inbound.Inicio.Components;
using CaeManager.Web.Features.Inbound.Plantillas.Servicios;
using CaeManager.Web.Features.Inbound.TenantTec.Components;
using CaeManager.Web.Features.Trabajadores.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound;

/// <summary>
/// Registro de los servicios de Web de las pantallas de Inbound. La línea Inbound vigente se lee del Producto Contratado
/// (<see cref="LineaInboundVigenteDelProductoContratado"/>). Las lecturas que todavía no tienen backend fusionado
/// (por ejemplo, la actividad de un contrato) llevan aquí su implementación vacía, con la marca
/// «shortcut: sin backend, cablear cuando entre B-xx» en la propia implementación.
/// </summary>
public static class InboundServicios
{
    public static IServiceCollection Registrar(IServiceCollection servicios, IConfiguration? configuracion = null)
    {
        servicios.AddSingleton(new OpcionesAvisosInternosInbound(() => configuracion?[OpcionesAvisosInternosInbound.Clave]));
        servicios.AddSingleton(new ComponenteDeInicio(typeof(AvisosInternosAlInicio), Orden: 110));

        servicios.AddScoped<CaeManager.Web.Features.Plataforma.IRotacionFirmaCarnes, RotacionFirmaCarnes>();
        servicios.AddScoped<ILineaInboundVigente, LineaInboundVigenteDelProductoContratado>();
        servicios.AddScoped<IEsTenantTecInbound, EsTenantTecPorContratoVinculado>();
        servicios.AddScoped<IActividadDeContratoAcceso, ActividadDeContratoAccesoConBackend>();
        servicios.AddScoped<IBuscadorTrabajadoresConAcceso, BuscadorTrabajadoresConAccesoConBackend>();
        servicios.AddScoped<IContadorAsignacionesPendientesMenu, ContadorAsignacionesPendientesConBackend>();
        servicios.AddScoped<RefrescoContadoresMenu>();
        servicios.AddScoped<IAptosHoyDelCentro, AptosHoyDelCentroConBackend>();
        servicios.AddScoped<Validacion.IPersonaEnCentroPorValidar, Validacion.PersonaEnCentroPorValidar>();
        servicios.AddScoped<IInformacionDelCentro, InformacionDelCentroConBackend>();
        servicios.AddScoped<ResolutorContratosAcceso>();
        servicios.AddScoped<IUsoDePlantillasRequisitos, UsoDePlantillasRequisitos>();
        servicios.AddScoped<ResolutorPlantillasRequisitos>();
        servicios.AddScoped<IServicioReglasAviso, ServicioReglasAvisoConBackend>();
        servicios.AddScoped<IServicioGobiernoInbound, ServicioGobiernoInboundSinBackend>();
        servicios.AddScoped<IConfiguracionCadenasInbound, ConfiguracionCadenasInboundConBackend>();
        servicios.AddSingleton(new ComponenteDeInicio(typeof(TrabajoDeHoy), Orden: 50) { AntesDelPanel = true });
        servicios.AddSingleton(new ComponenteDeInicio(typeof(AvisoContratoNuevoAlInicio), Orden: 100));
        servicios.AddSingleton(new ComponenteDeInicio(typeof(AvisoRequerimientosAlInicio), Orden: 105));
        servicios.AddSingleton(sp => new PanelDeWorkspace(EntidadWorkspace.ContratoAcceso, typeof(ContratoAccesoWorkspacePanel),
            () => sp.GetRequiredService<IStringLocalizer<TextosContratosAcceso>>()["Kicker"].Value));
        servicios.AddSingleton(sp => new PanelDeWorkspace(EntidadWorkspace.ContratoAccesoRecibido, typeof(ContratoRecibidoWorkspacePanel), () => sp.GetRequiredService<IStringLocalizer<TenantTec.Recursos.TextosVistaContratoRecibido>>()["Rotulo"].Value));
        servicios.AddSingleton(new ComponenteDeEntrada(typeof(PrimerAccesoTecGate)));
        servicios.AddSingleton(new ComponenteFichaTrabajador(typeof(PanelPerfilTrabajador)));
        return servicios;
    }
}
