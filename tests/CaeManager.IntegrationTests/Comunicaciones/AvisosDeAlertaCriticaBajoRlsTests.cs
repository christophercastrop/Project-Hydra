using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.IntegrationTests.Comunicaciones;

/// <summary>
/// A quién se avisa de una alerta crítica en la ingesta: <b>como <c>cae_app_runtime</c></b>, sin usuario y con solo el Tenant
/// propietario fijado, con el directorio de cuentas y el <see cref="AlcanceDatosService"/> reales. Los controles positivos
/// (cartera propia y de equipo) comprueban que en esas condiciones las carteras se leen.
/// </summary>
public class AvisosDeAlertaCriticaBajoRlsTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly EphemeralDataProtectionProvider _proteccion = new();
    private readonly TenantActualPorAmbito _tenantActual = new();
    private readonly Guid _direccion = Guid.NewGuid();
    private readonly Guid _conCartera = Guid.NewGuid();
    private readonly Guid _conEquipo = Guid.NewGuid();
    private readonly Guid _sinCartera = Guid.NewGuid();
    private Guid _tenant;
    private Guid _clienteEmpresarial;
    private Guid _otroClienteEmpresarial;
    private Guid _contratista;

    public async Task InitializeAsync()
    {
        await using var propietario = CrearPropietario();
        await propietario.Database.MigrateAsync();
        var tenant = new Tenant("Tenant propietario de la conversación");
        propietario.Tenants.Add(tenant);
        await propietario.SaveChangesAsync();
        _tenant = tenant.Id;

        using var ambito = AmbitoTenantExplicito.Establecer(_tenant);
        var cliente = Empresa.CrearComoCliente("Montajes Springfield", "B12345674", false, null, null);
        var otroCliente = Empresa.CrearComoCliente("Montajes Shelbyville", "B10380194", false, null, null);
        var contratista = Empresa.CrearComoContraparte("Contratista de prueba", "B10380186");
        propietario.Empresas.AddRange(cliente, otroCliente, contratista);
        await propietario.SaveChangesAsync();
        (_clienteEmpresarial, _otroClienteEmpresarial, _contratista) = (cliente.Id, otroCliente.Id, contratista.Id);

        await CrearCuentaAsync(propietario, _direccion, Roles.DireccionCae);
        foreach (var coordinador in new[] { _conCartera, _conEquipo, _sinCartera })
            await CrearCuentaAsync(propietario, coordinador, Roles.CoordinadorCae);
        var gestorDelEquipo = Guid.NewGuid();
        await CrearCuentaAsync(propietario, gestorDelEquipo, Roles.GestorCae, coordinador: _conEquipo);

        var ahora = DateTime.UtcNow;
        var raiz = AsignacionOperacion.Raiz(_tenant, ServicioCae.Outbound, ahora.AddDays(-2), ahora);
        propietario.AsignacionesOperacion.Add(raiz);
        foreach (var persona in new[] { _conCartera, gestorDelEquipo })
            propietario.AsignacionesCartera.Add(AsignacionCartera.Interna(raiz, persona, AmbitoAsignacion.Universal, ahora.AddDays(-1), null, ahora));
        await propietario.SaveChangesAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Theory]
    [InlineData(Ancla.Ninguna)]
    [InlineData(Ancla.ClienteEmpresarial)]
    [InlineData(Ancla.Empresa)]
    public async Task En_la_ingesta_se_avisa_a_la_Direccion_CAE_y_a_quien_ve_la_conversacion_por_cartera_o_por_equipo(Ancla ancla)
    {
        await IngerirAsync(ancla);
        (await AvisadosAsync()).Should().BeEquivalentTo([_direccion, _conCartera, _conEquipo]);
    }

    /// <summary>Un Tenant solo Inbound solo ve en la bandeja los hilos con sus Empresas contratistas: el aviso sigue la misma regla.</summary>
    [Theory]
    [InlineData(Ancla.Ninguna, false)]
    [InlineData(Ancla.ClienteEmpresarial, false)]
    [InlineData(Ancla.Empresa, true)]
    public async Task En_un_Tenant_solo_Inbound_los_Coordinadores_CAE_solo_reciben_el_aviso_de_un_hilo_con_una_Empresa(Ancla ancla, bool avisados)
    {
        await ContratarSoloInboundAsync();
        await IngerirAsync(ancla);
        (await AvisadosAsync()).Should().BeEquivalentTo(avisados ? [_direccion, _conCartera, _conEquipo] : new[] { _direccion });
    }

    /// <summary>La ingesta guarda el hilo reasignado y el aviso a la vez: decide el Cliente empresarial con el que se guardará.</summary>
    [Fact]
    public async Task Con_un_hilo_ya_guardado_y_reasignado_sin_guardar_se_avisa_segun_el_Cliente_empresarial_nuevo()
    {
        var (delAnterior, delNuevo) = (Guid.NewGuid(), Guid.NewGuid());
        Guid hilo;
        await using (var propietario = CrearPropietario())
        {
            using var ambito = AmbitoTenantExplicito.Establecer(_tenant);
            await CrearCuentaAsync(propietario, delAnterior, Roles.CoordinadorCae);
            await CrearCuentaAsync(propietario, delNuevo, Roles.CoordinadorCae);
            var conversacion = new Conversacion("Requerimiento", _clienteEmpresarial);
            propietario.Conversaciones.Add(conversacion);
            var ahora = DateTime.UtcNow;
            foreach (var (persona, cliente) in new[] { (delAnterior, _clienteEmpresarial), (delNuevo, _otroClienteEmpresarial) })
            {
                var operacion = AsignacionOperacion.Interna(
                    _tenant, ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(cliente), ahora.AddDays(-1), null, ahora);
                propietario.AsignacionesOperacion.Add(operacion);
                propietario.AsignacionesCartera.Add(AsignacionCartera.Interna(
                    operacion, persona, AmbitoAsignacion.Universal, ahora.AddDays(-1), null, ahora));
            }
            await propietario.SaveChangesAsync();
            hilo = conversacion.Id;
        }

        using (AmbitoTenantExplicito.Establecer(_tenant))
        {
            await using var db = CrearRuntimeSinUsuario();
            var conversacion = await db.Conversaciones.SingleAsync(c => c.Id == hilo);
            conversacion.AsignarCliente(_otroClienteEmpresarial);
            await AvisarYGuardarAsync(db, conversacion);
        }

        (await AvisadosAsync()).Should().Contain([_direccion, delNuevo]).And.NotContain([delAnterior, _sinCartera]);
    }

    public enum Ancla { Ninguna, ClienteEmpresarial, Empresa }

    private async Task IngerirAsync(Ancla ancla)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(_tenant);
        await using var db = CrearRuntimeSinUsuario();
        var conversacion = new Conversacion("Requerimiento",
            clienteId: ancla == Ancla.ClienteEmpresarial ? _clienteEmpresarial : null,
            empresaId: ancla == Ancla.Empresa ? _contratista : null);
        db.Conversaciones.Add(conversacion);
        await AvisarYGuardarAsync(db, conversacion);
    }

    private async Task AvisarYGuardarAsync(CaeManagerDbContext db, Conversacion conversacion)
    {
        var mensaje = conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo,
            "empresa@example.test", "Inspección de Trabajo", DateTime.UtcNow);
        var alerta = new AlertaCriticaConversacion(mensaje, mensaje.CuerpoHtml, "inspección de trabajo", _tenant, DateTime.UtcNow);
        db.AlertasCriticasConversacion.Add(alerta);

        // Avisar no usa la detección ni la IA.
        await new AlertaCriticaService(new AlertaCriticaRepository(db, _tenantActual), new NotificacionUsuarioRepository(db),
                new DirectorioUsuariosTenant(null!, db, _tenantActual, new PuertaAccesoDatos(), db, null!),
                new CoordinadoresQueVenConversacion(db, _tenantActual, new TenantSoloInboundService(db, TimeProvider.System),
                    NullLogger<CoordinadoresQueVenConversacion>.Instance),
                _tenantActual, null!, null!, null!, NullLogger<AlertaCriticaService>.Instance)
            .AvisarAsync(alerta, confirmada: false, CancellationToken.None);
        await db.SaveChangesAsync();
    }

    private async Task<List<Guid>> AvisadosAsync()
    {
        using var ambito = AmbitoTenantExplicito.Establecer(_tenant);
        await using var propietario = CrearPropietario();
        return await propietario.NotificacionesUsuario.Select(n => n.UsuarioDestinatarioId).ToListAsync();
    }

    private async Task CrearCuentaAsync(CaeManagerDbContext propietario, Guid id, string rol, Guid? coordinador = null)
    {
        var correo = $"u-{id:N}@ejemplo.test";
        propietario.Users.Add(new ApplicationUser
        {
            Id = id,
            UserName = correo,
            NormalizedUserName = correo.ToUpperInvariant(),
            Email = correo,
            NormalizedEmail = correo.ToUpperInvariant(),
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString(),
            NombreCompleto = "Cuenta de prueba",
            CoordinadorUsuarioId = coordinador,
            TenantId = _tenant
        });
        var rolId = await propietario.Roles.Where(r => r.Name == rol).Select(r => r.Id).SingleAsync();
        propietario.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = rolId });
        await propietario.SaveChangesAsync();
    }

    /// <summary>Se siembra con el contexto RLS firmado del Tenant, como en <see cref="PuertaEnvioConversacionBajoRlsTests"/>.</summary>
    private async Task ContratarSoloInboundAsync()
    {
        using var ambito = AmbitoTenantExplicito.Establecer(_tenant);
        await using var siembra = CrearContexto(_cadena, new CurrentUserServiceFalso(Guid.NewGuid(), tenantOrigenId: _tenant));
        var hoy = DateTime.UtcNow;
        siembra.ProductosContratados.Add(ProductoContratado.Contratar(
            LineaProductoContratado.Inbound, "cus_InboundAlertaCritica", TramoTrabajadoresActivos.De1A10,
            ModalidadSuscripcionAlta.Anual, hoy.AddDays(-30), ahoraUtc: hoy, declaraSoloInbound: true));
        await siembra.SaveChangesAsync();
    }

    private CaeManagerDbContext CrearPropietario() =>
        new(new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadena, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(_tenantActual)).Options, _proteccion, _tenantActual);

    private CaeManagerDbContext CrearRuntimeSinUsuario() =>
        CrearContexto(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena), new CurrentUserServiceFalso());

    private CaeManagerDbContext CrearContexto(string cadena, CurrentUserServiceFalso usuario) =>
        new(new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(cadena)
            .AddInterceptors(new TenantSelladoInterceptor(_tenantActual), new ConcurrenciaOptimistaInterceptor(),
                new TenantRlsConnectionInterceptor(_tenantActual, new SinClienteActivo(), usuario, BaseDatosPostgresDePruebas.FirmanteContextoRls))
            .Options, _proteccion, _tenantActual);

    private sealed class TenantActualPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }

    private sealed class SinClienteActivo : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
