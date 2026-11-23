using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Reclamaciones;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Comunicaciones;

/// <summary>
/// La lectura de Vega de un adjunto (DN-K) <b>como <c>cae_app_runtime</c></b>, con los interceptores de sellado y de
/// sesión RLS (mismo arnés que <c>RespuestaSugeridaBajoRlsTests</c>). Dos Tenants propietarios con un adjunto de entrada
/// cada uno, y el ajeno ya con su lectura: se mide la frontera entre Tenants, la FK compuesta con el Tenant, la unicidad
/// por adjunto y que la aplicación solo inserta.
/// </summary>
public class LecturaVegaAdjuntoBajoRlsTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _usuarioId = Guid.NewGuid();
    private CaeManagerDbContext _propietario = null!;
    private TenantActualDeLaPeticion _tenantDeLaPeticion = null!;
    private Guid _tenantSesion;
    private Guid _tenantAjeno;
    private Guid _adjuntoPropio;
    private Guid _adjuntoAjeno;
    private Guid _lecturaAjena;

    public async Task InitializeAsync()
    {
        var tenantPorAmbito = new TenantActualPorAmbito();
        var opcionesPropietario = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantPorAmbito))
            .Options;
        _propietario = new CaeManagerDbContext(opcionesPropietario, new EphemeralDataProtectionProvider(), tenantPorAmbito);
        await _propietario.Database.MigrateAsync();

        var tenantSesion = new Tenant("Tenant propietario de la sesión");
        var tenantAjeno = new Tenant("Tenant propietario ajeno");
        _propietario.Tenants.AddRange(tenantSesion, tenantAjeno);
        await _propietario.SaveChangesAsync();
        _tenantSesion = tenantSesion.Id;
        _tenantAjeno = tenantAjeno.Id;

        _adjuntoPropio = await SembrarAdjuntoAsync(_tenantSesion);
        _adjuntoAjeno = await SembrarAdjuntoAsync(_tenantAjeno);

        using (AmbitoTenantExplicito.Establecer(_tenantAjeno))
        {
            var lectura = LecturaVegaAdjunto.Leida(_adjuntoAjeno, true, "Reconocimiento médico", null, 90, null, null, "modelo", DateTime.UtcNow);
            _propietario.LecturasVegaAdjunto.Add(lectura);
            await _propietario.SaveChangesAsync();
            _lecturaAjena = lectura.Id;
        }

        _tenantDeLaPeticion = new TenantActualDeLaPeticion(_tenantSesion);
    }

    public async Task DisposeAsync()
    {
        await _propietario.DisposeAsync();
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);
    }

    /// <summary>Control del instrumento: sin filtro global de EF, solo RLS puede ocultar la lectura ajena, que existe.</summary>
    [Fact]
    public async Task La_conexion_va_bajo_RLS_y_la_lectura_ajena_existe_pero_no_se_ve()
    {
        await using var runtime = CrearRuntime();
        (await runtime.LecturasVegaAdjunto.IgnoreQueryFilters().CountAsync(l => l.Id == _lecturaAjena)).Should().Be(0);

        await using var propietario = CrearPropietarioLimpio();
        (await propietario.LecturasVegaAdjunto.IgnoreQueryFilters().CountAsync(l => l.Id == _lecturaAjena)).Should().Be(1);
    }

    [Fact]
    public async Task La_lectura_de_un_adjunto_propio_se_guarda_con_el_Tenant_del_adjunto()
    {
        await using (var runtime = CrearRuntime())
        {
            runtime.LecturasVegaAdjunto.Add(LecturaVegaAdjunto.Fallida(_adjuntoPropio, "DocumentAI.SinProveedor", DateTime.UtcNow));
            await runtime.SaveChangesAsync();
        }

        await using var propietario = CrearPropietarioLimpio();
        (await propietario.LecturasVegaAdjunto.IgnoreQueryFilters().SingleAsync(l => l.AdjuntoMensajeId == _adjuntoPropio))
            .TenantId.Should().Be(_tenantSesion);
    }

    [Fact]
    public async Task Una_fila_con_el_Tenant_de_otro_no_entra_por_la_politica()
    {
        await using var runtime = CrearRuntime();

        var excepcion = await Record.ExceptionAsync(() => runtime.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "LecturasVegaAdjunto"
                ("Id", "TenantId", "AdjuntoMensajeId", "Resultado", "Confianza", "LeidaEnUtc")
            VALUES ({Guid.NewGuid()}, {_tenantAjeno}, {_adjuntoAjeno}, 1, 0, now())
            """));

        excepcion.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be("42501");
    }

    [Fact]
    public async Task La_FK_compuesta_no_deja_leer_con_el_Tenant_propio_un_adjunto_de_otro()
    {
        await using var runtime = CrearRuntime();
        runtime.LecturasVegaAdjunto.Add(LecturaVegaAdjunto.Fallida(_adjuntoAjeno, "DocumentAI.SinProveedor", DateTime.UtcNow));

        var excepcion = await Record.ExceptionAsync(() => runtime.SaveChangesAsync());

        excepcion.Should().BeOfType<DbUpdateException>()
            .Which.InnerException.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be("23503");
    }

    [Fact]
    public async Task Una_segunda_lectura_del_mismo_adjunto_choca_con_la_unicidad()
    {
        await using (var runtime = CrearRuntime())
        {
            runtime.LecturasVegaAdjunto.Add(LecturaVegaAdjunto.Fallida(_adjuntoPropio, "Uno", DateTime.UtcNow));
            await runtime.SaveChangesAsync();
        }

        await using var segundo = CrearRuntime();
        segundo.LecturasVegaAdjunto.Add(LecturaVegaAdjunto.Fallida(_adjuntoPropio, "Dos", DateTime.UtcNow));
        var excepcion = await Record.ExceptionAsync(() => segundo.SaveChangesAsync());

        excepcion.Should().BeOfType<DbUpdateException>()
            .Which.InnerException.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be("23505");
    }

    /// <summary>
    /// BAJA 5.1 de la revisión de la PR #2423: el repositorio traduce ese 23505 a <c>false</c> y retira del change
    /// tracker la lectura y el registro de auditoría que <c>AuditoriaInterceptor</c> le añadió, así que el mismo contexto
    /// guarda después la lectura de otro adjunto sin arrastrar la auditoría de una lectura que nunca existió.
    /// </summary>
    [Fact]
    public async Task El_repositorio_traduce_la_unicidad_a_false_y_el_contexto_guarda_la_siguiente()
    {
        await using (var runtime = CrearRuntime())
        {
            runtime.LecturasVegaAdjunto.Add(LecturaVegaAdjunto.Fallida(_adjuntoPropio, "Uno", DateTime.UtcNow));
            await runtime.SaveChangesAsync();
        }
        var otroAdjunto = await SembrarAdjuntoAsync(_tenantSesion);

        await using var segundo = CrearRuntime(conAuditoria: true);
        var repositorio = new LecturaVegaAdjuntoRepository(segundo);
        var rechazada = LecturaVegaAdjunto.Fallida(_adjuntoPropio, "Dos", DateTime.UtcNow);
        var siguiente = LecturaVegaAdjunto.Fallida(otroAdjunto, "Tres", DateTime.UtcNow);

        (await repositorio.GuardarSiNoExisteAsync(rechazada)).Should().BeFalse();
        segundo.ChangeTracker.Entries().Should().NotContain(e => e.State == EntityState.Added);
        (await repositorio.GuardarSiNoExisteAsync(siguiente)).Should().BeTrue();

        await using var propietario = CrearPropietarioLimpio();
        (await propietario.LecturasVegaAdjunto.IgnoreQueryFilters()
                .Where(l => l.AdjuntoMensajeId == _adjuntoPropio || l.AdjuntoMensajeId == otroAdjunto)
                .Select(l => l.MotivoFallo)
                .ToListAsync())
            .Should().BeEquivalentTo(new[] { "Uno", "Tres" });
        var auditadas = await propietario.RegistrosAuditoria.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.EntidadId == rechazada.Id || r.EntidadId == siguiente.Id)
            .Select(r => r.EntidadId)
            .ToListAsync();
        auditadas.Should().Equal(new[] { siguiente.Id }, "la auditoría de la lectura rechazada se retira con ella");
    }

    [Theory]
    [InlineData("""UPDATE "LecturasVegaAdjunto" SET "Confianza" = 100""")]
    [InlineData("""UPDATE "LecturasVegaAdjunto" SET "TenantId" = gen_random_uuid()""")]
    [InlineData("""DELETE FROM "LecturasVegaAdjunto" """)]
    public async Task La_aplicacion_no_puede_reescribir_ni_borrar_una_lectura(string orden)
    {
        await using var runtime = CrearRuntime();

        var excepcion = await Record.ExceptionAsync(() => runtime.Database.ExecuteSqlRawAsync(orden));

        excepcion.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be("42501");
    }

    private async Task<Guid> SembrarAdjuntoAsync(Guid tenantId)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
        var conversacion = new Conversacion("Documentación");
        var mensaje = new Mensaje(conversacion.Id, DireccionMensaje.Entrante, CanalConversacion.Correo, "remitente@example.test", "Cuerpo", DateTime.UtcNow);
        var adjunto = mensaje.AgregarAdjunto("reconocimiento.pdf", "application/pdf", 3, $"{tenantId:N}/reconocimiento.pdf");
        _propietario.Conversaciones.Add(conversacion);
        _propietario.Mensajes.Add(mensaje);
        _propietario.AdjuntosMensaje.Add(adjunto);
        await _propietario.SaveChangesAsync();
        return adjunto.Id;
    }

    private CurrentUserServiceFalso Usuario() => new(_usuarioId, Roles.Administrador, tenantOrigenId: _tenantSesion);

    private CaeManagerDbContext CrearPropietarioLimpio()
    {
        var tenant = new TenantActualPorAmbito();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion)
            .AddInterceptors(new TenantSelladoInterceptor(tenant))
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenant);
    }

    private CaeManagerDbContext CrearRuntime(bool conAuditoria = false)
    {
        List<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor> interceptores =
        [
            new TenantSelladoInterceptor(_tenantDeLaPeticion),
            new TenantRlsConnectionInterceptor(_tenantDeLaPeticion, new SinClienteActivo(), Usuario(), BaseDatosPostgresDePruebas.FirmanteContextoRls),
        ];
        // Mismo orden que ConfiguracionDeContexto: la auditoría va antes del sellado del Tenant, para que el registro de
        // auditoría que añade quede sellado con el Tenant de la petición (sin sellar, RLS rechaza la fila con un 42501).
        if (conAuditoria)
            interceptores.Insert(0, new AuditoriaInterceptor(new ActorAuditoriaFijo(ActorAuditoria.Normal(_usuarioId))));
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion))
            .AddInterceptors(interceptores)
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), _tenantDeLaPeticion);
    }

    private sealed class ActorAuditoriaFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);

        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private sealed class TenantActualPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }

    private sealed class TenantActualDeLaPeticion(Guid tenantDeLaSesion) : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual ?? tenantDeLaSesion;
    }

    private sealed class SinClienteActivo : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
