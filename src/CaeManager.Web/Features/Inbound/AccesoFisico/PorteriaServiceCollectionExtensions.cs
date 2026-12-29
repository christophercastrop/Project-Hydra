using CaeManager.Application.Inbound.AccesoFisico.Comprobar;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;

namespace CaeManager.Web.Features.Inbound.AccesoFisico;

public static class PorteriaServiceCollectionExtensions
{
    /// <summary>Lo que el servidor consulta para decidir si la portería nombra el reconocimiento médico entre lo que falta.</summary>
    public static IServiceCollection AddInboundPorteria(this IServiceCollection servicios) =>
        servicios.AddSingleton(sp =>
        {
            var entorno = sp.GetRequiredService<IHostEnvironment>();
            var configuracion = sp.GetRequiredService<IConfiguration>();
            return new DisponibilidadReconocimientoMedicoEnPorteria(entorno.EnvironmentName,
                () => configuracion[DisponibilidadReconocimientoMedicoEnPorteria.Clave],
                () => IdentificadorDeDespliegue.Leer(configuracion, Environment.GetEnvironmentVariables()));
        });
}