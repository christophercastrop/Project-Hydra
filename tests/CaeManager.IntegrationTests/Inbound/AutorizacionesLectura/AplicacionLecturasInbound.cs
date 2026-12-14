using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

internal static class AplicacionLecturasInbound
{
    // El mismo usuario resuelto alimenta la autorización de MediatR y la firma de la conexión de los lectores SQL.
    public static ServiceProvider Crear(string cadena, Guid tenant, Guid usuario, CurrentUserServiceFalso sesion,
        IAlcanceDatosService? ambito = null, Action<IServiceCollection>? configurar = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CaeManagerDb"] = cadena,
            ["ConnectionStrings:CaeManagerDbRuntime"] = BaseDatosPostgresDePruebas.CadenaComoRuntime(cadena),
            ["DataProtection:PermitirClavesSinCifrar"] = "true",
            ["AlmacenamientoArchivos:Ruta"] = Path.Combine(Path.GetTempPath(), $"lecturas-inbound-{Guid.NewGuid():N}")
        });
        var servicios = builder.Services;
        servicios.AddApplication();
        servicios.AddInfrastructure(builder.Configuration, builder.Environment);
        servicios.AddHttpContextAccessor();
        servicios.AddSingleton(BaseDatosPostgresDePruebas.FirmanteContextoRls);
        servicios.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        servicios.AddScoped<IClienteActivoSeleccionado, SinSeleccion>();
        servicios.AddSingleton<ICurrentUserService>(sesion);
        servicios.AddSingleton<ITenantActual>(new TenantActualAmbiental { TenantId = tenant });
        servicios.AddSingleton<IActorAuditoria>(new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(usuario)));
        if (ambito is not null) servicios.AddSingleton(ambito);
        servicios.AddSingleton<IEmailService>(new ArnesPilotoOutbound.EspiaDeCorreo());
        servicios.AddSingleton<IFileStorageService>(new AlmacenDeSiembraInboundEnMemoria());
        configurar?.Invoke(servicios);
        return servicios.BuildServiceProvider();
    }

    public static async Task<CaeManagerDbContext> ComprobarContextoAsync(IServiceProvider servicios,
        Guid tenant, Guid origen, Guid usuario)
    {
        var db = servicios.GetRequiredService<CaeManagerDbContext>();
        (await db.Database.SqlQuery<bool>($"""
            SELECT current_user = 'cae_app_runtime' AND public.app_ctx_valido()
               AND public.app_ctx_tenant_id() = {tenant} AND public.app_ctx_tenant_origen_id() = {origen}
               AND public.app_ctx_usuario_id() = {usuario} AS "Value"
            """).SingleAsync()).Should().BeTrue();
        return db;
    }

    private sealed class SinSeleccion : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
