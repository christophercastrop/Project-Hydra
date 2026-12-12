using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ControlAcceso.Commands.AsignarCentrosControlAcceso;
using CaeManager.Application.Inbound.ControlAcceso.Queries.ObtenerCentrosDeControlAccesoDeUsuario;
using CaeManager.Application.Inbound.ControlAcceso.Queries.ObtenerMisCentrosDeControlAcceso;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ControlAcceso;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ControlAcceso;

public class ControlAccesoCentrosHandlersBajoRuntimeTests(DosTenantsTceFixture datos) : IClassFixture<DosTenantsTceFixture>
{
    [Fact]
    public async Task Reemplazar_Centros_conserva_los_no_gestionables_y_rechaza_los_de_otro_Tenant()
    {
        var anterior = await datos.CrearCentroAsync(datos.X, "B10380186", "Planta anterior");
        var nuevo = await datos.CrearCentroAsync(datos.X, "B10380194", "Planta nueva");
        var reservado = await datos.CrearCentroAsync(datos.X, "B10380228", "Planta fuera de cartera");
        var ajeno = await datos.CrearCentroAsync(datos.Y, "B10380186", "Planta de Y");
        var portero = await datos.CrearCuentaAsync(datos.X, Roles.ControlAcceso);
        var segundo = await datos.CrearCuentaAsync(datos.X, Roles.ControlAcceso);
        var porteroY = await datos.CrearCuentaAsync(datos.Y, Roles.ControlAcceso);
        var gestorCae = new CurrentUserServiceFalso(await datos.CrearCuentaAsync(datos.X, Roles.GestorCae),
            Roles.GestorCae, datos.X.Id, papel: PapelActivo.TenantDeOrigen);
        var cartera = new AlcanceDatosServiceFalso(centroIdsParaGestion: [anterior, nuevo]);

        await using (var x = datos.Runtime(datos.X))
        {
            x.UsuariosControlAccesoCentro.AddRange(new UsuarioControlAccesoCentro(portero, anterior),
                new UsuarioControlAccesoCentro(portero, reservado), new UsuarioControlAccesoCentro(segundo, anterior));
            await x.SaveChangesAsync();
        }
        await using (var y = datos.Runtime(datos.Y))
        {
            y.UsuariosControlAccesoCentro.Add(new UsuarioControlAccesoCentro(porteroY, ajeno));
            await y.SaveChangesAsync();
        }

        // La selección de partida es la que ve el Gestor CAE: solo «anterior» (de su cartera); «reservado» no lo ve ni lo retira.
        (await AsignarAsync(gestorCae, cartera, new(portero, [nuevo], [anterior]))).EsExitoso.Should().BeTrue();
        (await MisCentrosAsync(datos.X, portero)).Should().BeEquivalentTo([nuevo, reservado]);

        await using (var x = datos.Runtime(datos.X, gestorCae))
        {
            var consulta = new ObtenerCentrosDeControlAccesoDeUsuarioQueryHandler(
                new UsuarioControlAccesoCentroRepository(x), x, cartera, new AutorizacionInbound(gestorCae));
            var visibles = await consulta.Handle(new(portero), default);
            visibles.Select(c => c.CentroId).Should().Equal(nuevo);
        }

        // Sin recorte de cartera, solo la frontera de Tenant puede excluir la planta de Y.
        var administrador = datos.Administrador(datos.X);
        // El Administrador ve la selección vigente completa, así que el cotejo pasa y la que rechaza es la frontera de Tenant.
        var mezcla = await AsignarAsync(administrador, new(), new(portero, [anterior, ajeno], [nuevo, reservado]));
        mezcla.Error.Should().Be(ControlAccesoErrores.CentroNoEncontrado);
        var cuentaAjena = await AsignarAsync(administrador, new(), new(porteroY, [nuevo], []));
        cuentaAjena.Error.Should().Be(ControlAccesoErrores.UsuarioNoValido);

        (await MisCentrosAsync(datos.X, portero)).Should().BeEquivalentTo([nuevo, reservado]);
        (await MisCentrosAsync(datos.X, segundo)).Should().Equal(anterior);
        (await MisCentrosAsync(datos.Y, porteroY)).Should().Equal(ajeno);
    }

    private async Task<Result> AsignarAsync(CurrentUserServiceFalso usuario, AlcanceDatosServiceFalso cartera,
        AsignarCentrosControlAccesoCommand comando)
    {
        await using var contexto = datos.Runtime(datos.X, usuario);
        var tenant = new TenantActualAmbiental { TenantId = datos.X.Id };
        var servicios = new ServiceCollection();
        servicios.AddLogging();
        servicios.AddSingleton(contexto);
        servicios.AddIdentityCore<ApplicationUser>().AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<CaeManager.Infrastructure.Persistence.CaeManagerDbContext>();
        await using var proveedor = servicios.BuildServiceProvider();
        using var ambito = proveedor.CreateScope();
        var directorio = new DirectorioUsuariosTenant(ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
            contexto, tenant, new PuertaAccesoDatos(), contexto, usuario);
        return await new AsignarCentrosControlAccesoCommandHandler(new UsuarioControlAccesoCentroRepository(contexto),
            directorio, contexto, cartera, tenant, contexto, new AutorizacionInbound(usuario), new TransaccionDeComando(contexto))
            .Handle(comando, default);
    }

    private async Task<Guid[]> MisCentrosAsync(Tenant tenant, Guid portero)
    {
        var cuenta = new CurrentUserServiceFalso(portero, Roles.ControlAcceso, tenant.Id, papel: PapelActivo.TenantDeOrigen);
        await using var contexto = datos.Runtime(tenant, cuenta);
        var consulta = new ObtenerMisCentrosDeControlAccesoQueryHandler(new UsuarioControlAccesoCentroRepository(contexto),
            contexto, cuenta, new AutorizacionInbound(cuenta));
        return (await consulta.Handle(new(), default)).Select(c => c.CentroId).ToArray();
    }
}
