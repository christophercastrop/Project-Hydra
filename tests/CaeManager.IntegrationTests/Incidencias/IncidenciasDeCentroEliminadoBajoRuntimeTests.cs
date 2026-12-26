using CaeManager.Application.Common;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.Incidencias.Queries.ObtenerIncidenciaPorId;
using CaeManager.Application.Incidencias.Queries.ObtenerIncidencias;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Incidencias;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Incidencias;

/// <summary>
/// Las Incidencias de un Centro eliminado siguen en el listado (y en la exportación, que pagina la misma consulta), en el
/// detalle y en el recuento del Panel de dirección para quien alcanza el Tenant entero, marcadas. Quien tiene un ámbito
/// acotado, ninguno o es de otro Tenant no gana ninguna.
///
/// <para>
/// Contra PostgreSQL real como <c>cae_app_runtime</c>, con el <see cref="AlcanceDatosService"/> y los handlers de producción:
/// la lectura salta los filtros globales de EF, así que lo que la separa de otro Tenant son su predicado y RLS.
/// </para>
/// </summary>
public class IncidenciasDeCentroEliminadoBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();

    private readonly Tenant _propietario = new("Tenant propietario de prueba");
    private readonly Tenant _otroPropietario = new("Otro Tenant propietario de prueba");

    private readonly Guid _administrador = Guid.NewGuid();
    private readonly Guid _consulta = Guid.NewGuid();
    private readonly Guid _gestorUniversal = Guid.NewGuid();
    private readonly Guid _gestorSinCartera = Guid.NewGuid();
    private readonly Guid _gestorBajoOperacionAcotada = Guid.NewGuid();
    private readonly Guid _usuarioDeCliente = Guid.NewGuid();

    private Guid _centroEliminado;
    private Guid _enCentroVivo;
    private Guid _enCentroEliminado;
    private Guid _enCentroEliminadoConTrabajadorEliminado;
    private Guid _delOtroTenant;

    public async Task InitializeAsync()
    {
        var ahora = DateTime.UtcNow;

        await using (var contexto = ContextoDeSiembra(_propietario.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_propietario, _otroPropietario);
            var roles = await contexto.Roles.AsNoTracking().ToDictionaryAsync(r => r.Name!, r => r.Id);

            var cliente = Empresa.CrearComoCliente("Cliente empresarial A", "B10380186", false, null, null);
            var propia = new Empresa("Empresa propia", "B10380194");
            contexto.Empresas.AddRange(cliente, propia);
            await contexto.SaveChangesAsync();

            void Cuenta(Guid id, string rol, Guid? clienteId = null)
            {
                contexto.Users.Add(new ApplicationUser
                {
                    Id = id,
                    TenantId = _propietario.Id,
                    ClienteId = clienteId,
                    UserName = $"{id:N}@caemanager.local",
                    NormalizedUserName = $"{id:N}@CAEMANAGER.LOCAL",
                    Email = $"{id:N}@caemanager.local",
                    NormalizedEmail = $"{id:N}@CAEMANAGER.LOCAL",
                    NombreCompleto = rol,
                    EmailConfirmed = true,
                    SecurityStamp = Guid.NewGuid().ToString(),
                    ConcurrencyStamp = Guid.NewGuid().ToString(),
                });
                contexto.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = roles[rol] });
            }

            Cuenta(_administrador, Roles.Administrador);
            Cuenta(_consulta, Roles.Consulta);
            Cuenta(_gestorUniversal, Roles.GestorCae);
            Cuenta(_gestorSinCartera, Roles.GestorCae);
            Cuenta(_gestorBajoOperacionAcotada, Roles.GestorCae);
            Cuenta(_usuarioDeCliente, Roles.Cliente, cliente.Id);

            // Los dos Centros son del mismo Cliente empresarial: la operación acotada a él alcanza el vivo.
            var vivo = new Centro(cliente.Id, propia.Id, "Centro vivo");
            var eliminado = new Centro(cliente.Id, propia.Id, "Centro que se elimina");
            contexto.Centros.AddRange(vivo, eliminado);
            var trabajador = Trabajador.DeEmpresa(propia.Id, "Nora", "Vidal", "12345678Z");
            contexto.Trabajadores.Add(trabajador);
            await contexto.SaveChangesAsync();

            var enVivo = Nueva(vivo.Id, null, 1);
            var enEliminado = Nueva(eliminado.Id, null, 2);
            var conTrabajadorEliminado = Nueva(eliminado.Id, trabajador.Id, 3);
            var incidenciaEliminada = Nueva(eliminado.Id, null, 4);
            contexto.Incidencias.AddRange(enVivo, enEliminado, conTrabajadorEliminado, incidenciaEliminada);
            await contexto.SaveChangesAsync();

            eliminado.MarcarComoEliminado(_administrador);
            trabajador.MarcarComoEliminado(_administrador);
            incidenciaEliminada.MarcarComoEliminado(_administrador);

            var raiz = AsignacionOperacion.Raiz(_propietario.Id, ServicioCae.Outbound, ahora.AddDays(-1), ahora);
            var acotada = AsignacionOperacion.Interna(
                _propietario.Id, ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(cliente.Id), ahora.AddDays(-1), null, ahora);
            contexto.AsignacionesOperacion.AddRange(raiz, acotada);
            contexto.AsignacionesCartera.AddRange(
                AsignacionCartera.Interna(raiz, _gestorUniversal, AmbitoAsignacion.Universal, ahora.AddDays(-1), vigenciaHasta: null, ahora),
                AsignacionCartera.Interna(acotada, _gestorBajoOperacionAcotada, AmbitoAsignacion.Universal, ahora.AddDays(-1), vigenciaHasta: null, ahora));
            await contexto.SaveChangesAsync();

            _centroEliminado = eliminado.Id;
            (_enCentroVivo, _enCentroEliminado, _enCentroEliminadoConTrabajadorEliminado) =
                (enVivo.Id, enEliminado.Id, conTrabajadorEliminado.Id);
        }

        await using (var contexto = ContextoDeSiembra(_otroPropietario.Id))
        {
            var cliente = Empresa.CrearComoCliente("Cliente empresarial del otro Tenant", "B10380186", false, null, null);
            var propia = new Empresa("Empresa propia del otro Tenant", "B10380194");
            contexto.Empresas.AddRange(cliente, propia);
            var centro = new Centro(cliente.Id, propia.Id, "Centro del otro Tenant");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();
            var incidencia = Nueva(centro.Id, null, 5);
            contexto.Incidencias.Add(incidencia);
            centro.MarcarComoEliminado(_administrador);
            await contexto.SaveChangesAsync();
            _delOtroTenant = incidencia.Id;
        }
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    private static Incidencia Nueva(Guid centroId, Guid? trabajadorId, int dia) =>
        new(centroId, trabajadorId, TipoIncidencia.Accidente, GravedadIncidencia.Grave, new DateOnly(2026, 9, dia), "Descripción");

    public static TheoryData<string> QuienAlcanzaElTenantEntero => new() { "administrador", "consulta", "gestor universal" };

    private (Guid Usuario, string Rol) Cuenta(string quien) => quien switch
    {
        "administrador" => (_administrador, Roles.Administrador),
        "consulta" => (_consulta, Roles.Consulta),
        "gestor universal" => (_gestorUniversal, Roles.GestorCae),
        "gestor bajo operación acotada" => (_gestorBajoOperacionAcotada, Roles.GestorCae),
        "gestor sin cartera" => (_gestorSinCartera, Roles.GestorCae),
        "usuario de cliente" => (_usuarioDeCliente, Roles.Cliente),
        _ => throw new ArgumentOutOfRangeException(nameof(quien)),
    };

    [Theory]
    [MemberData(nameof(QuienAlcanzaElTenantEntero))]
    public async Task Quien_alcanza_el_Tenant_entero_las_ve_marcadas_en_el_listado_y_en_el_detalle(string quien)
    {
        var lectura = await LeerAsync(quien);

        lectura.Listado.Select(i => (i.Id, i.CentroEliminado)).Should().Equal(
            (_enCentroEliminadoConTrabajadorEliminado, true), (_enCentroEliminado, true), (_enCentroVivo, false));
        lectura.Total.Should().Be(3, "ni la Incidencia eliminada ni la del otro Tenant cuentan");
        lectura.Listado.Single(i => i.Id == _enCentroEliminado).CentroNombre.Should().Be("Centro que se elimina");
        lectura.Listado.Single(i => i.Id == _enCentroEliminadoConTrabajadorEliminado).TrabajadorNombre.Should().BeNull(
            "un Trabajador eliminado no se nombra, igual que en un Centro vivo");

        lectura.DetalleEnCentroEliminado!.CentroEliminado.Should().BeTrue();
        lectura.DetalleEnCentroVivo!.CentroEliminado.Should().BeFalse();
        lectura.DetalleDelOtroTenant.Should().BeNull();
    }

    [Theory]
    [InlineData("gestor bajo operación acotada", 1)]
    [InlineData("usuario de cliente", 1)]
    [InlineData("gestor sin cartera", 0)]
    public async Task Un_ambito_acotado_no_gana_las_de_Centros_eliminados(string quien, int visibles)
    {
        var lectura = await LeerAsync(quien);

        // El control es el Centro vivo del mismo Cliente empresarial: quien lo tiene en su ámbito sigue viendo la suya.
        lectura.Listado.Select(i => i.Id).Should().Equal(visibles == 1 ? [_enCentroVivo] : Array.Empty<Guid>());
        lectura.Total.Should().Be(visibles);
        lectura.DetalleEnCentroEliminado.Should().BeNull();
        lectura.DetalleDelOtroTenant.Should().BeNull();
    }

    [Theory]
    [InlineData("administrador")]
    [InlineData("gestor universal")]
    [InlineData("gestor bajo operación acotada")]
    [InlineData("gestor sin cartera")]
    public async Task El_recuento_de_abiertas_del_panel_es_el_del_listado(string quien)
    {
        var lectura = await LeerAsync(quien);

        lectura.AbiertasEnElPanel.Should().Be(lectura.Total, "todas las sembradas están sin resolver");
    }

    [Fact]
    public async Task Filtrar_por_el_Centro_eliminado_devuelve_solo_las_suyas()
    {
        var lectura = await LeerAsync("gestor universal", _centroEliminado);

        lectura.Listado.Select(i => i.Id).Should().Equal(_enCentroEliminadoConTrabajadorEliminado, _enCentroEliminado);
    }

    [Fact]
    public async Task Sin_Tenant_en_el_contexto_no_devuelve_ninguna()
    {
        // Alcance total y la conexión de siembra, sin RLS que tape el resultado: decide el predicado de la consulta.
        await using var contexto = ContextoDeSiembra(_propietario.Id);
        var sinTenant = new TenantActualAmbiental { TenantId = null };

        var listado = await new ObtenerIncidenciasQueryHandler(contexto, contexto, contexto, new AlcanceDatosServiceFalso(), sinTenant)
            .Handle(new ObtenerIncidenciasQuery(null, SoloSinResolver: false), CancellationToken.None);
        var deOtro = await new ObtenerIncidenciasQueryHandler(contexto, contexto, contexto, new AlcanceDatosServiceFalso(),
                new TenantActualAmbiental { TenantId = _propietario.Id })
            .Handle(new ObtenerIncidenciasQuery(null, SoloSinResolver: false), CancellationToken.None);

        listado.TotalElementos.Should().Be(0);
        deOtro.Elementos.Select(i => i.Id).Should().HaveCount(3).And.NotContain(_delOtroTenant,
            "sin los filtros globales, el Tenant lo separa el predicado explícito");
    }

    private sealed record Lectura(
        IReadOnlyList<IncidenciaListaDto> Listado, int Total, IncidenciaDetalleDto? DetalleEnCentroEliminado,
        IncidenciaDetalleDto? DetalleEnCentroVivo, IncidenciaDetalleDto? DetalleDelOtroTenant, int AbiertasEnElPanel);

    private async Task<Lectura> LeerAsync(string quien, Guid? centroId = null)
    {
        var (usuario, rol) = Cuenta(quien);
        var tenantActual = new TenantActualAmbiental { TenantId = _propietario.Id };
        var usuarioActual = new CurrentUserServiceFalso(usuario, rol, tenantOrigenId: _propietario.Id);
        await using var contexto = ContextoRuntime(tenantActual, usuarioActual);
        var alcance = new AlcanceDatosService(contexto, usuarioActual, tenantActual, new SesionPrivilegiadaAusente());

        var listado = await new ObtenerIncidenciasQueryHandler(contexto, contexto, contexto, alcance, tenantActual)
            .Handle(new ObtenerIncidenciasQuery(null, SoloSinResolver: false, CentroId: centroId), CancellationToken.None);
        var detalle = new ObtenerIncidenciaPorIdQueryHandler(contexto, contexto, alcance, tenantActual);
        var kpis = new ObtenerCatalogoKpisQueryHandler(
            contexto, contexto, null!, contexto, contexto, alcance, null!, contexto, contexto, contexto, contexto, contexto, contexto);
        var panel = await kpis.CalcularIncidenciasAsync(await alcance.ObtenerCentroIdsVisiblesAsync(), CancellationToken.None);

        return new Lectura(
            listado.Elementos.ToList(), listado.TotalElementos,
            await detalle.Handle(new ObtenerIncidenciaPorIdQuery(_enCentroEliminado), CancellationToken.None),
            await detalle.Handle(new ObtenerIncidenciaPorIdQuery(_enCentroVivo), CancellationToken.None),
            await detalle.Handle(new ObtenerIncidenciaPorIdQuery(_delOtroTenant), CancellationToken.None),
            panel.Abiertas);
    }

    /// <summary>Conexión de <c>cae_app_runtime</c> en el Tenant propietario: RLS aplica.</summary>
    private CaeManagerDbContext ContextoRuntime(TenantActualAmbiental tenantActual, CurrentUserServiceFalso usuarioActual)
    {
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion),
                npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(
                new TenantSelladoInterceptor(tenantActual),
                new TenantRlsConnectionInterceptor(
                    tenantActual, new SinTenantSeleccionado(), usuarioActual, BaseDatosPostgresDePruebas.FirmanteContextoRls))
            .Options;
        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }

    private CaeManagerDbContext ContextoDeSiembra(Guid tenantId)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = tenantId };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;
        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
