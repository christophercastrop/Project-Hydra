using System.Security.Claims;
using CaeManager.Application.Common;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Commands.AbrirAccesoSoporte;
using CaeManager.Application.Tenants.Commands.CerrarAccesoSoporte;
using CaeManager.Domain.Common;
using CaeManager.Domain.Soporte;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Operaciones;
using CaeManager.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Tenants;

/// <summary>
/// La ventana de Soporte TALVEG es de una sola persona, contra PostgreSQL real y como <c>cae_app_runtime</c>: los
/// comandos corren con los repositorios, la transacción y los interceptores de producción, y el acceso y el rol se
/// miden con las mismas consultas que usa la aplicación. Solo la siembra y las comprobaciones de filas entran como
/// propietario de la base.
/// </summary>
public class VentanaDeSoporteDeUnaSolaPersonaBajoRuntimeTests : IAsyncLifetime
{
    private static readonly (bool Acceso, string? Rol) ConSoloLectura = (true, "Consulta");
    private static readonly (bool Acceso, string? Rol) SinAcceso = (false, null);

    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _personaA = Guid.NewGuid();
    private readonly Guid _personaB = Guid.NewGuid();
    private Guid _plataforma;
    private Guid _tenantPropietario;
    private Guid _soporte;
    private Guid _externa;

    public async Task InitializeAsync()
    {
        await BaseDatosPostgresDePruebas.MigrarAsync(_cadenaConexion);

        var plataforma = new Tenant("TALVEG");
        plataforma.MarcarComoPlataforma();
        var propietario = new Tenant("Tenant propietario S.L.");
        var operadorExterno = new Tenant("Operador CAE externo S.L.");
        var soporte = DelegacionTenant.ParaSoporte(plataforma.Id, propietario.Id);
        var externa = new DelegacionTenant(operadorExterno.Id, propietario.Id);

        await using var contexto = CrearContexto(_personaA, plataforma.Id, propietario.Id, _cadenaConexion);
        contexto.Tenants.AddRange(plataforma, propietario, operadorExterno);
        await contexto.SaveChangesAsync();
        contexto.DelegacionesTenant.AddRange(soporte, externa);
        await contexto.SaveChangesAsync();
        contexto.AsignacionesOperadorDelegadoConRevocadas.AddRange(
            new AsignacionOperadorDelegado(externa.Id, Guid.NewGuid(), "GestorCae"),
            new AsignacionOperadorDelegado(externa.Id, Guid.NewGuid(), "Consulta"));
        await contexto.SaveChangesAsync();

        _plataforma = plataforma.Id;
        _tenantPropietario = propietario.Id;
        _soporte = soporte.Id;
        _externa = externa.Id;
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task Tras_caducar_la_ventana_de_A_la_de_B_es_solo_de_B_y_al_cerrarla_no_queda_nadie()
    {
        (await AbrirAsync(_personaA)).EsExitoso.Should().BeTrue();
        (await AccesoYRolAsync(_personaA)).Should().Be(ConSoloLectura, "control positivo: A entra con su ventana");
        await CaducarLaVentanaAsync();
        (await AccesoYRolAsync(_personaA)).Acceso.Should().BeFalse("su ventana caducó");

        (await AbrirAsync(_personaB)).EsExitoso.Should().BeTrue();

        (await AccesoYRolAsync(_personaB)).Should().Be(ConSoloLectura, "control positivo: B entra con la suya");
        (await AccesoYRolAsync(_personaA)).Should().Be(SinAcceso, "la ventana vigente es de B");
        (await PersonasDeAsync(_soporte)).Should().Equal(_personaB);

        (await CerrarAsync(_personaB)).EsExitoso.Should().BeTrue();

        (await AccesoYRolAsync(_personaA)).Should().Be(SinAcceso);
        (await AccesoYRolAsync(_personaB)).Should().Be(SinAcceso);
        (await PersonasDeAsync(_soporte)).Should().BeEmpty();
    }

    [Fact]
    public async Task Con_la_ventana_de_A_vigente_B_recibe_el_rechazo_y_A_conserva_la_suya()
    {
        (await AbrirAsync(_personaA)).EsExitoso.Should().BeTrue();

        var resultado = await AbrirAsync(_personaB);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Soporte.VentanaDeOtraPersona");
        (await AccesoYRolAsync(_personaA)).Should().Be(ConSoloLectura);
        (await AccesoYRolAsync(_personaB)).Should().Be(SinAcceso);
        (await PersonasDeAsync(_soporte)).Should().Equal(_personaA);
    }

    [Fact]
    public async Task La_misma_persona_reabre_su_ventana_caducada()
    {
        (await AbrirAsync(_personaA)).EsExitoso.Should().BeTrue();
        (await AbrirAsync(_personaA)).Error.Codigo.Should().Be("DelegacionTenant.YaVigente");
        await CaducarLaVentanaAsync();

        (await AbrirAsync(_personaA)).EsExitoso.Should().BeTrue();

        (await AccesoYRolAsync(_personaA)).Should().Be(ConSoloLectura);
        (await PersonasDeAsync(_soporte)).Should().Equal(_personaA);
    }

    [Fact]
    public async Task Dos_personas_que_abren_a_la_vez_no_quedan_las_dos_con_acceso()
    {
        var (resultadoDeA, resultadoDeB) = await EnFilaAsync(
            parada => AbrirAsync(_personaA, parada), () => AbrirAsync(_personaB));

        resultadoDeA.EsExitoso.Should().BeTrue();
        resultadoDeB.EsFallido.Should().BeTrue();
        resultadoDeB.Error.Codigo.Should().Be("Soporte.VentanaDeOtraPersona");
        (await AccesoYRolAsync(_personaA)).Should().Be(ConSoloLectura);
        (await AccesoYRolAsync(_personaB)).Should().Be(SinAcceso);
        (await PersonasDeAsync(_soporte)).Should().Equal(_personaA);
    }

    [Fact]
    public async Task La_delegacion_de_un_Operador_CAE_externo_del_mismo_Tenant_conserva_sus_filas()
    {
        var antes = await PersonasDeAsync(_externa);
        antes.Should().HaveCount(2, "barrera de la siembra");

        (await AbrirAsync(_personaA)).EsExitoso.Should().BeTrue();
        (await CerrarAsync(_personaA)).EsExitoso.Should().BeTrue();

        (await PersonasDeAsync(_externa)).Should().Equal(antes);
        await using var contexto = CrearContexto(_personaA, _plataforma, _tenantPropietario, _cadenaConexion);
        (await contexto.DelegacionesTenant.AsNoTracking().SingleAsync(d => d.Id == _externa)).Activa.Should().BeTrue();
    }

    [Fact]
    public async Task Dos_cierres_a_la_vez_terminan_bien_y_registran_una_sola_revocacion()
    {
        (await AbrirAsync(_personaA)).EsExitoso.Should().BeTrue();

        var (primero, segundo) = await EnFilaAsync(parada => CerrarAsync(_personaA, parada), () => CerrarAsync(_personaB));

        primero.EsExitoso.Should().BeTrue();
        segundo.EsExitoso.Should().BeTrue("el acceso ya está cerrado, que es lo que pedía");
        await SeRegistroUnSoloCierreDeAsync(_personaA);
    }

    [Fact]
    public async Task Cerrar_dos_veces_seguidas_registra_una_sola_revocacion()
    {
        (await AbrirAsync(_personaA)).EsExitoso.Should().BeTrue();

        (await CerrarAsync(_personaA)).EsExitoso.Should().BeTrue();
        (await CerrarAsync(_personaA)).EsExitoso.Should().BeTrue();

        await SeRegistroUnSoloCierreDeAsync(_personaA);
    }

    [Fact]
    public async Task Abrir_y_cerrar_dejan_su_auditoria_en_el_Tenant_propietario_con_la_persona_que_actuo()
    {
        (await AbrirAsync(_personaA)).EsExitoso.Should().BeTrue();

        (await AuditoriaDeAsync(_personaA)).Should().BeEquivalentTo(
            [("DelegacionTenant", "Modificado"), ("AsignacionOperadorDelegado", "Creado"), ("RegistroActividadSoporte", "Creado")]);

        (await CerrarAsync(_personaB)).EsExitoso.Should().BeTrue();

        (await AuditoriaDeAsync(_personaB)).Should().BeEquivalentTo(
            [("DelegacionTenant", "Modificado"), ("AsignacionOperadorDelegado", "Eliminado"), ("RegistroActividadSoporte", "Creado")]);
        (await AuditoriaDeAsync(_personaA)).Should().HaveCount(3, "el cierre es de B");
    }

    [Fact]
    public async Task La_apertura_confirmada_responde_con_exito_si_se_pierde_la_respuesta_del_COMMIT()
    {
        var perdida = new PerdidaDeRespuestaDelCommit();

        (await AbrirAsync(_personaA, interceptor: perdida)).EsExitoso.Should().BeTrue();

        perdida.Provocada.Should().BeTrue();
        perdida.IntentosDeConfirmacion.Should().Be(1, "la apertura ya estaba confirmada y no se repite");
        (await AccesoYRolAsync(_personaA)).Should().Be(ConSoloLectura);
        (await PersonasDeAsync(_soporte)).Should().Equal(_personaA);
        (await ActividadAsync(TipoActividadSoporte.AccesoConcedido)).Should().Equal(_personaA);
    }

    [Fact]
    public async Task El_cierre_confirmado_responde_con_exito_si_se_pierde_la_respuesta_del_COMMIT()
    {
        (await AbrirAsync(_personaA)).EsExitoso.Should().BeTrue();
        var perdida = new PerdidaDeRespuestaDelCommit();

        (await CerrarAsync(_personaA, interceptor: perdida)).EsExitoso.Should().BeTrue();

        perdida.Provocada.Should().BeTrue();
        perdida.IntentosDeConfirmacion.Should().Be(1, "el cierre ya estaba confirmado y no se repite");
        await SeRegistroUnSoloCierreDeAsync(_personaA);
    }

    [Theory]
    [InlineData("Consulta")]
    [InlineData("GestorCae")]
    public async Task Una_fila_anterior_a_la_ventana_no_da_acceso_a_su_persona_y_se_retira_al_cerrar(string rolGuardado)
    {
        (await AbrirAsync(_personaA)).EsExitoso.Should().BeTrue();
        await using (var propietario = CrearContexto(_personaA, _plataforma, _tenantPropietario, _cadenaConexion))
        {
            var ventana = await propietario.DelegacionesTenant.AsNoTracking().SingleAsync(d => d.Id == _soporte);
            var fila = new AsignacionOperadorDelegado(_soporte, _personaB, rolGuardado);
            propietario.AsignacionesOperadorDelegadoConRevocadas.Add(fila);
            propietario.Entry(fila).Property(f => f.CreadoEnUtc).CurrentValue = ventana.ActivadaEnUtc!.Value.AddMinutes(-1);
            await propietario.SaveChangesAsync();
        }
        (await PersonasDeAsync(_soporte)).Should().BeEquivalentTo([_personaA, _personaB], "barrera de la siembra");

        (await AccesoYRolAsync(_personaB)).Should().Be(SinAcceso, "la ventana es de A");
        (await AccesoYRolAsync(_personaA)).Should().Be(ConSoloLectura, "control positivo: la fila de A nació con la ventana");

        (await CerrarAsync(_personaA)).EsExitoso.Should().BeTrue();
        (await PersonasDeAsync(_soporte)).Should().BeEmpty();
    }

    // ── Andamiaje ──────────────────────────────────────────────────────────

    /// <summary>
    /// Deja <paramref name="primera"/> parada con todo escrito y sin confirmar, comprueba en PostgreSQL que
    /// <paramref name="segunda"/> espera por ella, y entonces la deja confirmar.
    /// </summary>
    private async Task<(Result Primera, Result Segunda)> EnFilaAsync(
        Func<Func<CaeManagerDbContext, Task>, Task<Result>> primera, Func<Task<Result>> segunda)
    {
        var guardadaSinConfirmar = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Cada una en su propio flujo asíncrono: el ámbito de Tenant explícito de una no se filtra a la otra.
        var enCurso = Task.Run(() => primera(async contexto =>
        {
            guardadaSinConfirmar.SetResult(await contexto.Database
                .SqlQuery<int>($"SELECT pg_backend_pid() AS \"Value\"").SingleAsync());
            await confirmar.Task.WaitAsync(TimeSpan.FromSeconds(120));
        }));

        // Si la primera termina sin llegar a guardar, se ve su fallo y no un tiempo agotado.
        await Task.WhenAny(guardadaSinConfirmar.Task, enCurso).WaitAsync(TimeSpan.FromSeconds(60));
        enCurso.IsCompleted.Should().BeFalse("la primera tiene que estar parada entre guardar y confirmar");
        var pid = await guardadaSinConfirmar.Task;

        var enEspera = Task.Run(segunda);
        try
        {
            await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(
                _cadenaConexion, pid, enEspera, "la segunda espera a que la primera confirme antes de decidir");
        }
        finally
        {
            confirmar.TrySetResult();
        }

        return (await enCurso, await enEspera);
    }

    private async Task SeRegistroUnSoloCierreDeAsync(Guid persona)
    {
        (await ActividadAsync(TipoActividadSoporte.AccesoRevocado)).Should().Equal(persona);
        (await PersonasDeAsync(_soporte)).Should().BeEmpty();
        await using var contexto = CrearContexto(_personaA, _plataforma, _tenantPropietario, _cadenaConexion);
        var delegacion = await contexto.DelegacionesTenant.AsNoTracking().SingleAsync(d => d.Id == _soporte);
        delegacion.Activa.Should().BeFalse();
        delegacion.Revocaciones.Should().Be(1);
    }

    /// <summary>Quién consta en cada registro de actividad de ese tipo sobre la delegación de Soporte TALVEG.</summary>
    private async Task<List<Guid>> ActividadAsync(TipoActividadSoporte tipo)
    {
        await using var contexto = CrearContexto(_personaA, _plataforma, _tenantPropietario, _cadenaConexion);
        return await contexto.RegistrosActividadSoporte.IgnoreQueryFilters()
            .Where(r => r.DelegacionTenantId == _soporte && r.Tipo == tipo)
            .Select(r => r.UsuarioSoporteId)
            .ToListAsync();
    }

    /// <summary>
    /// Las filas de auditoría de lo que hizo esa persona, tras comprobar que son del Tenant propietario y que la
    /// persona consta también como Actor real.
    /// </summary>
    private async Task<List<(string Tipo, string Accion)>> AuditoriaDeAsync(Guid persona)
    {
        await using var contexto = CrearContexto(_personaA, _plataforma, _tenantPropietario, _cadenaConexion);
        var filas = await contexto.RegistrosAuditoria.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.UsuarioId == persona || r.ActorRealUsuarioId == persona)
            .ToListAsync();
        filas.Should().OnlyContain(f =>
            f.TenantId == _tenantPropietario && f.UsuarioId == persona && f.ActorRealUsuarioId == persona);
        return [.. filas.Select(f => (f.EntidadTipo, f.Accion))];
    }

    /// <param name="persona">Persona de Soporte TALVEG que abre.</param>
    /// <param name="trasGuardar">Se ejecuta con todo escrito y la transacción aún sin confirmar.</param>
    /// <param name="interceptor">Uno más, detrás de los de producción.</param>
    private async Task<Result> AbrirAsync(
        Guid persona, Func<CaeManagerDbContext, Task>? trasGuardar = null, IInterceptor? interceptor = null)
    {
        await using var contexto = CrearContexto(persona, _plataforma, _plataforma, interceptor: interceptor);
        return await new AbrirAccesoSoporteCommandHandler(
                new DelegacionTenantRepository(contexto), new AsignacionOperadorDelegadoRepository(contexto), contexto,
                new RegistroActividadSoporteRepository(contexto), SesionDe(persona, _plataforma),
                new UnidadConParada(contexto, trasGuardar), new TransaccionDeComando(contexto))
            .Handle(new AbrirAccesoSoporteCommand(_soporte, "Incidencia de prueba", 2), CancellationToken.None);
    }

    private async Task<Result> CerrarAsync(
        Guid persona, Func<CaeManagerDbContext, Task>? trasGuardar = null, IInterceptor? interceptor = null)
    {
        await using var contexto = CrearContexto(persona, _plataforma, _plataforma, interceptor: interceptor);
        return await new CerrarAccesoSoporteCommandHandler(
                new DelegacionTenantRepository(contexto), new AsignacionOperadorDelegadoRepository(contexto), contexto,
                new RegistroActividadSoporteRepository(contexto), SesionDe(persona, _plataforma),
                new UnidadConParada(contexto, trasGuardar), new TransaccionDeComando(contexto))
            .Handle(new CerrarAccesoSoporteCommand(_soporte), CancellationToken.None);
    }

    /// <summary>Lo que la aplicación decide para esa persona con el Tenant propietario seleccionado.</summary>
    private async Task<(bool Acceso, string? Rol)> AccesoYRolAsync(Guid persona)
    {
        await using var contexto = CrearContexto(persona, _plataforma, _tenantPropietario);
        var acceso = await TenantsBeneficiariosAutorizados.EstaAutorizadoAsync(
            contexto, contexto, persona, _plataforma, _tenantPropietario, Roles.Administrador, DateTime.UtcNow,
            CancellationToken.None);

        var identidad = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, persona.ToString()),
                new Claim(ClaimTypes.Role, Roles.Administrador),
                new Claim(TenantClaimsPrincipalFactory.TipoClaimTenantId, _plataforma.ToString())
            ],
            "prueba");
        var servicios = new ServiceCollection();
        servicios.AddSingleton<ITenantsQueryContext>(contexto);
        servicios.AddSingleton<IOperacionesQueryContext>(contexto);
        await using var proveedor = servicios.AddTechoDeRolSinEncargoSembrado().BuildServiceProvider();
        var sesion = new CurrentUserService(
            new EstadoDeAutenticacionFijo(new ClaimsPrincipal(identidad)), new SinHttpContext(),
            new TenantSeleccionado(_tenantPropietario), proveedor);

        return (acceso, await sesion.ObtenerRolEfectivoAsync());
    }

    private async Task<List<Guid>> PersonasDeAsync(Guid delegacionId)
    {
        await using var contexto = CrearContexto(_personaA, _plataforma, _tenantPropietario, _cadenaConexion);
        return await contexto.AsignacionesOperadorDelegado
            .Where(a => a.DelegacionTenantId == delegacionId)
            .OrderBy(a => a.Id)
            .Select(a => a.UsuarioId)
            .ToListAsync();
    }

    /// <summary>Lleva la ventana vigente al pasado, como si hubieran transcurrido sus horas.</summary>
    private async Task CaducarLaVentanaAsync()
    {
        await using var conexion = new NpgsqlConnection(_cadenaConexion);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand(
            """
            UPDATE "DelegacionesTenant"
               SET "ActivadaEnUtc" = now() - interval '3 hours', "ExpiraEnUtc" = now() - interval '1 hour'
             WHERE "Id" = @id AND "Activa"
            """, conexion);
        orden.Parameters.AddWithValue("id", _soporte);
        (await orden.ExecuteNonQueryAsync()).Should().Be(1, "barrera: había una ventana abierta que caducar");
    }

    private static CurrentUserServiceFalso SesionDe(Guid persona, Guid origen) =>
        new(persona, Roles.Administrador, origen);

    /// <summary>Conecta como <c>cae_app_runtime</c> salvo que se pase la cadena del propietario de la base.</summary>
    private CaeManagerDbContext CrearContexto(
        Guid persona, Guid origen, Guid tenantDeSesion, string? cadena = null, IInterceptor? interceptor = null)
    {
        var tenantActual = new TenantSegunAmbito(tenantDeSesion);
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(cadena ?? BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion), npgsql =>
            {
                npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL");
                // Como producción: la transacción explícita del Command convive con la estrategia de reintento.
                npgsql.EnableRetryOnFailure(maxRetryCount: 2, maxRetryDelay: TimeSpan.FromSeconds(1), errorCodesToAdd: null);
            });

        // El orden de ConfiguracionDeContexto: la auditoría, delante del sellado, para que sus filas también lleven
        // Tenant. Faltan los del estado materializado, que no miran estas tablas. La siembra como propietario de la base
        // no se audita; los comandos, sí, como en producción.
        if (cadena is null)
            options.AddInterceptors(new AuditoriaInterceptor(new ActorFijo(ActorAuditoria.Normal(persona))));
        options.AddInterceptors(
            new TenantRlsConnectionInterceptor(
                tenantActual, new TenantSeleccionado(null), SesionDe(persona, origen),
                BaseDatosPostgresDePruebas.FirmanteContextoRls),
            new TenantSelladoInterceptor(tenantActual),
            new ConcurrenciaOptimistaInterceptor());
        if (interceptor is not null)
            options.AddInterceptors(interceptor);

        return new CaeManagerDbContext(options.Options, new EphemeralDataProtectionProvider(), tenantActual);
    }

    private sealed class UnidadConParada(CaeManagerDbContext contexto, Func<CaeManagerDbContext, Task>? trasGuardar) : IUnitOfWork
    {
        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            var guardadas = await contexto.SaveChangesAsync(cancellationToken);
            if (trasGuardar is not null)
                await trasGuardar(contexto);
            return guardadas;
        }
    }

    /// <summary>Como el <c>TenantActual</c> de la web: el ámbito explícito manda sobre el de la sesión.</summary>
    private sealed class TenantSegunAmbito(Guid tenantDeSesion) : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual ?? tenantDeSesion;
    }

    private sealed class TenantSeleccionado(Guid? tenantId) : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => tenantId;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }

    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private sealed class EstadoDeAutenticacionFijo(ClaimsPrincipal usuario) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(usuario));
    }

    private sealed class SinHttpContext : IHttpContextAccessor
    {
        public HttpContext? HttpContext
        {
            get => null;
            set => throw new NotSupportedException();
        }
    }
}
