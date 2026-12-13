using CaeManager.Application.Common;
using CaeManager.Application.Operaciones;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Operaciones;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Operaciones;

/// <summary>
/// Q25, PR-6: <see cref="ResponsabilidadInbound"/> lee y escribe la Asignación de Cartera Inbound de un Gestor CAE bajo la
/// identidad de runtime y la RLS real, como lo hacen los Commands: las lecturas desde el Tenant de origen del Operador
/// CAE y las escrituras con el Tenant TCE como <see cref="AmbitoTenantExplicito"/>. Las carteras Outbound del mismo Gestor
/// CAE no se ven ni se cierran.
/// </summary>
public class ResponsabilidadInboundBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _operador = new("Operador CAE externo de prueba");
    private readonly Tenant _otroOperador = new("Otro Operador CAE externo de prueba");
    private readonly Tenant _tce = new("Tenant TCE con línea Inbound");
    private readonly Tenant _tceSinLinea = new("Tenant TCE sin línea Inbound");
    private readonly Tenant _tceOutbound = new("Tenant beneficiario Outbound");
    private readonly Tenant _tceDelOtroOperador = new("Tenant TCE con línea Inbound del otro Operador CAE");
    private readonly Guid _gestora = Guid.NewGuid();
    private readonly Guid _otraGestora = Guid.NewGuid();
    private readonly Guid _administrador = Guid.NewGuid();
    private Guid _operacionInbound;
    private Guid _operacionOutbound;

    public async Task InitializeAsync()
    {
        await BaseDatosPostgresDePruebas.MigrarAsync(_cadenaConexion);
        var ahora = DateTime.UtcNow;
        await using (var contexto = ContextoPropietarioDeLaBase(tenant: null))
        {
            contexto.Tenants.AddRange(_operador, _otroOperador, _tce, _tceSinLinea, _tceOutbound, _tceDelOtroOperador);
            var inbound = AsignacionOperacion.Externa(
                _tce.Id, _operador.Id, ServicioCae.Inbound, AmbitoAsignacion.Universal, ahora.AddDays(-1), null, ahora);
            contexto.AsignacionesOperacion.Add(inbound); // Inbound no lleva DelegacionTenant: la ampara la línea
            contexto.AsignacionesOperacion.Add(AsignacionOperacion.Externa(
                _tceSinLinea.Id, _operador.Id, ServicioCae.Inbound, AmbitoAsignacion.Universal, ahora.AddDays(-1), null, ahora));
            // IX_AsignacionesOperacion_DelegacionTotalVigente admite una sola operación externa del Tenant entero por Tenant
            // propietario y servicio: la del otro Operador CAE va sobre su propio Tenant TCE, también con línea Inbound, para
            // que solo la RLS del Tenant de origen la oculte.
            contexto.AsignacionesOperacion.Add(AsignacionOperacion.Externa(
                _tceDelOtroOperador.Id, _otroOperador.Id, ServicioCae.Inbound, AmbitoAsignacion.Universal, ahora.AddDays(-1), null, ahora));
            var outbound = AsignacionOperacion.Externa(
                _tceOutbound.Id, _operador.Id, ServicioCae.Outbound, AmbitoAsignacion.Universal, ahora.AddDays(-1), null, ahora);
            OperacionExternaAmparada.Agregar(contexto, outbound);
            _operacionInbound = inbound.Id;
            _operacionOutbound = outbound.Id;
            await contexto.SaveChangesAsync();

            contexto.AsignacionesCartera.Add(AsignacionCartera.Externa(
                outbound, _gestora, Roles.GestorCae, AmbitoAsignacion.Universal, ahora.AddDays(-1), null, ahora));
            await contexto.SaveChangesAsync();
        }

        await ContratarLineaInboundAsync(_tce, "cus_PagadorResponsabilidadInbound", ahora);
        await ContratarLineaInboundAsync(_tceDelOtroOperador, "cus_PagadorInboundDelOtroOperador", ahora);
    }

    private async Task ContratarLineaInboundAsync(Tenant tenant, string pagador, DateTime ahora)
    {
        await using var contexto = ContextoPropietarioDeLaBase(tenant.Id);
        contexto.ProductosContratados.Add(ProductoContratado.Contratar(LineaProductoContratado.Inbound, pagador,
            TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, ahora.AddDays(-30), ahora));
        await contexto.SaveChangesAsync();
    }

    private async Task<Guid[]> SembrarOperacionesInboundNoAsignablesAsync()
    {
        var ahora = DateTime.UtcNow;
        var inicio = ahora.AddDays(-2);
        var cerrada = new Tenant("Tenant TCE con operación cerrada");
        var suspendida = new Tenant("Tenant TCE con operación suspendida");
        var futura = new Tenant("Tenant TCE con operación futura");
        var caducada = new Tenant("Tenant TCE con operación caducada");
        Tenant[] propietarios = [cerrada, suspendida, futura, caducada];

        AsignacionOperacion Externa(Tenant propietario, DateTime desde, DateTime? hasta = null) =>
            AsignacionOperacion.Externa(propietario.Id, _operador.Id, ServicioCae.Inbound, AmbitoAsignacion.Universal, desde, hasta, inicio);

        await using (var contexto = ContextoPropietarioDeLaBase(tenant: null))
        {
            contexto.Tenants.AddRange(propietarios);
            var operacionCerrada = Externa(cerrada, inicio);
            operacionCerrada.Cerrar(MotivoCierreAsignacion.Revocada, ahora);
            var operacionSuspendida = Externa(suspendida, inicio);
            operacionSuspendida.Suspender();
            contexto.AsignacionesOperacion.AddRange(operacionCerrada, operacionSuspendida,
                Externa(futura, ahora.AddDays(1)), Externa(caducada, inicio, ahora.AddDays(-1)));
            await contexto.SaveChangesAsync();
        }

        foreach (var propietario in propietarios)
            await ContratarLineaInboundAsync(propietario, $"cus_{propietario.Id:N}", ahora);

        // En Inbound solo la operación interna admite un ámbito parcial (Q25). El amparo excluye la parcial y la raíz.
        await ContratarLineaInboundAsync(_operador, "cus_PagadorInboundInterna", ahora);
        await using (var contexto = ContextoPropietarioDeLaBase(_operador.Id))
        {
            var empresa = Empresa.CrearComoCliente("Cliente empresarial de prueba", "B10380202", false, null, null);
            contexto.Empresas.Add(empresa);
            await contexto.SaveChangesAsync();
            contexto.AsignacionesOperacion.AddRange(
                AsignacionOperacion.Raiz(_operador.Id, ServicioCae.Inbound, inicio, ahora),
                AsignacionOperacion.Interna(_operador.Id, ServicioCae.Inbound, AmbitoAsignacion.DeRelacionCliente(empresa.Id), inicio, null, ahora));
            await contexto.SaveChangesAsync();
        }

        return propietarios.Select(t => t.Id).ToArray();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task Asigna_bajo_la_operacion_Inbound_amparada_y_lo_lee_desde_el_Tenant_de_origen()
    {
        var externasNoAsignables = await SembrarOperacionesInboundNoAsignablesAsync();
        await using (var contexto = ContextoRuntime(_operador.Id, _administrador))
        {
            var responsabilidad = new ResponsabilidadInbound(contexto);
            var amparadas = await ((IOperacionesQueryContext)contexto).OperacionesInboundAmparadas
                .Where(o => o.OperadorTenantId == _operador.Id)
                .Select(o => o.PropietarioTenantId).ToListAsync();
            amparadas.Should().BeEquivalentTo(externasNoAsignables.Append(_tce.Id),
                "la RLS y el amparo dejan pasar también las operaciones cerrada, suspendida, futura y caducada");
            (await responsabilidad.ObtenerAsignablesAsync(_operador.Id)).Select(t => t.PropietarioTenantId).Should().Equal(_tce.Id);
            (await responsabilidad.ObtenerAsignablesAsync(_otroOperador.Id)).Should().BeEmpty();
            (await responsabilidad.TieneOperacionVigenteAsync(_operador.Id, _tce.Id)).Should().BeTrue();
            (await responsabilidad.TieneOperacionVigenteAsync(_operador.Id, _tceSinLinea.Id)).Should().BeFalse("sin línea Inbound no se ampara");
            (await responsabilidad.TieneOperacionVigenteAsync(_operador.Id, _tceOutbound.Id)).Should().BeFalse("una Outbound no cuenta");
            (await responsabilidad.TieneOperacionVigenteAsync(_otroOperador.Id, _tceDelOtroOperador.Id)).Should().BeFalse(
                "la operación de otro Operador CAE no se ve desde este Tenant de origen");

            using (AmbitoTenantExplicito.Establecer(_tce.Id))
            {
                (await responsabilidad.AsignarAsync(_tce.Id, _operador.Id, _gestora, _administrador))
                    .Should().Be(ResultadoAsignacionResponsabilidadInbound.Asignada);
                (await responsabilidad.GuardarDetectandoCarreraAsync()).Should().BeTrue();
                (await responsabilidad.AsignarAsync(_tce.Id, _operador.Id, _gestora, _administrador))
                    .Should().Be(ResultadoAsignacionResponsabilidadInbound.YaAsignada);
            }

            using (AmbitoTenantExplicito.Establecer(_tceSinLinea.Id))
                (await responsabilidad.AsignarAsync(_tceSinLinea.Id, _operador.Id, _gestora, _administrador))
                    .Should().Be(ResultadoAsignacionResponsabilidadInbound.SinOperacionVigente);

            (await responsabilidad.ObtenerDelGestorAsync(_operador.Id, _gestora)).Select(t => t.PropietarioTenantId)
                .Should().Equal([_tce.Id], "la cartera Outbound de la misma Gestora CAE no es responsabilidad Inbound");
            (await responsabilidad.TieneOtroResponsableAsync(_operador.Id, _tce.Id, _otraGestora)).Should().BeTrue();
            (await responsabilidad.TieneOtroResponsableAsync(_operador.Id, _tce.Id, _gestora)).Should().BeFalse();
        }

        var emitida = (await CarterasAsync(_operacionInbound)).Should().ContainSingle().Subject;
        emitida.UsuarioId.Should().Be(_gestora);
        emitida.Rol.Should().Be(Roles.GestorCae);
        emitida.PropietarioTenantId.Should().Be(_tce.Id);
        emitida.OperadorTenantId.Should().Be(_operador.Id);
        emitida.Estado.Should().Be(EstadoAsignacion.Vigente);
        emitida.EsPrincipal.Should().BeFalse("en Inbound no hay marca de principal");
    }

    [Fact]
    public async Task Retirar_cierra_solo_la_Inbound_con_RetiradaPorElOperador_y_no_toca_la_Outbound()
    {
        await using (var contexto = ContextoRuntime(_operador.Id, _administrador))
        {
            var responsabilidad = new ResponsabilidadInbound(contexto);
            using (AmbitoTenantExplicito.Establecer(_tce.Id))
            {
                await responsabilidad.AsignarAsync(_tce.Id, _operador.Id, _gestora, _administrador);
                (await responsabilidad.GuardarDetectandoCarreraAsync()).Should().BeTrue();
                (await responsabilidad.RetirarAsync(_tce.Id, _operador.Id, _gestora)).Should().Be(1);
                (await responsabilidad.GuardarDetectandoCarreraAsync()).Should().BeTrue();
            }

            (await responsabilidad.ObtenerDelGestorAsync(_operador.Id, _gestora)).Should().BeEmpty();
        }

        var cerrada = (await CarterasAsync(_operacionInbound)).Should().ContainSingle().Subject;
        cerrada.Estado.Should().Be(EstadoAsignacion.Cerrada);
        cerrada.MotivoCierre.Should().Be(MotivoCierreAsignacion.RetiradaPorElOperador);
        (await CarterasAsync(_operacionOutbound)).Should().ContainSingle().Which.Estado.Should().Be(EstadoAsignacion.Vigente);
    }

    [Fact]
    public async Task Control_sin_el_Tenant_TCE_como_ambito_la_escritura_no_entra()
    {
        await using (var contexto = ContextoRuntime(_operador.Id, _administrador))
        {
            var responsabilidad = new ResponsabilidadInbound(contexto);
            (await responsabilidad.AsignarAsync(_tce.Id, _operador.Id, _gestora, _administrador))
                .Should().Be(ResultadoAsignacionResponsabilidadInbound.Asignada);

            var guardar = () => responsabilidad.GuardarDetectandoCarreraAsync();
            await guardar.Should().ThrowAsync<Exception>(
                "desde el Tenant de origen la cartera no se escribe sobre otro Tenant propietario: por eso los Commands abren el ámbito");
        }

        (await CarterasAsync(_operacionInbound)).Should().BeEmpty();
    }

    private async Task<List<AsignacionCartera>> CarterasAsync(Guid operacionId)
    {
        await using var contexto = ContextoPropietarioDeLaBase(tenant: null);
        return await contexto.AsignacionesCartera.IgnoreQueryFilters().AsNoTracking()
            .Where(c => c.AsignacionOperacionId == operacionId).ToListAsync();
    }

    /// <summary>
    /// Contexto de runtime de una persona del Operador CAE, con un Tenant activo como el <c>TenantActual</c> real: primero el
    /// ámbito explícito, luego el Tenant de origen.
    /// </summary>
    private CaeManagerDbContext ContextoRuntime(Guid tenantOrigen, Guid usuario)
    {
        var tenantActual = new TenantActualDeLaPeticion(tenantOrigen);
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion),
                npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(
                new TenantSelladoInterceptor(tenantActual),
                new TenantRlsConnectionInterceptor(tenantActual, new SinTenantSeleccionado(),
                    new CurrentUserServiceFalso(usuario, "Administrador", tenantOrigenId: tenantOrigen),
                    BaseDatosPostgresDePruebas.FirmanteContextoRls))
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenantActual);
    }

    private sealed class TenantActualDeLaPeticion(Guid tenantDeLaSesion) : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual ?? tenantDeLaSesion;
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }

    private CaeManagerDbContext ContextoPropietarioDeLaBase(Guid? tenant)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = tenant };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;
        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }
}
