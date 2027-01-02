using CaeManager.Application.Auditoria;
using CaeManager.Application.Auditoria.Queries;
using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Documentos;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.MultiTenancy;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.IntegrationTests;

/// <summary>
/// La invalidación solo sirve si quien invalida es la MISMA instancia que memoiza. Con la composición
/// real (AddApplication + AddInfrastructure), dentro de un scope, el invalidador y el servicio de
/// alcance son el mismo objeto; en otro scope, otro distinto (la memoización sigue siendo por scope).
/// </summary>
public class InvalidadorAlcanceComposicionTests
{
    [Fact]
    public void La_composicion_real_resuelve_el_historial_y_todas_las_fichas_sin_abrir_conexion()
    {
        using var proveedor = ProveedorConLaComposicionReal();
        using var scope = proveedor.CreateScope();
        var servicios = scope.ServiceProvider;

        // El parámetro de la ficha es opcional. Si desaparece el registro, el historial aún se construye.
        servicios.GetRequiredService<NombresDestinatariosDocumento>().Should().NotBeNull();
        servicios.GetServices<IVisibilidadFichaDeAuditoria>().Should().ContainSingle(f => f.EntidadTipo == "Documento");
        servicios.GetRequiredService<IRequestHandler<ObtenerAuditoriaQuery, ResultadoPaginado<RegistroAuditoriaListaDto>>>()
            .Should().BeOfType<ObtenerAuditoriaQueryHandler>();
    }

    /// <summary>
    /// CrearDocumento, RenovarDocumento y GenerarDocumentoIndividual hacen nacer la Gestión automática dentro del acto:
    /// con la composición real, el servicio y su repositorio se resuelven. Si falta el registro del repositorio, crear
    /// cualquier Documento falla al activar el handler.
    /// </summary>
    [Fact]
    public void La_composicion_real_resuelve_el_nacimiento_de_la_gestion_automatica_y_su_repositorio()
    {
        using var proveedor = ProveedorConLaComposicionReal();
        using var scope = proveedor.CreateScope();

        scope.ServiceProvider.GetRequiredService<CaeManager.Domain.Gestiones.IGestionAutomaticaRepository>()
            .Should().BeOfType<CaeManager.Infrastructure.Persistence.Repositories.GestionAutomaticaRepository>();
        scope.ServiceProvider.GetRequiredService<CaeManager.Application.Gestiones.INacimientoGestionAutomaticaService>()
            .Should().BeOfType<CaeManager.Application.Gestiones.NacimientoGestionAutomaticaService>();
    }

    [Fact]
    public void El_invalidador_y_el_servicio_de_alcance_son_la_misma_instancia_dentro_de_un_scope()
    {
        using var proveedor = ProveedorConLaComposicionReal();
        using var scope = proveedor.CreateScope();
        using var otroScope = proveedor.CreateScope();

        var alcance = scope.ServiceProvider.GetRequiredService<IAlcanceDatosService>();
        var invalidador = scope.ServiceProvider.GetRequiredService<IInvalidadorAlcance>();

        alcance.Should().BeOfType<AlcanceDatosService>();
        invalidador.Should().BeSameAs(alcance);
        otroScope.ServiceProvider.GetRequiredService<IInvalidadorAlcance>().Should().NotBeSameAs(invalidador);
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("false", "habilitado", false)]
    [InlineData("true", "invalido", false)]
    [InlineData("true", null, false)]
    [InlineData("true", "habilitado", true)]
    public void Captura_ciega_requiere_validacion_y_un_Tenant_explicito(string? validacion, string? seleccion, bool activa)
    {
        var id = Guid.NewGuid();
        using var proveedor = ProveedorConLaComposicionReal(validacion, seleccion == "habilitado" ? id.ToString() : seleccion);
        using var scope = proveedor.CreateScope();
        var servicios = scope.ServiceProvider;
        (servicios.GetService<CapturaSombraInbound>() is not null).Should().Be(activa);
        (servicios.GetService<IRegistroSombraInbound>() is not null).Should().Be(activa);
        (servicios.GetService<IInformeSombraInbound>() is not null).Should().Be(activa);
        if (activa)
            servicios.GetRequiredService<TenantsSombraInbound>().Habilitados.Should().Equal(id);
    }

    [Theory]
    [InlineData("Inbound:Validacion:Habilitado", "false")]
    [InlineData("Inbound:Validacion:TenantsSombra:0", "")]
    public void La_retirada_interrumpe_la_captura_en_el_mismo_circuito(string clave, string valor)
    {
        var id = Guid.NewGuid();
        using var proveedor = ProveedorConLaComposicionReal("true", id.ToString());
        var tenants = proveedor.GetRequiredService<TenantsSombraInbound>();
        tenants.Habilitados.Should().Contain(id);
        proveedor.GetRequiredService<IConfiguration>()[clave] = valor;
        tenants.Habilitados.Should().BeEmpty();
    }

    private static ServiceProvider ProveedorConLaComposicionReal(string? validacion = null, string? tenant = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CaeManagerDb"] = "Host=localhost;Database=no_se_conecta;Username=x;Password=x",
            ["ConnectionStrings:CaeManagerDbRuntime"] = "Host=localhost;Database=no_se_conecta;Username=x;Password=x",
            ["Inbound:Validacion:Habilitado"] = validacion,
            ["Inbound:Validacion:TenantsSombra:0"] = tenant,
            // WebApplication.CreateBuilder() arranca en Production: sin esto, el registro
            // de Data Protection se niega por falta de certificado (P1-F3), que aquí no se prueba.
            ["DataProtection:PermitirClavesSinCifrar"] = "true",
        });
        builder.Services.AddApplication();
        builder.Services.AddInfrastructure(builder.Configuration, builder.Environment);
        // Las dependencias que aporta la capa Web y no Infrastructure.
        builder.Services.AddScoped<ITenantActual>(_ => new TenantActualAmbiental());
        builder.Services.AddScoped<IClienteActivoSeleccionado, SinSeleccion>();
        builder.Services.AddScoped<IActorAuditoria, ActorSinResolver>();
        builder.Services.AddScoped<ICurrentUserService>(_ => new CurrentUserServiceFalso(Guid.NewGuid(), "GestorCae", Guid.NewGuid()));

        return builder.Services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = false });
    }

    private sealed class SinSeleccion : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }

    private sealed class ActorSinResolver : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(ActorAuditoria.SinResolver);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => ActorAuditoria.SinResolver;
    }
}
