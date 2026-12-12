using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Inbound.Comercial;
using CaeManager.Application.Inbound.ConfiguracionTenant;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Comercial;

/// <summary>
/// La puerta de línea Inbound (<see cref="PuertaLineaInboundBehavior{TRequest,TResponse}"/>, ADR-013 N-5, R2-02) de punta a
/// punta: un <see cref="IComandoInbound"/> enviado por el <see cref="ISender"/> del contenedor de producción
/// (AddApplication + AddInfrastructure), con el Tenant TCE como Tenant activo, contra PostgreSQL real y como
/// <c>cae_app_runtime</c> con contexto firmado. La puerta lee <c>ProductosContratados</c> bajo la RLS de la petición.
/// Los tests de Application prueban la regla con dobles; aquí se prueba que la puerta está en el pipeline real y que su
/// lectura funciona bajo RLS.
///
/// <para>
/// El comando es <see cref="CambiarInterruptorCadenaInboundCommand"/> con su handler real, que es barato de sembrar (solo
/// pide el Administrador en su propio Tenant) y deja una fila observable. El caso positivo demuestra que el instrumento ve
/// la escritura cuando la puerta abre; por eso la ausencia de filas en los rechazos significa algo.
/// </para>
///
/// <para>
/// Mutación que detecta: quitar el registro de <see cref="PuertaLineaInboundBehavior{TRequest,TResponse}"/> en
/// <c>ApplicationServiceCollectionExtensions.AddApplication</c>. Sin la puerta, el comando llega al handler, cuya
/// comprobación propia de la línea lo deniega con <c>ConfiguracionInbound.SinLineaInbound</c>: los tres rechazos fallan en la
/// aserción del código <c>Autorizacion.ComandoInboundSinLineaInbound</c>. La aserción de que no se persiste nada no es la
/// que detecta esa mutación (el handler tampoco guarda); fija el efecto que la puerta tiene que garantizar.
/// </para>
/// </summary>
public class PuertaLineaInboundBajoRuntimeTests : IAsyncLifetime
{
    // Fechas relativas al reloj real: la puerta lee con TimeProvider.System y exige que el inicio ya haya llegado.
    private static readonly DateTime Desde = DateTime.UtcNow.AddDays(-10);

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Tenant TCE de prueba");
    private readonly Tenant _otro = new("Otro Tenant TCE de prueba");
    private readonly Guid _administrador = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await BaseDatosPostgresDePruebas.MigrarAsync(_cadena);
        await using var contexto = ContextoDeSiembra(_tce.Id);
        contexto.Tenants.AddRange(_tce, _otro);
        await contexto.SaveChangesAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Sin_linea_Inbound_el_comando_se_deniega_en_la_puerta_y_no_se_persiste_nada()
    {
        var resultado = await EnviarComoAdministradorAsync(_tce.Id, beneficiariosVisibles: []);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ErroresPuertaLineaInbound.SinLineaInbound.Codigo,
            "la puerta del pipeline deniega antes del handler, con su propio código");
        (await ContarFilasAsync()).Should().Be((0, 0));
    }

    [Fact]
    public async Task Con_la_linea_Inbound_vigente_el_comando_pasa_y_se_guarda()
    {
        await SembrarLineaAsync(_tce.Id, dadaDeBaja: false);

        var resultado = await EnviarComoAdministradorAsync(_tce.Id, beneficiariosVisibles: [_tce.Id]);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? $"código: {resultado.Error.Codigo}" : string.Empty);
        (await ContarFilasAsync(_tce.Id)).Should().Be((1, 1),
            "control del instrumento: con la puerta abierta, la escritura del handler llega a la base bajo RLS");
    }

    [Fact]
    public async Task Con_la_linea_Inbound_dada_de_baja_el_comando_se_deniega()
    {
        await SembrarLineaAsync(_tce.Id, dadaDeBaja: true);

        var resultado = await EnviarComoAdministradorAsync(_tce.Id, beneficiariosVisibles: [_tce.Id]);

        resultado.Error.Codigo.Should().Be(ErroresPuertaLineaInbound.SinLineaInbound.Codigo);
        (await ContarFilasAsync()).Should().Be((0, 0));
    }

    [Fact]
    public async Task La_linea_Inbound_vigente_de_otro_Tenant_no_habilita()
    {
        await SembrarLineaAsync(_otro.Id, dadaDeBaja: false);

        var resultado = await EnviarComoAdministradorAsync(_tce.Id, beneficiariosVisibles: []);

        resultado.Error.Codigo.Should().Be(ErroresPuertaLineaInbound.SinLineaInbound.Codigo,
            "la línea de otro Tenant no la ve la RLS ni la consulta, que filtra por el Tenant activo");
        (await ContarFilasAsync()).Should().Be((0, 0));
    }

    private async Task<Result> EnviarComoAdministradorAsync(Guid tenantId, Guid[] beneficiariosVisibles)
    {
        await using var servicios = ComponerAplicacion(tenantId);
        await using var ambito = servicios.CreateAsyncScope();
        var contexto = Assert.IsType<CaeManagerDbContext>(ambito.ServiceProvider.GetRequiredService<ILineaInboundQueryContext>());
        // Mantenemos abierta la conexión de la puerta hasta que termine el comando.
        await contexto.Database.OpenConnectionAsync();
        (await contexto.Database.SqlQueryRaw<string>(
            """SELECT session_user::text || '/' || current_user::text AS "Value" """).SingleAsync())
            .Should().Be("cae_app_runtime/cae_app_runtime");
        (await contexto.Database.SqlQuery<bool>($"""
            SELECT COALESCE(public.app_ctx_valido()
                AND public.app_ctx_tenant_id() = {tenantId}
                AND public.app_ctx_tenant_origen_id() = {tenantId}
                AND public.app_ctx_usuario_id() = {_administrador}, false) AS "Value"
            """).SingleAsync()).Should().BeTrue("la sesión debe acreditar al Administrador y al Tenant TCE de origen");

        // Sin el filtro global de EF ni el predicado por Tenant beneficiario de la puerta, solo actúa la RLS.
        (await contexto.Database.SqlQueryRaw<Guid>(
            """SELECT "TenantId" AS "Value" FROM public."ProductosContratados" """).ToListAsync())
            .Should().BeEquivalentTo(beneficiariosVisibles);

        return await ambito.ServiceProvider.GetRequiredService<ISender>().Send(
            new CambiarInterruptorCadenaInboundCommand(CadenaInbound.DocumentoCaducado, ModoCadena.Activa, VersionEsperada: 0));
    }

    /// <summary>
    /// La composición real de la aplicación, como <c>ComprobarCredencialBajoRuntimeTests</c>: el pipeline de MediatR, el
    /// handler, sus repositorios y el <see cref="CaeManagerDbContext"/> con ámbito salen del contenedor de producción, y el
    /// tráfico va como cae_app_runtime con el contexto firmado del Tenant activo. Del contenedor solo se sustituyen la persona
    /// de la sesión (Administrador con el papel de Tenant de origen), el Tenant actual, el actor de auditoría y el alcance de
    /// datos, que este comando no lee.
    /// </summary>
    private ServiceProvider ComponerAplicacion(Guid tenantId)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CaeManagerDb"] = _cadena,
            ["ConnectionStrings:CaeManagerDbRuntime"] = BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            ["DataProtection:PermitirClavesSinCifrar"] = "true",
            ["AlmacenamientoArchivos:Ruta"] = Path.Combine(Path.GetTempPath(), "puerta-linea-inbound-" + Guid.NewGuid().ToString("N")),
        });
        builder.Services.AddApplication();
        builder.Services.AddInfrastructure(builder.Configuration, builder.Environment);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        builder.Services.AddScoped<IClienteActivoSeleccionado, SinTenantSeleccionado>();
        builder.Services.AddSingleton<ICurrentUserService>(new CurrentUserServiceFalso(
            _administrador, Roles.Administrador, tenantOrigenId: tenantId, papel: PapelActivo.TenantDeOrigen));
        builder.Services.AddSingleton<ITenantActual>(new TenantActualAmbiental { TenantId = tenantId });
        builder.Services.AddSingleton<IActorAuditoria>(new ActorFijo(ActorAuditoria.Normal(_administrador)));
        builder.Services.AddSingleton<IAlcanceDatosService>(new AlcanceDatosServiceFalso());
        builder.Services.TryAddSingleton(TimeProvider.System);
        // Nada de este test envía correo; si algo lo intentara, no sale.
        builder.Services.AddSingleton<IEmailService>(new ArnesPilotoOutbound.EspiaDeCorreo());
        return builder.Services.BuildServiceProvider();
    }

    /// <summary>
    /// La siembra va con la conexión de pruebas, como en <c>LineaInboundVigenteBajoRuntimeTests</c>: la única vía de escritura
    /// de la aplicación es la de cae_app_aprovisionamiento, que prueba <c>ContratarLineaInboundPorAprovisionamientoTests</c>.
    /// </summary>
    private async Task SembrarLineaAsync(Guid tenantId, bool dadaDeBaja)
    {
        var linea = ProductoContratado.Contratar(LineaProductoContratado.Inbound, "cus_PagadorTalveg",
            TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, Desde, ahoraUtc: Desde);
        if (dadaDeBaja)
            linea.Finalizar(Desde.AddDays(1), ahoraUtc: Desde.AddDays(1));

        await using var contexto = ContextoDeSiembra(tenantId);
        contexto.ProductosContratados.Add(linea);
        await contexto.SaveChangesAsync();
    }

    /// <summary>Filas de configuración y de su historial; la conexión de pruebas se salta la RLS y ve las de todos.</summary>
    private async Task<(long Configuraciones, long Cambios)> ContarFilasAsync(Guid? tenantId = null)
    {
        var filtro = tenantId is { } id ? $"""WHERE "TenantId" = '{id}'""" : string.Empty;
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            $"""
            SELECT (SELECT count(*) FROM "ConfiguracionesInboundTenant" {filtro}),
                   (SELECT count(*) FROM "CambiosConfiguracionInbound" {filtro});
            """, conexion);
        await using var lector = await comando.ExecuteReaderAsync();
        await lector.ReadAsync();
        return (lector.GetInt64(0), lector.GetInt64(1));
    }

    private CaeManagerDbContext ContextoDeSiembra(Guid tenantId)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadena, n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenant))
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
