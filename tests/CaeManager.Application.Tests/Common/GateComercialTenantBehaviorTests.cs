using CaeManager.Application.Common;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Tenants;
using FluentAssertions;
using MediatR;
using Xunit;

namespace CaeManager.Application.Tests.Common;

public class GateComercialTenantBehaviorTests
{
    private record FalsoCommand : ICommand;
    private record FalsoConValorCommand : ICommand<Guid>;
    private record FalsaQuery : IRequest<string>;
    private record FalsaQueryConResultado : IRequest<Result<string>>;
    private record FalsaQueryPreviaAEscritura : IRequest<Result<string>>, IConsultaSujetaAlBloqueoDeEscritura;
    private record ReduceExposicionCommand : ICommand, IComandoQueReduceExposicion;
    private record PortabilidadCommand : ICommand, IComandoDePortabilidadDelTenantPropietario;
    private record DerechosInteresadoCommand : ICommand, IComandoDeDerechosDelInteresado;

    private sealed class TenantActualFalso(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    private sealed class UsuarioFalso(Guid? tenantOrigenId) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(null);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(null);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(null);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult(tenantOrigenId);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(false);
    }

    private static Tenant AnadirTenantDeOrigen(TenantsQueryContextFalso dbContext, bool plataforma = false)
    {
        var origen = new Tenant("Operador CAE externo");
        if (plataforma)
            origen.MarcarComoPlataforma();
        origen.Suspender();
        dbContext.ListaTenants.Add(origen);
        return origen;
    }

    // Gestor CAE, Sesión Privilegiada, vía heredada y extensión: el gate no distingue el actor, solo origen y objetivo.
    [Fact]
    public async Task Un_Actor_cuyo_Tenant_de_origen_esta_suspendido_no_escribe_en_un_objetivo_activo()
    {
        var (objetivo, dbContext) = CrearTenantConEstado(EstadoComercialTenant.Activa);
        var origen = AnadirTenantDeOrigen(dbContext);
        var behavior = new GateComercialTenantBehavior<FalsoCommand, Result>(
            new TenantActualFalso(objetivo.Id), dbContext, new UsuarioFalso(origen.Id));

        var resultado = await behavior.Handle(new FalsoCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.Error!.Codigo.Should().Be("Tenant.Suspendido");
    }

    [Fact]
    public async Task El_origen_suspendido_bloquea_aunque_el_objetivo_sea_el_Tenant_de_plataforma()
    {
        var (objetivo, dbContext) = CrearTenantConEstado(EstadoComercialTenant.Activa);
        objetivo.MarcarComoPlataforma();
        var origen = AnadirTenantDeOrigen(dbContext);
        var behavior = new GateComercialTenantBehavior<FalsoCommand, Result>(
            new TenantActualFalso(objetivo.Id), dbContext, new UsuarioFalso(origen.Id));

        var resultado = await behavior.Handle(new FalsoCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.Error!.Codigo.Should().Be("Tenant.Suspendido");
    }

    [Fact]
    public async Task El_Tenant_de_plataforma_como_origen_sigue_exento()
    {
        var (objetivo, dbContext) = CrearTenantConEstado(EstadoComercialTenant.Activa);
        var origen = AnadirTenantDeOrigen(dbContext, plataforma: true);
        var behavior = new GateComercialTenantBehavior<FalsoCommand, Result>(
            new TenantActualFalso(objetivo.Id), dbContext, new UsuarioFalso(origen.Id));

        var resultado = await behavior.Handle(new FalsoCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task El_origen_suspendido_admite_el_comando_que_reduce_exposicion()
    {
        var (objetivo, dbContext) = CrearTenantConEstado(EstadoComercialTenant.Activa);
        var origen = AnadirTenantDeOrigen(dbContext);
        var behavior = new GateComercialTenantBehavior<ReduceExposicionCommand, Result>(
            new TenantActualFalso(objetivo.Id), dbContext, new UsuarioFalso(origen.Id));

        var resultado = await behavior.Handle(new ReduceExposicionCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
    }

    private static (Tenant tenant, TenantsQueryContextFalso dbContext) CrearTenantConEstado(EstadoComercialTenant estado)
    {
        var tenant = new Tenant("Ibertec");
        if (estado != EstadoComercialTenant.SinSuscripcion)
        {
            tenant.VincularSuscripcionStripe("cus_1", "sub_1", EstadoComercialTenant.Activa);
            if (estado != EstadoComercialTenant.Activa)
                tenant.ActualizarEstadoComercial(estado);
        }

        var dbContext = new TenantsQueryContextFalso();
        dbContext.ListaTenants.Add(tenant);
        return (tenant, dbContext);
    }

    [Fact]
    public async Task No_bloquea_una_query()
    {
        var (_, dbContext) = CrearTenantConEstado(EstadoComercialTenant.Suspendida);
        var tenant = dbContext.ListaTenants[0];
        var behavior = new GateComercialTenantBehavior<FalsaQuery, string>(new TenantActualFalso(tenant.Id), dbContext, new UsuarioFalso(null));

        var resultado = await behavior.Handle(new FalsaQuery(), _ => Task.FromResult("ok"), CancellationToken.None);

        resultado.Should().Be("ok");
    }

    // Control de la marca: una Query sin ella, con la misma forma de respuesta que un comando, sigue pasando.
    [Fact]
    public async Task No_bloquea_una_query_con_resultado_sin_la_marca()
    {
        var (tenant, dbContext) = CrearTenantConEstado(EstadoComercialTenant.Suspendida);
        var behavior = new GateComercialTenantBehavior<FalsaQueryConResultado, Result<string>>(
            new TenantActualFalso(tenant.Id), dbContext, new UsuarioFalso(null));

        var resultado = await behavior.Handle(
            new FalsaQueryConResultado(), _ => Task.FromResult(Result.Exito("ok")), CancellationToken.None);

        resultado.Valor.Should().Be("ok");
    }

    // B-07b, decisión de Chris del 2026-12-03: la Query que solo prepara una escritura recibe la decisión del comando.
    [Theory]
    [InlineData(EstadoComercialTenant.SoloLectura, "Comercial.SoloLectura")]
    [InlineData(EstadoComercialTenant.Suspendida, "Comercial.Suspendido")]
    public async Task Bloquea_la_query_marcada_como_previa_a_una_escritura(EstadoComercialTenant estado, string codigo)
    {
        var (tenant, dbContext) = CrearTenantConEstado(estado);
        var behavior = new GateComercialTenantBehavior<FalsaQueryPreviaAEscritura, Result<string>>(
            new TenantActualFalso(tenant.Id), dbContext, new UsuarioFalso(null));
        var siguienteFueLlamado = false;

        var resultado = await behavior.Handle(new FalsaQueryPreviaAEscritura(), _ =>
        {
            siguienteFueLlamado = true;
            return Task.FromResult(Result.Exito("ok"));
        }, CancellationToken.None);

        resultado.Error!.Codigo.Should().Be(codigo);
        siguienteFueLlamado.Should().BeFalse();
    }

    [Fact]
    public async Task Un_Tenant_de_origen_suspendido_bloquea_la_query_marcada()
    {
        var (objetivo, dbContext) = CrearTenantConEstado(EstadoComercialTenant.Activa);
        var origen = AnadirTenantDeOrigen(dbContext);
        var behavior = new GateComercialTenantBehavior<FalsaQueryPreviaAEscritura, Result<string>>(
            new TenantActualFalso(objetivo.Id), dbContext, new UsuarioFalso(origen.Id));

        var resultado = await behavior.Handle(
            new FalsaQueryPreviaAEscritura(), _ => Task.FromResult(Result.Exito("ok")), CancellationToken.None);

        resultado.Error!.Codigo.Should().Be("Tenant.Suspendido");
    }

    [Theory]
    [InlineData(EstadoComercialTenant.SinSuscripcion)]
    [InlineData(EstadoComercialTenant.Activa)]
    [InlineData(EstadoComercialTenant.AvisoImpago)]
    public async Task La_query_marcada_pasa_en_las_etapas_que_no_bloquean(EstadoComercialTenant estado)
    {
        var (tenant, dbContext) = CrearTenantConEstado(estado);
        var behavior = new GateComercialTenantBehavior<FalsaQueryPreviaAEscritura, Result<string>>(
            new TenantActualFalso(tenant.Id), dbContext, new UsuarioFalso(null));

        var resultado = await behavior.Handle(
            new FalsaQueryPreviaAEscritura(), _ => Task.FromResult(Result.Exito("ok")), CancellationToken.None);

        resultado.Valor.Should().Be("ok");
    }

    // Cortar una credencial filtrada no puede depender de que la suscripción esté al día.
    [Theory]
    [InlineData(EstadoComercialTenant.SoloLectura)]
    [InlineData(EstadoComercialTenant.Suspendida)]
    public async Task No_bloquea_el_comando_que_reduce_exposicion(EstadoComercialTenant estado)
    {
        var (tenant, dbContext) = CrearTenantConEstado(estado);
        var behavior = new GateComercialTenantBehavior<ReduceExposicionCommand, Result>(new TenantActualFalso(tenant.Id), dbContext, new UsuarioFalso(null));

        var resultado = await behavior.Handle(new ReduceExposicionCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Un_Tenant_suspendido_no_escribe_aunque_su_suscripcion_este_al_dia()
    {
        var (tenant, dbContext) = CrearTenantConEstado(EstadoComercialTenant.Activa);
        tenant.Suspender();
        var behavior = new GateComercialTenantBehavior<FalsoCommand, Result>(new TenantActualFalso(tenant.Id), dbContext, new UsuarioFalso(null));

        var resultado = await behavior.Handle(new FalsoCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.EsExitoso.Should().BeFalse();
        resultado.Error!.Codigo.Should().Be("Tenant.Suspendido");
    }

    [Fact]
    public async Task Un_Tenant_suspendido_admite_el_comando_que_reduce_exposicion()
    {
        var (tenant, dbContext) = CrearTenantConEstado(EstadoComercialTenant.Activa);
        tenant.Suspender();
        var behavior = new GateComercialTenantBehavior<ReduceExposicionCommand, Result>(new TenantActualFalso(tenant.Id), dbContext, new UsuarioFalso(null));

        var resultado = await behavior.Handle(new ReduceExposicionCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task La_suspension_operativa_precede_al_estado_comercial()
    {
        var (tenant, dbContext) = CrearTenantConEstado(EstadoComercialTenant.Suspendida);
        tenant.Suspender();
        var behavior = new GateComercialTenantBehavior<FalsoCommand, Result>(new TenantActualFalso(tenant.Id), dbContext, new UsuarioFalso(null));

        var resultado = await behavior.Handle(new FalsoCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.Error!.Codigo.Should().Be("Tenant.Suspendido");
    }

    // Soporte TALVEG corta al Operador CAE externo de un Tenant suspendido por compromiso.
    [Fact]
    public void Revocar_al_Operador_CAE_externo_reduce_exposicion() =>
        typeof(CaeManager.Application.Plataforma.Commands.RevocarOperadorCaeExternoPorSoporte.RevocarOperadorCaeExternoPorSoporteCommand)
            .Should().Implement<IComandoQueReduceExposicion>();

    [Fact]
    public async Task No_bloquea_si_no_hay_tenant_resuelto_trabajos_de_fondo_seeds()
    {
        var dbContext = new TenantsQueryContextFalso();
        var behavior = new GateComercialTenantBehavior<FalsoCommand, Result>(new TenantActualFalso(null), dbContext, new UsuarioFalso(null));

        var resultado = await behavior.Handle(new FalsoCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
    }

    /// <summary>
    /// <b>Este test no observaba lo que su nombre afirma.</b> Construía el tenant con
    /// <c>new Tenant("TALVEG")</c> y lo marcaba como plataforma, pero <b>nunca tocaba
    /// <c>EstadoComercial</c></b>, que arranca en <c>SinSuscripcion</c> — un estado que el
    /// gate ya deja pasar por su caso por defecto, exista o no la exención. Seguía verde
    /// aunque se borrara <c>|| tenant.EsPlataforma</c>: afirmaba una propiedad que no podía
    /// ver.
    ///
    /// <para>
    /// Ahora suspende de verdad, con el mismo helper que el resto de la clase. Consecuencia
    /// deliberada: cuando se ejecute D-4 (d) y se retire la exención, <b>este test se
    /// pondrá rojo</b>, y ese rojo es correcto — significa que el comportamiento cambió, que
    /// es exactamente lo que D-4 pedía poder observar antes de tocar nada.
    /// </para>
    /// </summary>
    [Fact]
    public async Task No_bloquea_al_tenant_de_plataforma_aunque_este_suspendido()
    {
        var (tenant, dbContext) = CrearTenantConEstado(EstadoComercialTenant.Suspendida);
        tenant.MarcarComoPlataforma();

        var behavior = new GateComercialTenantBehavior<FalsoCommand, Result>(new TenantActualFalso(tenant.Id), dbContext, new UsuarioFalso(null));

        var resultado = await behavior.Handle(new FalsoCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task No_bloquea_al_tenant_de_plataforma_en_suspension_operativa()
    {
        var (tenant, dbContext) = CrearTenantConEstado(EstadoComercialTenant.Activa);
        tenant.MarcarComoPlataforma();
        tenant.Suspender();

        var behavior = new GateComercialTenantBehavior<FalsoCommand, Result>(new TenantActualFalso(tenant.Id), dbContext, new UsuarioFalso(null));

        var resultado = await behavior.Handle(new FalsoCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData(EstadoComercialTenant.SinSuscripcion)]
    [InlineData(EstadoComercialTenant.Activa)]
    [InlineData(EstadoComercialTenant.AvisoImpago)]
    public async Task No_bloquea_las_etapas_anteriores_a_solo_lectura(EstadoComercialTenant estado)
    {
        var (tenant, dbContext) = CrearTenantConEstado(estado);
        var behavior = new GateComercialTenantBehavior<FalsoCommand, Result>(new TenantActualFalso(tenant.Id), dbContext, new UsuarioFalso(null));

        var resultado = await behavior.Handle(new FalsoCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Bloquea_un_command_con_resultado_simple_en_solo_lectura()
    {
        var (tenant, dbContext) = CrearTenantConEstado(EstadoComercialTenant.SoloLectura);
        var behavior = new GateComercialTenantBehavior<FalsoCommand, Result>(new TenantActualFalso(tenant.Id), dbContext, new UsuarioFalso(null));
        var siguienteFueLlamado = false;

        var resultado = await behavior.Handle(new FalsoCommand(), _ =>
        {
            siguienteFueLlamado = true;
            return Task.FromResult(Result.Exito());
        }, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Comercial.SoloLectura");
        siguienteFueLlamado.Should().BeFalse();
    }

    [Fact]
    public async Task Bloquea_un_command_con_resultado_generico_en_suspendido()
    {
        var (tenant, dbContext) = CrearTenantConEstado(EstadoComercialTenant.Suspendida);
        var behavior = new GateComercialTenantBehavior<FalsoConValorCommand, Result<Guid>>(new TenantActualFalso(tenant.Id), dbContext, new UsuarioFalso(null));

        var resultado = await behavior.Handle(
            new FalsoConValorCommand(), _ => Task.FromResult(Result.Exito(Guid.NewGuid())), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Comercial.Suspendido");
    }

    // Decisión de Chris (2026-11-16): el impago no impide al Tenant propietario sacar sus propios datos.
    [Theory]
    [InlineData(EstadoComercialTenant.SoloLectura)]
    [InlineData(EstadoComercialTenant.Suspendida)]
    public async Task La_portabilidad_del_Tenant_propietario_pasa_el_gate_comercial(EstadoComercialTenant estado)
    {
        var (tenant, dbContext) = CrearTenantConEstado(estado);
        var behavior = new GateComercialTenantBehavior<PortabilidadCommand, Result>(new TenantActualFalso(tenant.Id), dbContext, new UsuarioFalso(null));

        var resultado = await behavior.Handle(new PortabilidadCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
    }

    // La suspensión operativa también se usa ante un compromiso: ahí una exportación completa sería exfiltración.
    [Fact]
    public async Task La_suspension_operativa_bloquea_la_portabilidad()
    {
        var (tenant, dbContext) = CrearTenantConEstado(EstadoComercialTenant.Suspendida);
        tenant.Suspender();
        var behavior = new GateComercialTenantBehavior<PortabilidadCommand, Result>(new TenantActualFalso(tenant.Id), dbContext, new UsuarioFalso(null));

        var resultado = await behavior.Handle(new PortabilidadCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.Error!.Codigo.Should().Be("Tenant.Suspendido");
    }

    [Fact]
    public async Task Un_Tenant_de_origen_suspendido_bloquea_la_portabilidad()
    {
        var (objetivo, dbContext) = CrearTenantConEstado(EstadoComercialTenant.SoloLectura);
        var origen = AnadirTenantDeOrigen(dbContext);
        var behavior = new GateComercialTenantBehavior<PortabilidadCommand, Result>(
            new TenantActualFalso(objetivo.Id), dbContext, new UsuarioFalso(origen.Id));

        var resultado = await behavior.Handle(new PortabilidadCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.Error!.Codigo.Should().Be("Tenant.Suspendido");
    }

    [Fact]
    public void Solicitar_y_descargar_la_exportacion_completa_son_portabilidad()
    {
        typeof(CaeManager.Application.Exportacion.SolicitarExportacionCompletaCommand)
            .Should().Implement<IComandoDePortabilidadDelTenantPropietario>();
        typeof(CaeManager.Application.Exportacion.DescargarExportacionCompletaCommand)
            .Should().Implement<IComandoDePortabilidadDelTenantPropietario>();
    }

    // Decisión de Chris (2026-11-17, D-3 opción (b)): el plazo del RGPD para responder al interesado no se detiene
    // por el impago, así que registrar y tramitar la solicitud pasa el gate comercial como la portabilidad.
    [Theory]
    [InlineData(EstadoComercialTenant.SoloLectura)]
    [InlineData(EstadoComercialTenant.Suspendida)]
    public async Task Los_derechos_del_interesado_pasan_el_gate_comercial(EstadoComercialTenant estado)
    {
        var (tenant, dbContext) = CrearTenantConEstado(estado);
        var behavior = new GateComercialTenantBehavior<DerechosInteresadoCommand, Result>(new TenantActualFalso(tenant.Id), dbContext, new UsuarioFalso(null));

        var resultado = await behavior.Handle(new DerechosInteresadoCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task La_suspension_operativa_bloquea_los_derechos_del_interesado()
    {
        var (tenant, dbContext) = CrearTenantConEstado(EstadoComercialTenant.Suspendida);
        tenant.Suspender();
        var behavior = new GateComercialTenantBehavior<DerechosInteresadoCommand, Result>(new TenantActualFalso(tenant.Id), dbContext, new UsuarioFalso(null));

        var resultado = await behavior.Handle(new DerechosInteresadoCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.Error!.Codigo.Should().Be("Tenant.Suspendido");
    }

    [Fact]
    public async Task Un_Tenant_de_origen_suspendido_bloquea_los_derechos_del_interesado()
    {
        var (objetivo, dbContext) = CrearTenantConEstado(EstadoComercialTenant.SoloLectura);
        var origen = AnadirTenantDeOrigen(dbContext);
        var behavior = new GateComercialTenantBehavior<DerechosInteresadoCommand, Result>(
            new TenantActualFalso(objetivo.Id), dbContext, new UsuarioFalso(origen.Id));

        var resultado = await behavior.Handle(new DerechosInteresadoCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.Error!.Codigo.Should().Be("Tenant.Suspendido");
    }
}
