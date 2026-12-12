using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.CentrosInbound;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Centros;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

public partial class ContratosAccesoBajoRuntimeTests
{
    [Fact]
    public async Task El_papel_Inbound_ve_el_Centro_pero_el_alta_excluye_al_Cliente_empresarial_sin_EsCritico()
    {
        var centro = new Centro(_segundaContratista, _cliente, "Nave sin clasificación");
        await using (var siembra = Contexto(_propietario.Id))
        {
            siembra.Centros.Add(centro);
            await siembra.SaveChangesAsync();
        }

        var usuario = new CurrentUserServiceFalso(_administradorAjeno, Roles.GestorCae, _ajeno.Id,
            porOperacion: true, papel: PapelActivo.Inbound);
        var tenant = new TenantActualAmbiental { TenantId = _propietario.Id };
        await using var contexto = ContextoAuditado(tenant, usuario, _administradorAjeno);
        (await contexto.Empresas.SingleAsync(e => e.Id == centro.ClienteId)).EsCritico.Should().BeNull();
        var servicios = new ServiceCollection();
        servicios.AddLogging();
        servicios.AddMediatR(c => c.RegisterServicesFromAssemblyContaining<ObtenerCentrosParaAltaContratoAccesoQuery>());
        servicios.AddTransient(typeof(IPipelineBehavior<,>), typeof(AmbitoInboundBehavior<,>));
        servicios.AddSingleton<ICentrosQueryContext>(contexto);
        servicios.AddSingleton<IEmpresasQueryContext>(contexto);
        servicios.AddSingleton<IRotulosCentrosQueryContext>(contexto);
        servicios.AddSingleton<ICurrentUserService>(usuario);
        servicios.AddSingleton<ITenantActual>(tenant);
        servicios.AddSingleton<IAutorizacionInbound>(new AutorizacionInbound(usuario));
        servicios.AddSingleton<IAlcanceDatosService>(new AlcanceDatosService(contexto, usuario, tenant, new SesionPrivilegiadaAusente()));
        await using var proveedor = servicios.BuildServiceProvider();
        var mediador = proveedor.GetRequiredService<ISender>();

        var gestionables = await mediador.Send(new ObtenerCentrosParaGestionInboundQuery());
        gestionables.Should().ContainSingle(c => c.Id == centro.Id && c.Nombre == centro.Nombre && c.ClienteEmpresarialId == Guid.Empty);
        gestionables.Should().ContainSingle(c => c.Id == _centro && c.ClienteEmpresarialId == _cliente);
        var ofrecidos = await mediador.Send(new ObtenerCentrosParaAltaContratoAccesoQuery());
        ofrecidos.Select(c => c.Id).Should().Equal([_centro]);
        (await mediador.Send(new ObtenerCentroInboundPorIdQuery(centro.Id))).Should().BeNull();
        (await mediador.Send(new ObtenerCentroInboundPorIdQuery(_centro))).Should().NotBeNull();
    }
}
